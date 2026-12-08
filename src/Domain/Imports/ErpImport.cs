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
    public const int MaxSourceSystemLength = 100;

    [JsonPropertyName("format")] public string Format { get; init; } = "";
    [JsonPropertyName("sourceSystem")] public string SourceSystem { get; init; } = "";
    [JsonPropertyName("exportedAt")] public DateTimeOffset? ExportedAt { get; init; }
    /// <summary>First issue date covered by the export (inclusive). Required.</summary>
    [JsonPropertyName("periodFrom")] public DateOnly? PeriodFrom { get; init; }
    /// <summary>Last issue date covered by the export (inclusive). Required.</summary>
    [JsonPropertyName("periodTo")] public DateOnly? PeriodTo { get; init; }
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

    // RespectNullableAnnotations: JSON null for a non-nullable property (file, columns, sourceSystem, file.sha256, ...) is a JsonException,
    // i.e. MANIFEST_INVALID, instead of a null that crashes later. Nulls inside dictionaries and lists are checked in Validate().
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 8, RespectNullableAnnotations = true, AllowDuplicateProperties = false };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Parses the stored manifest bytes: strict UTF-8 (a leading UTF-8 BOM is allowed; invalid UTF-8, UTF-16 and UTF-32 are
    /// MANIFEST_INVALID), then <see cref="Parse(string)"/>.</summary>
    public static ErpManifest Parse(byte[] utf8Json)
    {
        string json;
        try { json = StrictUtf8.GetString(utf8Json); }
        catch (DecoderFallbackException) { throw new DomainException("MANIFEST_INVALID", "Manifest is not valid UTF-8."); }
        return Parse(json);
    }

    /// <summary>Parses and validates a manifest. One leading U+FEFF (byte-order mark) is ignored.</summary>
    public static ErpManifest Parse(string json)
    {
        if (json.Length > 0 && json[0] == '﻿') json = json[1..];
        try
        {
            var m = JsonSerializer.Deserialize<ErpManifest>(json, JsonOptions)
                ?? throw new DomainException("MANIFEST_INVALID", "Manifest is empty.");
            m.Validate();
            return m;
        }
        catch (JsonException ex)
        {
            throw new DomainException("MANIFEST_INVALID", "Manifest is not valid JSON for format " + FormatId + (ex.Path is null ? "." : " (at " + ex.Path + ")."));
        }
    }

    public static readonly string[] RequiredColumns = ["externalId", "invoiceNumber", "currency", "grossTotal", "issueDate"];
    public static readonly string[] KnownColumns =
        ["externalId", "ksefNumber", "invoiceNumber", "documentType", "issuerNip", "buyerNip", "issueDate", "currency", "netTotal", "vatTotal", "grossTotal", "postingState", "direction", "outOfKsefScope"];

    /// <summary>Validates the whole manifest. Every violation is a <see cref="DomainException"/> with a MANIFEST_* code (never a
    /// NullReferenceException), so the import fails once with that code instead of being retried.</summary>
    public void Validate()
    {
        if (Format != FormatId) throw new DomainException("MANIFEST_UNSUPPORTED_FORMAT", "Unsupported manifest format.");
        if (SourceSystem is null || SourceSystem.Length > MaxSourceSystemLength)
            throw Invalid($"sourceSystem must be a string of at most {MaxSourceSystemLength} characters.");
        if (PeriodFrom is null || PeriodTo is null) throw Invalid("periodFrom and periodTo are required.");
        if (PeriodTo < PeriodFrom) throw Invalid("Manifest period is inverted.");
        if (Direction is not ("incoming" or "outgoing" or "both")) throw Invalid("Invalid direction.");
        if (Completeness is not ("complete" or "partial")) throw Invalid("Invalid completeness.");
        if (PostingStates is null || PostingStates.Count == 0 || PostingStates.Any(s => s is not ("buffer" or "posted")))
            throw Invalid("postingStates must list buffer and/or posted.");
        if (Columns is null) throw Invalid("columns is required.");
        foreach (var r in RequiredColumns)
            if (!Columns.ContainsKey(r)) throw new DomainException("MANIFEST_MISSING_COLUMN", $"Manifest does not map required column '{r}'.");
        foreach (var (k, v) in Columns)
        {
            if (!KnownColumns.Contains(k)) throw new DomainException("MANIFEST_UNKNOWN_COLUMN", $"Manifest maps unknown column '{k}'.");
            if (string.IsNullOrWhiteSpace(v)) throw Invalid($"Column mapping for '{k}' is empty.");
        }
        if (ValueMaps is null) throw Invalid("valueMaps must be an object.");
        foreach (var (k, map) in ValueMaps)
            if (map is null || map.Values.Any(v => v is null)) throw Invalid($"valueMaps.{k} must map source values to strings.");
        if (File is null) throw Invalid("file is required.");
        if (File.Delimiter is not (";" or "," or "\t")) throw Invalid("Unsupported delimiter.");
        if (File.DecimalSeparator is not ("." or ",")) throw Invalid("Unsupported decimal separator.");
        if (File.Encoding is not "utf-8") throw Invalid("Only utf-8 encoding is supported.");
        if (File.Sha256 is not { Length: 64 } || !File.Sha256.All(char.IsAsciiHexDigit)) throw Invalid("file.sha256 must be a hex SHA-256 digest.");
    }

    private static DomainException Invalid(string message) => new("MANIFEST_INVALID", message);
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

/// <param name="RowsRead">Non-blank data rows read.</param>
/// <param name="Accepted">Rows returned by <see cref="ErpNeutralImporter.Rows"/>.</param>
/// <param name="Rejected">Details of the first <see cref="ErpNeutralImporter.MaxRejectedDetails"/> rejected rows only.</param>
/// <param name="RejectedCount">Number of all rejected rows (not capped).</param>
public sealed record ErpImportSummary(long RowsRead, long Accepted, IReadOnlyList<ErpRowError> Rejected, long RejectedCount, bool CountMatches, bool HashMatches,
    string CoverageStatus, string ActualSha256);

/// <summary>Streaming parser for a neutral ERP CSV export against its manifest. Memory is bounded by one record; the SHA-256 of the
/// file is computed while reading. Rows with invalid values, or outside the declared period, direction or posting states, are rejected
/// (counted) rather than guessed; any rejection, count mismatch, hash mismatch or a partial manifest yields INCOMPLETE coverage.</summary>
public sealed class ErpNeutralImporter : IDisposable
{
    public const string ParserVersion = "ERP-NEUTRAL-1.0";
    public const int MaxRejectedDetails = 1000;

    private readonly ErpManifest _manifest;
    private readonly HashingReadStream _hashing;
    private readonly CsvLimits? _limits;
    private readonly DateOnly _periodFrom;
    private readonly DateOnly _periodTo;
    private readonly List<ErpRowError> _rejected = [];
    private long _rejectedCount;
    private long _rows;
    private long _accepted;
    private bool _completed;

    public ErpNeutralImporter(ErpManifest manifest, Stream csv, CsvLimits? limits = null)
    {
        manifest.Validate();
        _manifest = manifest;
        _periodFrom = manifest.PeriodFrom!.Value;
        _periodTo = manifest.PeriodTo!.Value;
        _hashing = new HashingReadStream(csv);
        _limits = limits;
    }

    public void Dispose() => _hashing.Dispose();

    public IEnumerable<ErpParsedRow> Rows()
    {
        // Strict UTF-8: invalid bytes, UTF-16/UTF-32 and NUL characters fail with CSV_ENCODING_INVALID. The hash covers the raw bytes.
        using var textReader = new StrictUtf8TextReader(_hashing, bufferSize: 65536, leaveOpen: true);
        var reader = new CsvStreamReader(textReader, _manifest.File.Delimiter[0], _limits);
        var header = reader.ReadRecord() ?? throw new DomainException("CSV_EMPTY", "File has no header row.");
        var index = new Dictionary<string, int>();
        foreach (var (logical, physical) in _manifest.Columns)
        {
            var i = header.FindIndex(h => string.Equals(h.Trim(), physical, StringComparison.Ordinal));
            if (i < 0) throw new DomainException("CSV_COLUMN_NOT_FOUND", $"Header does not contain mapped column for '{logical}'.");
            index[logical] = i;
        }
        var dec = _manifest.File.DecimalSeparator[0];
        var acceptedIds = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadRecord() is { } row)
        {
            if (row.Count == 1 && row[0].Length == 0) continue;
            _rows++;
            var parsed = ParseRow(row, index, dec, acceptedIds, _rows);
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
        return new ErpImportSummary(_rows, _accepted, _rejected, _rejectedCount, countMatches, hashMatches, coverage, hash);
    }

    private ErpParsedRow? Reject(long row, string code, string column)
    {
        _rejectedCount++;
        if (_rejected.Count < MaxRejectedDetails) _rejected.Add(new ErpRowError(row, code, column));
        return null;
    }

    /// <summary>Checks run in a fixed order and the first failure rejects the row (docs/formats/erp-neutral-v1.md §4). The duplicate
    /// check runs last, against the identifiers of rows already accepted, so a rejected row never reserves its identifier.</summary>
    private ErpParsedRow? ParseRow(List<string> row, Dictionary<string, int> index, char dec, HashSet<string> acceptedIds, long rowNo)
    {
        string? Get(string col) => index.TryGetValue(col, out var i) && i < row.Count ? row[i] : null;
        var externalId = Get("externalId")?.Trim();
        if (string.IsNullOrEmpty(externalId)) return Reject(rowNo, "MISSING_REQUIRED", "externalId");
        if (externalId.Length > 200) return Reject(rowNo, "VALUE_TOO_LONG", "externalId");

        var currencyRaw = Get("currency")?.Trim();
        if (!CurrencyCode.TryParse(currencyRaw, out _)) return Reject(rowNo, "INVALID_CURRENCY", "currency");
        var gross = ParseAmount(Get("grossTotal"), dec, "column:grossTotal", out var grossError);
        if (grossError is not null) return Reject(rowNo, grossError, "grossTotal");
        var issue = FieldValues.Date(Get("issueDate"), "column:issueDate");
        if (issue.Status == FieldStatus.Invalid) return Reject(rowNo, "INVALID_DATE", "issueDate");
        if (issue.Status == FieldStatus.Present && (issue.Value < _periodFrom || issue.Value > _periodTo))
            return Reject(rowNo, "OUTSIDE_DECLARED_PERIOD", "issueDate");
        var net = ParseAmount(Get("netTotal"), dec, "column:netTotal", out var netError);
        if (netError is not null) return Reject(rowNo, netError, "netTotal");
        var vat = ParseAmount(Get("vatTotal"), dec, "column:vatTotal", out var vatError);
        if (vatError is not null) return Reject(rowNo, vatError, "vatTotal");

        ErpPostingState postingState;
        switch (MapValue("postingState", Get("postingState")))
        {
            case "posted": postingState = ErpPostingState.Posted; break;
            case "buffer": postingState = ErpPostingState.Buffer; break;
            case null:
                var declared = _manifest.PostingStates.Distinct(StringComparer.Ordinal).ToList();
                postingState = declared.Count == 1 ? (declared[0] == "posted" ? ErpPostingState.Posted : ErpPostingState.Buffer) : ErpPostingState.Unknown;
                break;
            default: return Reject(rowNo, "UNMAPPED_VALUE", "postingState");
        }
        if (postingState != ErpPostingState.Unknown && !_manifest.PostingStates.Contains(postingState == ErpPostingState.Posted ? "posted" : "buffer"))
            return Reject(rowNo, "POSTING_STATE_NOT_DECLARED", "postingState");

        DocumentDirection direction;
        switch (MapValue("direction", Get("direction")) ?? (_manifest.Direction == "both" ? null : _manifest.Direction))
        {
            case "incoming": direction = DocumentDirection.Incoming; break;
            case "outgoing": direction = DocumentDirection.Outgoing; break;
            case null: direction = DocumentDirection.Unknown; break;
            default: return Reject(rowNo, "UNMAPPED_VALUE", "direction");
        }
        if ((_manifest.Direction == "incoming" && direction == DocumentDirection.Outgoing) || (_manifest.Direction == "outgoing" && direction == DocumentDirection.Incoming))
            return Reject(rowNo, "DIRECTION_NOT_DECLARED", "direction");

        bool outOfScope;
        switch (MapValue("outOfKsefScope", Get("outOfKsefScope")))
        {
            case "true" or "1" or "yes": outOfScope = true; break;
            case "false" or "0" or "no" or null: outOfScope = false; break;
            default: return Reject(rowNo, "UNMAPPED_VALUE", "outOfKsefScope");
        }

        if (!acceptedIds.Add(externalId)) return Reject(rowNo, "DUPLICATE_EXTERNAL_ID", "externalId");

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

    /// <summary>Parses an optional amount. Empty is Missing (never zero). Sets <paramref name="error"/> for text that is not an amount
    /// (INVALID_AMOUNT) or that the numeric(18,2) column could not store exactly (AMOUNT_SCALE_EXCEEDED, AMOUNT_OUT_OF_RANGE).</summary>
    private static FieldValue<decimal> ParseAmount(string? raw, char dec, string path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return FieldValue<decimal>.Missing(path);
        if (!DecimalText.TryParseWithSeparator(raw, dec, out var v))
        {
            error = "INVALID_AMOUNT";
            return FieldValue<decimal>.Invalid(path, raw);
        }
        if (StoredAmount.Problem(v) is { } problem)
        {
            error = "AMOUNT_" + problem;
            return FieldValue<decimal>.Invalid(path, raw);
        }
        return FieldValue<decimal>.Present(v, path, raw);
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
