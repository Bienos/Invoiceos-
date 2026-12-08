using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;

namespace InvoiceOS.Domain.Imports;

/// <summary>
/// Explicit manifest for the neutral ERP import format "invoiceos.erp-neutral/1". This is InvoiceOS's own documented interchange
/// format (docs/formats/erp-neutral-v1.md), not a vendor format. Vendor connectors (e.g. Comarch Optima) are not implemented until a
/// vendor-supported interface, licence and sample are verified.
/// </summary>
public sealed record ErpManifest
{
    public const string FormatId = "invoiceos.erp-neutral/1";

    [JsonPropertyName("format")] public string Format { get; init; } = "";
    [JsonPropertyName("sourceSystem")] public string SourceSystem { get; init; } = "";
    [JsonPropertyName("exportedAt")] public DateTimeOffset? ExportedAt { get; init; }
    [JsonPropertyName("periodFrom")] public DateOnly PeriodFrom { get; init; }
    [JsonPropertyName("periodTo")] public DateOnly PeriodTo { get; init; }
    /// <summary>incoming | outgoing | both</summary>
    [JsonPropertyName("direction")] public string Direction { get; init; } = "both";
    /// <summary>Which ERP posting states the export contains: buffer, posted.</summary>
    [JsonPropertyName("postingStates")] public List<string> PostingStates { get; init; } = [];
    /// <summary>complete | partial. Declared by the exporting operator; verified against counts and hash.</summary>
    [JsonPropertyName("completeness")] public string Completeness { get; init; } = "partial";
    [JsonPropertyName("recordCount")] public long RecordCount { get; init; }
    [JsonPropertyName("file")] public ErpManifestFile File { get; init; } = new();
    [JsonPropertyName("columns")] public Dictionary<string, string> Columns { get; init; } = new();
    [JsonPropertyName("valueMaps")] public Dictionary<string, Dictionary<string, string>> ValueMaps { get; init; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 8 };

    public static ErpManifest Parse(string json)
    {
        try
        {
            var m = JsonSerializer.Deserialize<ErpManifest>(json, JsonOptions)
                ?? throw new DomainException("MANIFEST_INVALID", "Manifest is empty.");
            m.Validate();
            return m;
        }
        catch (JsonException) { throw new DomainException("MANIFEST_INVALID", "Manifest is not valid JSON for format " + FormatId + "."); }
    }

    public static readonly string[] RequiredColumns = ["externalId", "invoiceNumber", "currency", "grossTotal", "issueDate"];
    public static readonly string[] KnownColumns =
        ["externalId", "ksefNumber", "invoiceNumber", "documentType", "issuerNip", "buyerNip", "issueDate", "currency", "netTotal", "vatTotal", "grossTotal", "postingState", "direction", "outOfKsefScope"];

    public void Validate()
    {
        if (Format != FormatId) throw new DomainException("MANIFEST_UNSUPPORTED_FORMAT", "Unsupported manifest format.");
        if (PeriodTo < PeriodFrom) throw new DomainException("MANIFEST_INVALID", "Manifest period is inverted.");
        if (Direction is not ("incoming" or "outgoing" or "both")) throw new DomainException("MANIFEST_INVALID", "Invalid direction.");
        if (Completeness is not ("complete" or "partial")) throw new DomainException("MANIFEST_INVALID", "Invalid completeness.");
        if (PostingStates.Count == 0 || PostingStates.Any(s => s is not ("buffer" or "posted")))
            throw new DomainException("MANIFEST_INVALID", "postingStates must list buffer and/or posted.");
        foreach (var r in RequiredColumns)
            if (!Columns.ContainsKey(r)) throw new DomainException("MANIFEST_MISSING_COLUMN", $"Manifest does not map required column '{r}'.");
        foreach (var k in Columns.Keys)
            if (!KnownColumns.Contains(k)) throw new DomainException("MANIFEST_UNKNOWN_COLUMN", $"Manifest maps unknown column '{k}'.");
        if (File.Delimiter is not (";" or "," or "\t")) throw new DomainException("MANIFEST_INVALID", "Unsupported delimiter.");
        if (File.DecimalSeparator is not ("." or ",")) throw new DomainException("MANIFEST_INVALID", "Unsupported decimal separator.");
        if (File.Encoding is not ("utf-8")) throw new DomainException("MANIFEST_INVALID", "Only utf-8 encoding is supported.");
        if (File.Sha256.Length != 64) throw new DomainException("MANIFEST_INVALID", "file.sha256 must be a hex SHA-256 digest.");
    }
}

public sealed record ErpManifestFile
{
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("encoding")] public string Encoding { get; init; } = "utf-8";
    [JsonPropertyName("delimiter")] public string Delimiter { get; init; } = ";";
    [JsonPropertyName("decimalSeparator")] public string DecimalSeparator { get; init; } = ",";
}

public sealed record ErpRowError(long RowNumber, string Code, string Column);

public sealed record ErpParsedRow(long RowNumber, string ExternalId, NormalizedDocument Document);

public sealed record ErpImportSummary(long RowsRead, long Accepted, IReadOnlyList<ErpRowError> Rejected, bool CountMatches, bool HashMatches, string CoverageStatus, string ActualSha256);

/// <summary>Streaming parser for a neutral ERP CSV export against its manifest. Memory is bounded by one record; the SHA-256 of the
/// file is computed while reading. Rows with invalid values are rejected (counted) rather than guessed; any rejection, count mismatch,
/// hash mismatch or a partial manifest yields INCOMPLETE coverage.</summary>
public sealed class ErpNeutralImporter : IDisposable
{
    public const string ParserVersion = "ERP-NEUTRAL-1.0";
    private const int MaxRejectedDetails = 1000;

    private readonly ErpManifest _manifest;
    private readonly HashingReadStream _hashing;
    private readonly CsvLimits? _limits;
    private readonly List<ErpRowError> _rejected = [];
    private long _rejectedCount;
    private long _rows;
    private long _accepted;
    private bool _completed;

    public ErpNeutralImporter(ErpManifest manifest, Stream csv, CsvLimits? limits = null)
    {
        _manifest = manifest;
        _hashing = new HashingReadStream(csv);
        _limits = limits;
    }

    public void Dispose() => _hashing.Dispose();

    public IEnumerable<ErpParsedRow> Rows()
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        using var textReader = new StreamReader(_hashing, utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        var reader = new CsvStreamReader(textReader, _manifest.File.Delimiter[0], _limits);
        List<string>? header;
        try { header = reader.ReadRecord(); }
        catch (DecoderFallbackException) { throw new DomainException("CSV_ENCODING_INVALID", "File is not valid UTF-8."); }
        if (header is null) throw new DomainException("CSV_EMPTY", "File has no header row.");
        var index = new Dictionary<string, int>();
        foreach (var (logical, physical) in _manifest.Columns)
        {
            var i = header.FindIndex(h => string.Equals(h.Trim(), physical, StringComparison.Ordinal));
            if (i < 0) throw new DomainException("CSV_COLUMN_NOT_FOUND", $"Header does not contain mapped column for '{logical}'.");
            index[logical] = i;
        }
        var dec = _manifest.File.DecimalSeparator[0];
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            List<string>? row;
            try { row = reader.ReadRecord(); }
            catch (DecoderFallbackException) { throw new DomainException("CSV_ENCODING_INVALID", "File is not valid UTF-8."); }
            if (row is null) break;
            if (row.Count == 1 && row[0].Length == 0) continue;
            _rows++;
            var parsed = ParseRow(row, index, dec, seenIds, _rows);
            if (parsed is not null)
            {
                _accepted++;
                yield return parsed;
            }
        }
        // drain to complete hash in case of trailing bytes
        _hashing.Drain();
        _completed = true;
    }

    public ErpImportSummary Summary()
    {
        if (!_completed) throw new InvalidOperationException("Rows() must be fully enumerated before Summary().");
        var hash = _hashing.HashHex();
        var hashMatches = string.Equals(hash, _manifest.File.Sha256, StringComparison.OrdinalIgnoreCase);
        var countMatches = _rows == _manifest.RecordCount;
        var coverage = _manifest.Completeness == "complete" && countMatches && hashMatches && _rejectedCount == 0 ? "COMPLETE" : "INCOMPLETE";
        return new ErpImportSummary(_rows, _accepted, _rejected, countMatches, hashMatches, coverage, hash);
    }

    private void Reject(long row, string code, string column)
    {
        _rejectedCount++;
        if (_rejected.Count < MaxRejectedDetails) _rejected.Add(new ErpRowError(row, code, column));
    }

    private ErpParsedRow? ParseRow(List<string> row, Dictionary<string, int> index, char dec, HashSet<string> seenIds, long rowNo)
    {
        string? Get(string col) => index.TryGetValue(col, out var i) && i < row.Count ? row[i] : null;
        var externalId = Get("externalId")?.Trim();
        if (string.IsNullOrEmpty(externalId)) { Reject(rowNo, "MISSING_REQUIRED", "externalId"); return null; }
        if (externalId.Length > 200) { Reject(rowNo, "VALUE_TOO_LONG", "externalId"); return null; }
        if (!seenIds.Add(externalId)) { Reject(rowNo, "DUPLICATE_EXTERNAL_ID", "externalId"); return null; }

        var currencyRaw = Get("currency")?.Trim();
        if (!CurrencyCode.TryParse(currencyRaw, out _)) { Reject(rowNo, "INVALID_CURRENCY", "currency"); return null; }
        var gross = ParseAmount(Get("grossTotal"), dec, "column:grossTotal");
        if (gross.Status == FieldStatus.Invalid) { Reject(rowNo, "INVALID_AMOUNT", "grossTotal"); return null; }
        var issue = FieldValues.Date(Get("issueDate"), "column:issueDate");
        if (issue.Status == FieldStatus.Invalid) { Reject(rowNo, "INVALID_DATE", "issueDate"); return null; }
        var net = ParseAmount(Get("netTotal"), dec, "column:netTotal");
        var vat = ParseAmount(Get("vatTotal"), dec, "column:vatTotal");
        if (net.Status == FieldStatus.Invalid || vat.Status == FieldStatus.Invalid) { Reject(rowNo, "INVALID_AMOUNT", "netTotal/vatTotal"); return null; }

        var posting = MapValue("postingState", Get("postingState"));
        ErpPostingState postingState;
        switch (posting)
        {
            case "posted": postingState = ErpPostingState.Posted; break;
            case "buffer": postingState = ErpPostingState.Buffer; break;
            case null:
                postingState = _manifest.PostingStates.Count == 1
                    ? (_manifest.PostingStates[0] == "posted" ? ErpPostingState.Posted : ErpPostingState.Buffer)
                    : ErpPostingState.Unknown;
                break;
            default: Reject(rowNo, "UNMAPPED_VALUE", "postingState"); return null;
        }
        var directionRaw = MapValue("direction", Get("direction")) ?? (_manifest.Direction == "both" ? null : _manifest.Direction);
        DocumentDirection direction;
        switch (directionRaw)
        {
            case "incoming": direction = DocumentDirection.Incoming; break;
            case "outgoing": direction = DocumentDirection.Outgoing; break;
            case null: direction = DocumentDirection.Unknown; break;
            default: Reject(rowNo, "UNMAPPED_VALUE", "direction"); return null;
        }
        var outOfScope = MapValue("outOfKsefScope", Get("outOfKsefScope")) is "true" or "1" or "yes";
        var ksef = Get("ksefNumber")?.Trim();
        var doc = new NormalizedDocument
        {
            Source = SourceSystem.Erp,
            SchemaVersion = ErpManifest.FormatId,
            ParserVersion = ParserVersion,
            KsefNumber = string.IsNullOrEmpty(ksef) ? FieldValue<string>.Missing("column:ksefNumber") : FieldValue<string>.Present(ksef, "column:ksefNumber"),
            InvoiceNumber = FieldValues.Text(Get("invoiceNumber"), "column:invoiceNumber"),
            DocumentType = FieldValues.Text(Get("documentType"), "column:documentType"),
            IssuerNip = FieldValues.Text(Get("issuerNip"), "column:issuerNip"),
            BuyerNip = FieldValues.Text(Get("buyerNip"), "column:buyerNip"),
            IssueDate = issue,
            Currency = FieldValue<string>.Present(currencyRaw!, "column:currency"),
            NetTotalDerived = net,
            VatTotalDerived = vat,
            GrossTotal = gross,
            Direction = direction,
            PostingState = postingState,
            OutOfKsefScope = outOfScope,
        };
        return new ErpParsedRow(rowNo, externalId, doc);
    }

    private static FieldValue<decimal> ParseAmount(string? raw, char dec, string path)
    {
        if (string.IsNullOrWhiteSpace(raw)) return FieldValue<decimal>.Missing(path);
        return DecimalText.TryParseWithSeparator(raw, dec, out var v) ? FieldValue<decimal>.Present(v, path, raw) : FieldValue<decimal>.Invalid(path, raw);
    }

    private string? MapValue(string column, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        if (_manifest.ValueMaps.TryGetValue(column, out var map)) return map.TryGetValue(v, out var mapped) ? mapped : "__unmapped__";
        return v.ToLowerInvariant();
    }
}

/// <summary>Read-only stream wrapper computing SHA-256 of all bytes read.</summary>
public sealed class HashingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly System.Security.Cryptography.IncrementalHash _hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
    private string? _final;

    public HashingReadStream(Stream inner) => _inner = inner;

    public long BytesRead { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = _inner.Read(buffer, offset, count);
        if (n > 0) { _hash.AppendData(buffer, offset, n); BytesRead += n; }
        return n;
    }

    public void Drain()
    {
        var buf = new byte[65536];
        while (Read(buf, 0, buf.Length) > 0) { }
    }

    public string HashHex() => _final ??= Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}
