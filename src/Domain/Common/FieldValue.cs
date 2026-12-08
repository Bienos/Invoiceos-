namespace InvoiceOS.Domain.Common;

public enum FieldStatus
{
    Present = 1,
    Missing = 2,
    Invalid = 3,
    NotApplicable = 4,
}

/// <summary>A normalized value with typed provenance. Missing is never coerced to zero; invalid input keeps its raw lexical form
/// for audit (stored only in restricted storage, never logged).</summary>
public readonly record struct FieldValue<T>(FieldStatus Status, T? Value, string? SourcePath, string? RawText)
{
    public static FieldValue<T> Present(T value, string? sourcePath, string? raw = null) => new(FieldStatus.Present, value, sourcePath, raw);

    public static FieldValue<T> Missing(string? sourcePath) => new(FieldStatus.Missing, default, sourcePath, null);

    public static FieldValue<T> Invalid(string? sourcePath, string? raw) => new(FieldStatus.Invalid, default, sourcePath, raw);

    public static FieldValue<T> NotApplicable() => new(FieldStatus.NotApplicable, default, null, null);

    public bool IsPresent => Status == FieldStatus.Present;
}

public static class FieldValues
{
    public static FieldValue<decimal> Decimal(string? raw, string path)
    {
        if (raw is null) return FieldValue<decimal>.Missing(path);
        if (string.IsNullOrWhiteSpace(raw)) return FieldValue<decimal>.Missing(path);
        return DecimalText.TryParseStrict(raw, out var d) ? FieldValue<decimal>.Present(d, path, raw) : FieldValue<decimal>.Invalid(path, raw);
    }

    public static FieldValue<string> Text(string? raw, string path) =>
        string.IsNullOrWhiteSpace(raw) ? FieldValue<string>.Missing(path) : FieldValue<string>.Present(raw.Trim(), path, raw);

    public static FieldValue<DateOnly> Date(string? raw, string path)
    {
        if (string.IsNullOrWhiteSpace(raw)) return FieldValue<DateOnly>.Missing(path);
        return DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
            ? FieldValue<DateOnly>.Present(d, path, raw)
            : FieldValue<DateOnly>.Invalid(path, raw);
    }
}
