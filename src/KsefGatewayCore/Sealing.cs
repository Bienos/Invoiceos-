using System.Security.Cryptography;
using System.Text;

namespace InvoiceOS.KsefGateway;

/// <summary>
/// AES-256-GCM sealing of gateway secrets (KSeF credentials, export and session keys, unpacked export pages). Every seal is bound to its
/// purpose and owner through associated data (tenant|company|connection|purpose|…), so ciphertext copied to another row or tenant fails
/// authentication. Format: version(1) | nonce(12) | tag(16) | ciphertext.
/// </summary>
public sealed class SealingKeyRing
{
    private const byte Version = 1;
    private readonly Dictionary<string, byte[]> _keys;

    public SealingKeyRing(IReadOnlyDictionary<string, string> keys, string activeKeyRef)
    {
        _keys = keys.ToDictionary(kv => kv.Key, kv => Convert.FromBase64String(kv.Value), StringComparer.Ordinal);
        if (!_keys.TryGetValue(activeKeyRef, out var active) || active.Length != 32) throw new InvalidOperationException("Active sealing key missing or not 256-bit.");
        ActiveKeyRef = activeKeyRef;
    }

    public string ActiveKeyRef { get; }

    public static string Binding(params object[] parts) => "invoiceos-gw-seal|v1|" + string.Join('|', parts.Select(p => p switch
    {
        Guid g => g.ToString("D"),
        _ => Convert.ToString(p, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    }));

    public byte[] Seal(ReadOnlySpan<byte> plaintext, string binding)
    {
        var key = _keys[ActiveKeyRef];
        var output = new byte[1 + 12 + 16 + plaintext.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, 12);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plaintext, output.AsSpan(29), output.AsSpan(13, 16), Encoding.UTF8.GetBytes(binding));
        return output;
    }

    public byte[] Open(string keyRef, ReadOnlySpan<byte> sealedData, string binding)
    {
        if (!_keys.TryGetValue(keyRef, out var key)) throw new GatewayFault(500, "SEALING_KEY_UNAVAILABLE", "Sealing key reference is not configured.");
        if (sealedData.Length < 29 || sealedData[0] != Version) throw new GatewayFault(500, "SEALED_DATA_INVALID", "Sealed data format is invalid.");
        var plain = new byte[sealedData.Length - 29];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(sealedData.Slice(1, 12), sealedData[29..], sealedData.Slice(13, 16), plain, Encoding.UTF8.GetBytes(binding));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new GatewayFault(500, "SEALED_DATA_INVALID", "Sealed data failed authentication.");
        }
        return plain;
    }
}
