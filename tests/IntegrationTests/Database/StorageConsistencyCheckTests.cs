using Dapper;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0028 and the worker's --check-storage (runbook §3, gap OPS-1): after a restore, missing blobs and corrupted
/// objects fail the check, deliberately erased exports do not, and orphan blobs and leftover temporary uploads are reported.</summary>
public class StorageConsistencyCheckTests(PostgresFixture db)
{
    [Fact]
    public async Task Detects_missing_and_corrupted_blobs_and_reports_orphans_without_changing_anything()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var root = Path.Combine(db.BlobRoot, "chk-" + Guid.NewGuid().ToString("N")[..8]);
        var blobs = new FileSystemBlobStore(root);
        var storage = new ObjectStorage(blobs, db.Keys);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
            ids.Add((await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", System.Text.Encoding.UTF8.GetBytes($"<a>{i}</a>")), ct)).Id);
        var check = new StorageConsistencyCheck(db.Worker, blobs, db.Keys);

        var clean = await check.RunAsync(sample: 5, tenant: t, ct);
        Assert.True(clean.Ok);
        Assert.Equal((5L, 0L, 0L, 5, 0, 0L, 0L), (clean.Objects, clean.Erased, clean.Missing, clean.Sampled, clean.SampleFailures, clean.OrphanBlobs, clean.TempFiles));

        async Task<string> KeyAsync(Guid id) => await db.AdminScalarAsync<string>("SELECT storage_key FROM app.objects WHERE id = @id", new { id });
        // Lost blob, corrupted blob (one bit flipped), erased-by-retention blob, orphan file and leftover temporary upload.
        File.Delete(Path.Combine(root, await KeyAsync(ids[0])));
        var corrupt = Path.Combine(root, await KeyAsync(ids[1]));
        var bytes = await File.ReadAllBytesAsync(corrupt, ct);
        bytes[^5] ^= 0x01;
        await File.WriteAllBytesAsync(corrupt, bytes, ct);
        await db.AdminExecAsync("INSERT INTO app.object_erasures (tenant_id, company_id, object_id, reason) VALUES (@t, @c, @id, 'EXPORT_EXPIRED')", new { t, c, id = ids[2] });
        File.Delete(Path.Combine(root, await KeyAsync(ids[2])));
        var dir = Path.GetDirectoryName(Path.Combine(root, await KeyAsync(ids[3])))!;
        await File.WriteAllBytesAsync(Path.Combine(dir, Guid.NewGuid().ToString("N")), [1, 2, 3], ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp-" + Guid.NewGuid().ToString("N")), [1], ct);
        var filesBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;

        var r = await check.RunAsync(sample: 100, tenant: t, ct);
        Assert.False(r.Ok);
        Assert.Equal(5, r.Objects);
        Assert.Equal(1, r.Erased);                 // deliberate erasure is not a missing blob
        Assert.Equal(1, r.Missing);
        Assert.Equal(3, r.Sampled);                // sample is capped at the objects that still have a blob
        Assert.Equal(1, r.SampleFailures);
        Assert.Equal(1, r.OrphanBlobs);
        Assert.Equal(1, r.TempFiles);
        Assert.True(r.ListingSupported);
        Assert.Contains(r.Problems, p => p is { Kind: "MISSING_BLOB" } && p.ObjectId == ids[0]);
        Assert.Contains(r.Problems, p => p is { Kind: "INTEGRITY_FAILED" } && p.ObjectId == ids[1]);
        Assert.Equal(2, r.Problems.Count);
        Assert.Equal(filesBefore, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length); // read-only

        // Sample 0: existence only, no decryption.
        var quick = await check.RunAsync(sample: 0, tenant: t, ct);
        Assert.Equal((1L, 0, 0), (quick.Missing, quick.Sampled, quick.SampleFailures));
    }

    [Fact]
    public async Task Only_the_worker_role_can_list_object_metadata_for_the_check()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync(ct);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync("SELECT * FROM app.objects_for_check(NULL, NULL, NULL, NULL, 1)"));
        Assert.Equal("42501", ex.SqlState);
        await using var w = await db.Worker.DataSource.OpenConnectionAsync(ct);
        Assert.True(await w.ExecuteScalarAsync<long>("SELECT count(*) FROM app.objects_for_check(NULL, NULL, NULL, NULL, 5)") >= 0);
    }
}
