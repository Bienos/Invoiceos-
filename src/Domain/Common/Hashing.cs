using System.Security.Cryptography;
using System.Text;

namespace InvoiceOS.Domain.Common;

public static class Hashing
{
    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string Sha256Base64(ReadOnlySpan<byte> data) => Convert.ToBase64String(SHA256.HashData(data));

    /// <summary>Stable hash over an ordered list of components. Components are length-prefixed so that concatenation ambiguity
    /// cannot produce collisions between different tuples.</summary>
    public static string StableKey(params string?[] components)
    {
        var sb = new StringBuilder();
        foreach (var c in components)
        {
            var s = c ?? "␀";
            sb.Append(s.Length).Append(':').Append(s).Append('|');
        }
        return Sha256Hex(sb.ToString());
    }

    public static async Task<(string Sha256Hex, long Length)> Sha256HexAsync(Stream stream, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            total += read;
        }
        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }
}
