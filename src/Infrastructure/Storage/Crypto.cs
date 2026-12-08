using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>
/// Local master key provider (AES-256-GCM key wrapping) for development, tests and customer-managed deployments that supply
/// their own key file. Not production-grade for the hosted service: production uses a KMS-backed provider.
/// </summary>
public sealed class LocalMasterKeyProvider : IMasterKeyProvider
{
    private readonly byte[] _key;
    public string MasterKeyRef { get; }
    public bool IsProductionGrade => false;

    public LocalMasterKeyProvider(byte[] key, string keyRef)
    {
        if (key.Length != 32) throw new ArgumentException("Master key must be 32 bytes.", nameof(key));
        _key = key.ToArray();
        MasterKeyRef = keyRef;
    }

    public static LocalMasterKeyProvider FromBase64(string base64, string keyRef = "local:v1") => new(Convert.FromBase64String(base64), keyRef);

    public Task<byte[]> WrapAsync(ReadOnlyMemory<byte> dataKey, string context, CancellationToken ct)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct2 = new byte[dataKey.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(_key, 16);
        gcm.Encrypt(nonce, dataKey.Span, ct2, tag, Encoding.UTF8.GetBytes(context));
        return Task.FromResult(nonce.Concat(tag).Concat(ct2).ToArray());
    }

    public Task<byte[]> UnwrapAsync(ReadOnlyMemory<byte> wrappedKey, string masterKeyRef, string context, CancellationToken ct)
    {
        if (!string.Equals(masterKeyRef, MasterKeyRef, StringComparison.Ordinal))
            throw new CryptographicException("Wrapped key belongs to a different master key.");
        var w = wrappedKey.Span;
        var plain = new byte[w.Length - 28];
        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(w[..12], w[28..], w[12..28], plain, Encoding.UTF8.GetBytes(context));
        return Task.FromResult(plain);
    }
}

/// <summary>Per-tenant data keys: created at office creation, unwrapped on demand, cached briefly in memory per tenant only.</summary>
public sealed class TenantKeyRing(IMasterKeyProvider master, TimeProvider time)
{
    private readonly ConcurrentDictionary<(Guid Tenant, Guid KeyId), (byte[] Key, DateTimeOffset Expires)> _cache = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    public IMasterKeyProvider Master => master;

    public static string Context(Guid tenantId) => $"invoiceos-tenant-key|{tenantId:D}";

    public async Task<(byte[] Wrapped, string MasterRef)> NewWrappedKeyAsync(Guid tenantId, CancellationToken ct)
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        try { return (await master.WrapAsync(dek, Context(tenantId), ct), master.MasterKeyRef); }
        finally { CryptographicOperations.ZeroMemory(dek); }
    }

    /// <summary>For office creation: the id is assigned by the database, so wrapping happens with a pre-generated id.</summary>
    public async Task<(byte[] Wrapped, string MasterRef)> NewWrappedKeyForAsync(Guid tenantId, CancellationToken ct) => await NewWrappedKeyAsync(tenantId, ct);

    public async Task<(Guid KeyId, byte[] Key)> ActiveKeyAsync(DbSession s)
    {
        var row = await s.QuerySingleOrDefaultAsync<(Guid KeyId, byte[] Wrapped, string MasterRef)>(
            "SELECT key_id, wrapped_key, master_key_ref FROM app.tenant_keys WHERE tenant_id = app.tenant_id() AND status = 'ACTIVE'");
        if (row.KeyId == Guid.Empty) throw new InvalidOperationException("Tenant has no active data key.");
        return (row.KeyId, await UnwrapCachedAsync(s.Context.TenantId, row.KeyId, row.Wrapped, row.MasterRef, s.Ct));
    }

    public async Task<byte[]> KeyAsync(DbSession s, Guid keyId)
    {
        var row = await s.QuerySingleOrDefaultAsync<(Guid KeyId, byte[] Wrapped, string MasterRef, string Status)>(
            "SELECT key_id, wrapped_key, master_key_ref, status FROM app.tenant_keys WHERE tenant_id = app.tenant_id() AND key_id = @keyId", new { keyId });
        if (row.KeyId == Guid.Empty || row.Status == "DESTROYED") throw new CryptographicException("Data key unavailable.");
        return await UnwrapCachedAsync(s.Context.TenantId, row.KeyId, row.Wrapped, row.MasterRef, s.Ct);
    }

    private async Task<byte[]> UnwrapCachedAsync(Guid tenant, Guid keyId, byte[] wrapped, string masterRef, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue((tenant, keyId), out var c) && c.Expires > now) return c.Key;
        var key = await master.UnwrapAsync(wrapped, masterRef, Context(tenant), ct);
        _cache[(tenant, keyId)] = (key, now + Ttl);
        return key;
    }

    public void Evict(Guid tenant)
    {
        foreach (var k in _cache.Keys.Where(k => k.Tenant == tenant).ToList()) _cache.TryRemove(k, out _);
    }
}

/// <summary>
/// Chunked AES-256-GCM ("IOS1"). Per-object key = HKDF(tenant key, object binding), 64 KiB chunks, nonce = chunk counter,
/// AAD = binding + chunk index + final flag, so chunks cannot be reordered, truncated or moved between objects/tenants.
/// </summary>
public static class ObjectCipher
{
    private static readonly byte[] Magic = "IOS1"u8.ToArray();
    public const int ChunkSize = 64 * 1024;

    public static string Binding(Guid tenant, Guid company, Guid objectId) => $"{tenant:D}|{company:D}|{objectId:D}";

    private static byte[] DeriveKey(byte[] tenantKey, string binding) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, tenantKey, 32, salt: "invoiceos-object-v1"u8.ToArray(), info: Encoding.UTF8.GetBytes(binding));

    private static byte[] Aad(string binding, long index, bool final)
    {
        var b = Encoding.UTF8.GetBytes(binding);
        var aad = new byte[b.Length + 9];
        b.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(b.Length), index);
        aad[^1] = final ? (byte)1 : (byte)0;
        return aad;
    }

    private static byte[] Nonce(long index)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), index);
        return n;
    }

    /// <summary>Encrypts <paramref name="plain"/> into <paramref name="output"/>; returns plaintext SHA-256 and length.</summary>
    public static async Task<(byte[] Sha256, long Length)> EncryptAsync(Stream plain, Stream output, byte[] tenantKey, string binding, CancellationToken ct)
    {
        var key = DeriveKey(tenantKey, binding);
        using var gcm = new AesGcm(key, 16);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await output.WriteAsync(Magic, ct);
        var buf = new byte[ChunkSize];
        var next = new byte[ChunkSize];
        var len = await FillAsync(plain, buf, ct);
        long index = 0, total = 0;
        while (true)
        {
            var nextLen = len == ChunkSize ? await FillAsync(plain, next, ct) : 0;
            var final = nextLen == 0;
            sha.AppendData(buf, 0, len);
            total += len;
            var cipher = new byte[len];
            var tag = new byte[16];
            gcm.Encrypt(Nonce(index), buf.AsSpan(0, len), cipher, tag, Aad(binding, index, final));
            var header = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(header, len);
            header[4] = final ? (byte)1 : (byte)0;
            await output.WriteAsync(header, ct);
            await output.WriteAsync(cipher, ct);
            await output.WriteAsync(tag, ct);
            if (final) break;
            (buf, next) = (next, buf);
            len = nextLen;
            index++;
        }
        CryptographicOperations.ZeroMemory(key);
        return (sha.GetHashAndReset(), total);
    }

    public static async Task DecryptAsync(Stream encrypted, Stream output, byte[] tenantKey, string binding, CancellationToken ct)
    {
        var key = DeriveKey(tenantKey, binding);
        using var gcm = new AesGcm(key, 16);
        var magic = new byte[4];
        if (await FillAsync(encrypted, magic, ct) != 4 || !magic.AsSpan().SequenceEqual(Magic)) throw new CryptographicException("Unknown object format.");
        long index = 0;
        var header = new byte[5];
        while (true)
        {
            if (await FillAsync(encrypted, header, ct) != 5) throw new CryptographicException("Object truncated.");
            var len = BinaryPrimitives.ReadInt32BigEndian(header);
            var final = header[4] == 1;
            if (len < 0 || len > ChunkSize) throw new CryptographicException("Invalid chunk.");
            var cipher = new byte[len];
            var tag = new byte[16];
            if (await FillAsync(encrypted, cipher, ct) != len || await FillAsync(encrypted, tag, ct) != 16) throw new CryptographicException("Object truncated.");
            var plain = new byte[len];
            gcm.Decrypt(Nonce(index), cipher, tag, plain, Aad(binding, index, final));
            await output.WriteAsync(plain, ct);
            if (final) break;
            index++;
        }
        CryptographicOperations.ZeroMemory(key);
    }

    private static async Task<int> FillAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        return read;
    }
}
