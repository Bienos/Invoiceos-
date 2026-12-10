using System.Net;
using System.Runtime.CompilerServices;
using Amazon.S3;
using Amazon.S3.Model;
using InvoiceOS.Application.Common;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>
/// S3 blob store (gap G-2). Blobs are already encrypted by <see cref="ObjectCipher"/> under the tenant's data key; the bucket adds
/// server-side encryption (SSE-KMS with <paramref name="kmsKeyId"/>, otherwise the bucket default). Write-once like the filesystem store:
/// PutObject with If-None-Match "*", so an existing key is never overwritten, and a SHA-256 checksum the service verifies on upload.
/// A missing object surfaces as <see cref="FileNotFoundException"/>, the same contract as <see cref="FileSystemBlobStore"/>.
/// Delete removes the current version; with bucket versioning enabled, noncurrent versions remain until the bucket's lifecycle rule
/// expires them (part of the erasure guarantee; see runbook §9).
/// </summary>
public sealed class S3BlobStore(IAmazonS3 s3, string bucket, string? prefix = null, string? kmsKeyId = null) : IBlobStore, IBlobListing
{
    private readonly string _prefix = NormalizePrefix(prefix);
    public string Name => "s3";

    private static string NormalizePrefix(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        var t = p.Trim().Trim('/');
        if (t.Contains("..", StringComparison.Ordinal)) throw new ArgumentException("Invalid blob prefix.", nameof(p));
        return t + "/";
    }

    private string KeyFor(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Contains("..", StringComparison.Ordinal) || key.StartsWith('/') || key.Contains('\\', StringComparison.Ordinal))
            throw new ArgumentException("Invalid storage key.", nameof(key));
        return _prefix + key;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken ct)
    {
        var objectKey = KeyFor(key);
        // The SDK needs a length: callers pass seekable temp files; anything else is buffered to a temporary file first.
        Stream body = content;
        FileStream? spill = null;
        try
        {
            if (!content.CanSeek)
            {
                spill = new FileStream(Path.Combine(Path.GetTempPath(), "ios-s3-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                await content.CopyToAsync(spill, ct);
                spill.Position = 0;
                body = spill;
            }
            var request = new PutObjectRequest
            {
                BucketName = bucket,
                Key = objectKey,
                InputStream = body,
                AutoCloseStream = false,
                ContentType = "application/octet-stream",
                IfNoneMatch = "*",
                ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
            };
            if (!string.IsNullOrWhiteSpace(kmsKeyId))
            {
                request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
                request.ServerSideEncryptionKeyManagementServiceKeyId = kmsKeyId;
            }
            try { await s3.PutObjectAsync(request, ct); }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                throw new IOException("Object already exists (objects are immutable).", ex);
            }
        }
        finally
        {
            if (spill is not null) await spill.DisposeAsync();
        }
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        try
        {
            var r = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = KeyFor(key) }, ct);
            return new OwnedResponseStream(r);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new FileNotFoundException("Blob not found.", ex);
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            await s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = KeyFor(key) }, ct);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct) =>
        s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = KeyFor(key) }, ct); // S3 delete is idempotent

    public async IAsyncEnumerable<string> ListKeysAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = KeyFor(prefix) };
        while (true)
        {
            var page = await s3.ListObjectsV2Async(request, ct);
            foreach (var o in page.S3Objects ?? []) yield return o.Key[_prefix.Length..];
            if (page.IsTruncated != true) yield break;
            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    /// <summary>Keeps the GetObject response alive for as long as its body is read.</summary>
    private sealed class OwnedResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) response.Dispose();
            base.Dispose(disposing);
        }
    }
}
