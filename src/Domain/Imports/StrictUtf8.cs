using System.Text;

namespace InvoiceOS.Domain.Imports;

/// <summary>
/// Strict UTF-8 text input for import formats that are defined as UTF-8 only. A UTF-8 byte order mark is skipped;
/// any invalid byte sequence (including UTF-16/UTF-32 content and its BOMs) throws instead of being replaced with U+FFFD,
/// so the caller can reject the file rather than import altered text.
/// </summary>
public static class StrictUtf8
{
    /// <summary>The preamble (BOM) is declared so that <see cref="StreamReader"/> skips a leading UTF-8 BOM; nothing is ever encoded with it.</summary>
    public static readonly UTF8Encoding Encoding = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    public static StreamReader OpenReader(Stream input, bool leaveOpen = false) =>
        new(input, Encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: leaveOpen);

    /// <summary>True for a record whose every field is empty or whitespace (blank line); import formats skip such records.</summary>
    public static bool IsBlank(IReadOnlyList<string> record) => record.All(string.IsNullOrWhiteSpace);
}
