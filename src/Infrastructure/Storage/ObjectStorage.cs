using System.Security.Cryptography;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>Filesystem blob store for local development, tests and single-node customer-managed deployments.</summary>
public sealed class FileSystemBlobStore : IBlobStore, IBlobListing
{
    private readonly string _root;
    public string Name => "filesystem";

    public FileSystemBlobStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    private string PathFor(string key)
    {
        if (key.Contains("..", StringComparison.Ordinal) || key.StartsWith('/') || key.Contains('\\', StringComparison.Ordinal))
            throw new ArgumentException("Invalid storage key.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(_root, key));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new ArgumentException("Invalid storage key.", nameof(key));
        return full;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken ct)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) throw new IOException("Object already exists (objects are immutable).");
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            await content.CopyToAsync(f, ct);
            await f.FlushAsync(ct);
        }
        File.Move(tmp, path);
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) =>
        Task.FromResult<Stream>(new FileStream(PathFor(key), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous));

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(File.Exists(PathFor(key)));

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        var path = PathFor(key);
        File.Delete(path); // no exception when the file does not exist
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var dir = Path.Combine(_root, prefix.TrimEnd('/'));
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            ct.ThrowIfCancellationRequested();
            yield return Path.GetRelativePath(_root, f).Replace(Path.DirectorySeparatorChar, '/');
        }
        await Task.CompletedTask;
    }
}

public sealed record StoredObject(Guid Id, Guid CompanyId, string Kind, byte[] Sha256, long Size, string ContentType)
{
    public string Sha256Hex => Convert.ToHexStringLower(Sha256);
}

/// <summary>
/// Private encrypted object storage. Metadata row (RLS-protected) + encrypted blob under t/{tenant}/c/{company}/{id}.
/// Reads go through the metadata row, so a caller without company access cannot even resolve the storage key.
/// </summary>
public sealed class ObjectStorage(IBlobStore blobs, TenantKeyRing keys)
{
    public const long MaxObjectBytes = 2L * 1024 * 1024 * 1024;

    public async Task<StoredObject> PutAsync(DbSession s, Guid companyId, string kind, string contentType, Stream plain, Guid? createdBy = null)
    {
        s.Context.Require(companyId, Domain.Security.Permission.None);
        var id = Guid.CreateVersion7();
        var (keyId, key) = await keys.ActiveKeyAsync(s);
        var storageKey = $"t/{s.Context.TenantId:N}/c/{companyId:N}/{DateTime.UtcNow:yyyy/MM}/{id:N}";
        var binding = ObjectCipher.Binding(s.Context.TenantId, companyId, id);
        var tmp = Path.Combine(Path.GetTempPath(), "ios-enc-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] sha; long len;
            await using (var enc = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                (sha, len) = await ObjectCipher.EncryptAsync(new LimitedReadStream(plain, MaxObjectBytes), enc, key, binding, s.Ct);
                enc.Position = 0;
                await blobs.PutAsync(storageKey, enc, s.Ct);
            }
            await s.ExecuteAsync("""
                INSERT INTO app.objects (tenant_id, company_id, id, kind, sha256, size_bytes, content_type, storage_key, key_id, created_by)
                VALUES (app.tenant_id(), @companyId, @id, @kind, @sha, @len, @contentType, @storageKey, @keyId, @createdBy)
                """, new { companyId, id, kind, sha, len, contentType, storageKey, keyId, createdBy = createdBy ?? s.Context.UserId });
            return new StoredObject(id, companyId, kind, sha, len, contentType);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public Task<StoredObject> PutBytesAsync(DbSession s, Guid companyId, string kind, string contentType, byte[] content) =>
        PutAsync(s, companyId, kind, contentType, new MemoryStream(content, writable: false));

    public async Task<StoredObject?> GetMetadataAsync(DbSession s, Guid companyId, Guid id)
    {
        var row = await s.QuerySingleOrDefaultAsync<(Guid Id, Guid CompanyId, string Kind, byte[] Sha, long Size, string ContentType)>(
            "SELECT id, company_id, kind, sha256, size_bytes, content_type FROM app.objects WHERE company_id = @companyId AND id = @id", new { companyId, id });
        return row.Id == Guid.Empty ? null : new StoredObject(row.Id, row.CompanyId, row.Kind, row.Sha, row.Size, row.ContentType);
    }

    /// <summary>Decrypts into <paramref name="output"/> and verifies the plaintext hash recorded at write time.</summary>
    public async Task<StoredObject> ReadAsync(DbSession s, Guid companyId, Guid id, Stream output)
    {
        var row = await s.QuerySingleOrDefaultAsync<(Guid Id, string Kind, byte[] Sha, long Size, string ContentType, string StorageKey, Guid KeyId)>(
            "SELECT id, kind, sha256, size_bytes, content_type, storage_key, key_id FROM app.objects WHERE company_id = @companyId AND id = @id",
            new { companyId, id });
        if (row.Id == Guid.Empty) throw AppException.NotFound("Plik");
        Stream enc;
        try { enc = await blobs.OpenReadAsync(row.StorageKey, s.Ct); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Re-encryption (KeyRetirementService) may have swapped the object onto a new blob and deleted the old one after this
            // row was read. Read committed: the re-read sees the swap. Anything else is a genuinely missing blob.
            var moved = await s.QuerySingleOrDefaultAsync<(string StorageKey, Guid KeyId)>(
                "SELECT storage_key, key_id FROM app.objects WHERE company_id = @companyId AND id = @id", new { companyId, id });
            if (moved.StorageKey is null || moved.StorageKey == row.StorageKey) throw;
            row = row with { StorageKey = moved.StorageKey, KeyId = moved.KeyId };
            enc = await blobs.OpenReadAsync(row.StorageKey, s.Ct);
        }
        await using var _ = enc;
        var key = await keys.KeyAsync(s, row.KeyId);
        await using var hashing = new HashingWriteStream(output);
        await ObjectCipher.DecryptAsync(enc, hashing, key, ObjectCipher.Binding(s.Context.TenantId, companyId, id), s.Ct);
        if (!CryptographicOperations.FixedTimeEquals(hashing.Hash(), row.Sha) || hashing.Written != row.Size)
            throw new CryptographicException("Stored object failed integrity verification.");
        return new StoredObject(row.Id, companyId, row.Kind, row.Sha, row.Size, row.ContentType);
    }

    public async Task<byte[]> ReadBytesAsync(DbSession s, Guid companyId, Guid id)
    {
        using var ms = new MemoryStream();
        await ReadAsync(s, companyId, id, ms);
        return ms.ToArray();
    }
}

internal sealed class LimitedReadStream(Stream inner, long max) : Stream
{
    private long _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await inner.ReadAsync(buffer, cancellationToken));
    private int Count(int n)
    {
        _read += n;
        if (_read > max) throw new InvalidDataException("Object exceeds the maximum allowed size.");
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class HashingWriteStream(Stream inner) : Stream
{
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    public long Written { get; private set; }
    public byte[] Hash() => _sha.GetHashAndReset();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => Written;
    public override long Position { get => Written; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
    {
        _sha.AppendData(buffer, offset, count);
        Written += count;
        inner.Write(buffer, offset, count);
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _sha.AppendData(buffer.Span);
        Written += buffer.Length;
        await inner.WriteAsync(buffer, cancellationToken);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) _sha.Dispose();
        base.Dispose(disposing);
    }
}
