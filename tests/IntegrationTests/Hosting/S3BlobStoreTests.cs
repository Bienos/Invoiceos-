using Amazon.S3.Model;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InvoiceOS.IntegrationTests.Hosting;

/// <summary>S3 blob store (gap G-2) against LocalStack: same contract as the filesystem store (write-once, missing = FileNotFound,
/// idempotent delete, prefix listing), and the encrypted object path, key retirement and storage check running on it.</summary>
public class S3BlobStoreTests(LocalStackFixture ls, PostgresFixture db) : IClassFixture<LocalStackFixture>
{
    private async Task<string> BucketAsync(CancellationToken ct)
    {
        var bucket = "blobs-" + Guid.NewGuid().ToString("N")[..12];
        await ls.S3.PutBucketAsync(new PutBucketRequest { BucketName = bucket, BucketRegionName = "eu-central-1" }, ct);
        return bucket;
    }

    [Fact]
    public async Task Blobs_are_write_once_missing_ones_are_not_found_and_listing_is_confined_to_the_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucket = await BucketAsync(ct);
        var store = new S3BlobStore(ls.S3, bucket, "env-a");
        var other = new S3BlobStore(ls.S3, bucket, "env-b");

        await store.PutAsync("t/1/c/2/a", new MemoryStream("pierwszy"u8.ToArray()), ct);
        var ex = await Assert.ThrowsAsync<IOException>(() => store.PutAsync("t/1/c/2/a", new MemoryStream("drugi"u8.ToArray()), ct));
        Assert.Contains("immutable", ex.Message);
        using (var r = new StreamReader(await store.OpenReadAsync("t/1/c/2/a", ct))) Assert.Equal("pierwszy", await r.ReadToEndAsync(ct));

        // Non-seekable input is buffered, not rejected.
        await store.PutAsync("t/1/c/2/b", new NonSeekable(new byte[200_000]), ct);
        await using (var s = await store.OpenReadAsync("t/1/c/2/b", ct))
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms, ct);
            Assert.Equal(200_000, ms.Length);
        }

        await other.PutAsync("t/1/c/2/x", new MemoryStream([1]), ct);
        var keys = new List<string>();
        await foreach (var k in store.ListKeysAsync("t/", ct)) keys.Add(k);
        Assert.Equal(["t/1/c/2/a", "t/1/c/2/b"], keys.Order().ToList());
        Assert.False(await store.ExistsAsync("t/1/c/2/x", ct));

        await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenReadAsync("t/1/c/2/missing", ct));
        await store.DeleteAsync("t/1/c/2/a", ct);
        await store.DeleteAsync("t/1/c/2/a", ct); // idempotent
        Assert.False(await store.ExistsAsync("t/1/c/2/a", ct));
        Assert.True(await other.ExistsAsync("t/1/c/2/x", ct));
        foreach (var bad in new[] { "../x", "/abs", "a\\b", "" })
            await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync(bad, new MemoryStream([1]), ct));
    }

    [Fact]
    public async Task Encrypted_objects_round_trip_through_s3_and_survive_key_retirement_and_the_storage_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucket = await BucketAsync(ct);
        var blobs = new S3BlobStore(ls.S3, bucket);
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var storage = new ObjectStorage(blobs, db.Keys);
        var payload = new byte[150_000];
        Random.Shared.NextBytes(payload);
        var o = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "ERP_FILE", "text/csv", payload), ct);
        Assert.Equal(payload, await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, o.Id), ct));

        // Ciphertext at rest: the plaintext does not appear in the stored object.
        var key = await db.AdminScalarAsync<string>("SELECT storage_key FROM app.objects WHERE id = @id", new { id = o.Id });
        using (var raw = await ls.S3.GetObjectAsync(bucket, key, ct))
        using (var ms = new MemoryStream())
        {
            await raw.ResponseStream.CopyToAsync(ms, ct);
            Assert.True(ms.ToArray().AsSpan().IndexOf(payload.AsSpan(0, 64)) < 0);
        }

        var offices = new OfficeService(db.App, db.Keys, TimeProvider.System, new SubscriptionService(TimeProvider.System));
        await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);
        var run = await new KeyRetirementService(db.Worker, blobs, db.Keys, new KeyRetirementPolicy(null, 100), NullLogger<KeyRetirementService>.Instance).RunAsync(t, ct);
        Assert.Equal(1, run.Reencrypted);
        Assert.False(await blobs.ExistsAsync(key, ct));
        Assert.Equal(payload, await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, o.Id), ct));

        var report = await new StorageConsistencyCheck(db.Worker, blobs, db.Keys).RunAsync(10, t, ct);
        Assert.True(report.Ok);
        Assert.True(report.ListingSupported);
        Assert.Equal(1, report.Objects);
        Assert.Equal(0, report.OrphanBlobs);
    }

    private sealed class NonSeekable(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
