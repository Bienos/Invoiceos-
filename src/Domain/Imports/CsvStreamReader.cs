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
                if (fields.Count > _limits.MaxColumns) throw new DomainException("CSV_TOO_MANY_COLUMNS", "Record exceeds the column limit.");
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

    private List<string> Complete(List<string> fields)
    {
        _rows++;
        if (_rows > _limits.MaxRows) throw new DomainException("CSV_TOO_MANY_ROWS", "File exceeds the row limit.");
        return fields;
    }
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
