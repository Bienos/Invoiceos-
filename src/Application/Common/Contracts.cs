namespace InvoiceOS.Application.Common;

/// <summary>Keyset page. <see cref="NextCursor"/> is opaque to clients.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor, long? TotalEstimate = null);

public static class Paging
{
    public const int DefaultSize = 50;
    public const int MaxSize = 200;

    public static int Size(int? requested) => Math.Clamp(requested ?? DefaultSize, 1, MaxSize);

    public static string Encode(params string[] parts) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(string.Join('\u001f', parts))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string[]? Decode(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 400) return null;
        try
        {
            var s = cursor.Replace('-', '+').Replace('_', '/');
            s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)).Split('\u001f');
        }
        catch (FormatException)
        {
            throw AppException.Invalid("CURSOR_INVALID", "Nieprawidłowy kursor stronicowania.");
        }
    }
}

/// <summary>Status of an external capability shown to users. Unavailable capabilities are labelled, never faked.</summary>
public sealed record CapabilityStatus(string Key, string Mode, bool Available, string? Reason);
