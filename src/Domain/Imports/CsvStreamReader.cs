using System.Text;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Imports;

public sealed record CsvLimits(int MaxFieldLength = 4096, int MaxColumns = 200, long MaxRows = 2_000_000);

/// <summary>Streaming RFC 4180 CSV reader with bounded memory. Reads one record at a time; never loads the whole file.</summary>
public sealed class CsvStreamReader
{
    private readonly TextReader _reader;
    private readonly char _delimiter;
    private readonly CsvLimits _limits;
    private long _rows;

    public CsvStreamReader(TextReader reader, char delimiter, CsvLimits? limits = null)
    {
        _reader = reader;
        _delimiter = delimiter;
        _limits = limits ?? new CsvLimits();
    }

    public long RowsRead => _rows;

    /// <summary>Returns the next record or null at end of input.</summary>
    public List<string>? ReadRecord()
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;
        var anyChar = false;
        while (true)
        {
            var ci = _reader.Read();
            if (ci < 0)
            {
                if (inQuotes) throw new DomainException("CSV_UNTERMINATED_QUOTE", $"Unterminated quoted field at record {_rows + 1}.");
                if (!anyChar) return null;
                fields.Add(sb.ToString());
                return Complete(fields);
            }
            anyChar = true;
            var c = (char)ci;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (_reader.Peek() == '"') { _reader.Read(); Append(sb, '"'); }
                    else inQuotes = false;
                }
                else Append(sb, c);
                continue;
            }
            if (c == '"' && !fieldStarted && sb.Length == 0) { inQuotes = true; fieldStarted = true; continue; }
            if (c == _delimiter)
            {
                fields.Add(sb.ToString());
                sb.Clear();
                fieldStarted = false;
                // A delimiter always starts one more field, so a record with MaxColumns fields can contain at most MaxColumns - 1 delimiters.
                if (fields.Count >= _limits.MaxColumns) throw TooManyColumns();
                continue;
            }
            if (c == '\r')
            {
                if (_reader.Peek() == '\n') _reader.Read();
                fields.Add(sb.ToString());
                return Complete(fields);
            }
            if (c == '\n')
            {
                fields.Add(sb.ToString());
                return Complete(fields);
            }
            fieldStarted = true;
            Append(sb, c);
        }
    }

    private void Append(StringBuilder sb, char c)
    {
        if (sb.Length >= _limits.MaxFieldLength) throw new DomainException("CSV_FIELD_TOO_LONG", $"Field exceeds {_limits.MaxFieldLength} characters at record {_rows + 1}.");
        sb.Append(c);
    }

    private DomainException TooManyColumns() =>
        new("CSV_TOO_MANY_COLUMNS", $"Record {_rows + 1} has more than {_limits.MaxColumns} fields.");

    private List<string> Complete(List<string> fields)
    {
        if (fields.Count > _limits.MaxColumns) throw TooManyColumns();
        _rows++;
        if (_rows > _limits.MaxRows) throw new DomainException("CSV_TOO_MANY_ROWS", "File exceeds the row limit.");
        return fields;
    }
}

/// <summary>
/// Strict UTF-8 text source for CSV imports. Bytes are decoded with <c>new UTF8Encoding(false, throwOnInvalidBytes: true)</c> and without
/// byte-order-mark detection, so UTF-16/UTF-32 input (with or without a BOM) is never decoded as text. One leading UTF-8 BOM (U+FEFF) is
/// skipped. Invalid UTF-8, including an incomplete sequence at the end of the stream, and any NUL character (U+0000, which UTF-8 text
/// files do not contain but UTF-16/UTF-32 files without a BOM do) fail with <c>CSV_ENCODING_INVALID</c>. Callers that hash the raw
/// bytes keep hashing them: this reader only consumes the stream it is given.
/// </summary>
public sealed class StrictUtf8TextReader : TextReader
{
    public const string ErrorCode = "CSV_ENCODING_INVALID";
    private readonly StreamReader _inner;
    private bool _started;

    public StrictUtf8TextReader(Stream stream, int bufferSize = 65536, bool leaveOpen = true) =>
        _inner = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false, bufferSize, leaveOpen);

    public override int Peek()
    {
        if (!_started) Start();
        try { return _inner.Peek(); }
        catch (DecoderFallbackException) { throw InvalidUtf8(); }
    }

    public override int Read()
    {
        if (!_started) Start();
        int c;
        try { c = _inner.Read(); }
        catch (DecoderFallbackException) { throw InvalidUtf8(); }
        if (c == 0) throw new DomainException(ErrorCode, "File contains a NUL character; only UTF-8 text is accepted (UTF-16 and UTF-32 are not).");
        return c;
    }

    private void Start()
    {
        _started = true;
        try
        {
            if (_inner.Peek() == '\uFEFF') _inner.Read();
        }
        catch (DecoderFallbackException) { throw InvalidUtf8(); }
    }

    private static DomainException InvalidUtf8() =>
        new(ErrorCode, "File is not valid UTF-8; only UTF-8 text is accepted (UTF-16 and UTF-32 are not).");

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Amount guard for parsers that feed <c>numeric(18,2)</c> columns (documents.net_total/vat_total/gross_total,
/// bank_transactions.amount). PostgreSQL would silently round extra decimal places and reject magnitudes above 16 integer digits
/// with a runtime error; both are refused here at parse time instead. Trailing zeros beyond two places (1.500) are exact and allowed.
/// </summary>
public static class StoredAmount
{
    public const int Scale = 2;
    public const decimal MaxAbsolute = 9_999_999_999_999_999.99m;

    /// <summary>Returns null when <paramref name="value"/> is stored exactly, otherwise <c>SCALE_EXCEEDED</c> or <c>OUT_OF_RANGE</c>.</summary>
    public static string? Problem(decimal value) =>
        decimal.Round(value, Scale, MidpointRounding.ToZero) != value ? "SCALE_EXCEEDED"
        : Math.Abs(value) > MaxAbsolute ? "OUT_OF_RANGE"
        : null;
}

/// <summary>CSV writer that neutralizes spreadsheet formula injection in text cells (OWASP CSV injection guidance): text cells that
/// begin with = + - @ TAB or CR are prefixed with a single quote. Numeric cells are written from typed decimals only.</summary>
public sealed class SafeCsvWriter
{
    private readonly TextWriter _writer;
    private readonly char _delimiter;
    private bool _firstInRow = true;

    public SafeCsvWriter(TextWriter writer, char delimiter = ';')
    {
        _writer = writer;
        _delimiter = delimiter;
    }

    public SafeCsvWriter Text(string? value)
    {
        Separator();
        var v = NeutralizeFormula(value ?? string.Empty);
        if (v.IndexOfAny([_delimiter, '"', '\n', '\r']) >= 0) v = "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        _writer.Write(v);
        return this;
    }

    public SafeCsvWriter Number(decimal? value)
    {
        Separator();
        if (value.HasValue) _writer.Write(value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return this;
    }

    public void EndRow()
    {
        _writer.Write("\r\n");
        _firstInRow = true;
    }

    private void Separator()
    {
        if (!_firstInRow) _writer.Write(_delimiter);
        _firstInRow = false;
    }

    public static string NeutralizeFormula(string value) =>
        value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
}
