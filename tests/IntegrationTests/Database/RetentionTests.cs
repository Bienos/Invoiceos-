using Dapper;
using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0023 (privacy R-4, R-5; runbook OPS-6): finished jobs of re-runnable kinds are purged after the retention period,
/// financial-write jobs keep their idempotency rows, and blobs of expired exports are erased with a recorded tombstone.</summary>
public class RetentionTests(PostgresFixture db)
{
    private JobScheduler Scheduler(FileSystemBlobStore blobs) =>
        new(db.Worker, TimeProvider.System, blobs, new RetentionPolicy(30), NullLogger<JobScheduler>.Instance);

    private async Task<Guid> JobAsync(Guid t, string kind, string status, int finishedDaysAgo)
    {
        var id = Guid.NewGuid();
        await db.AdminExecAsync("""
            INSERT INTO app.jobs (id, tenant_id, kind, idempotency_key, status, finished_at)
            VALUES (@id, @t, @kind, @key, @status, CASE WHEN @status = 'QUEUED' THEN NULL ELSE now() - make_interval(days => @d) END)
            """, new { id, t, kind, key = "it:" + id.ToString("N"), status, d = finishedDaysAgo });
        return id;
    }

    [Fact]
    public async Task Old_finished_jobs_of_rerunnable_kinds_are_purged_and_financial_writes_are_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var oldSync = await JobAsync(t, "ksef.sync", "SUCCEEDED", 40);
        var oldImport = await JobAsync(t, "import.erp", "DEAD", 40);
        var recentSync = await JobAsync(t, "ksef.sync", "SUCCEEDED", 3);
        var queued = await JobAsync(t, "recon.run", "QUEUED", 0);
        var oldSubmit = await JobAsync(t, "ksef.submit", "SUCCEEDED", 400);
        var oldRecurring = await JobAsync(t, "billing.recurring", "SUCCEEDED", 400);
        var unknownKind = await JobAsync(t, "future.kind", "SUCCEEDED", 400);

        var (jobs, _) = await Scheduler(new FileSystemBlobStore(db.BlobRoot)).RunRetentionAsync(ct);
        Assert.True(jobs >= 2);

        var left = (await db.AdminScalarAsync<Guid[]>("SELECT coalesce(array_agg(id), '{}') FROM app.jobs WHERE tenant_id = @t", new { t })).ToHashSet();
        Assert.DoesNotContain(oldSync, left);
        Assert.DoesNotContain(oldImport, left);
        Assert.Contains(recentSync, left);
        Assert.Contains(queued, left);
        Assert.Contains(oldSubmit, left);      // duplicate-issue protection stays
        Assert.Contains(oldRecurring, left);
        Assert.Contains(unknownKind, left);    // allowlist: new kinds are kept until reviewed
    }

    [Fact]
    public async Task Purge_is_worker_only_and_refuses_a_short_retention()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var app = new NpgsqlConnection(db.AppConnectionString))
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteScalarAsync<int>("SELECT app.purge_finished_jobs(30, 10)"));
            Assert.Equal("42501", ex.SqlState);
        }
        await using var worker = new NpgsqlConnection(db.WorkerConnectionString);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => worker.ExecuteScalarAsync<int>("SELECT app.purge_finished_jobs(1, 10)"));
        Assert.Contains("below 7 days", refused.MessageText);
        _ = ct;
    }

    [Fact]
    public async Task Expired_export_blob_is_erased_once_and_held_or_ready_exports_are_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var blobs = new FileSystemBlobStore(Path.Combine(db.BlobRoot, "retention-" + Guid.NewGuid().ToString("N")[..8]));

        async Task<(Guid Obj, string Key)> ExportAsync(string status, bool hold)
        {
            var obj = Guid.NewGuid();
            var key = $"it/{t:N}/{obj:N}";
            await using (var ms = new MemoryStream([1, 2, 3])) await blobs.PutAsync(key, ms, ct);
            await db.AdminExecAsync("""
                INSERT INTO app.objects (tenant_id, company_id, id, kind, sha256, size_bytes, content_type, storage_key, key_id, legal_hold)
                SELECT @t, @c, @obj, 'EXPORT', sha256('x'::bytea), 3, 'text/csv', @key, key_id, @hold FROM app.tenant_keys WHERE tenant_id = @t LIMIT 1;
                INSERT INTO app.data_exports (tenant_id, company_id, kind, status, object_id, requested_by, expires_at)
                VALUES (@t, @c, 'DOCUMENTS_CSV', @status, @obj, @u, now() - interval '1 day');
                """, new { t, c, obj, key, hold, status, u });
            return (obj, key);
        }

        var expired = await ExportAsync("EXPIRED", hold: false);
        var held = await ExportAsync("EXPIRED", hold: true);
        var ready = await ExportAsync("READY", hold: false);

        var scheduler = Scheduler(blobs);
        var (_, erased) = await scheduler.RunRetentionAsync(ct);
        Assert.True(erased >= 1);
        Assert.False(await blobs.ExistsAsync(expired.Key, ct));
        Assert.True(await blobs.ExistsAsync(held.Key, ct));
        Assert.True(await blobs.ExistsAsync(ready.Key, ct));

        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.object_erasures WHERE tenant_id = @t AND object_id = @o AND reason = 'EXPORT_EXPIRED'", new { t, o = expired.Obj }));
        Assert.Equal(0, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.object_erasures WHERE tenant_id = @t AND object_id <> @o", new { t, o = expired.Obj }));
        // The object row (hash evidence) stays.
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.objects WHERE tenant_id = @t AND id = @o", new { t, o = expired.Obj }));

        // A second pass has nothing left for this tenant, and the worker cannot tombstone a non-expired export.
        await scheduler.RunRetentionAsync(ct);
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.object_erasures WHERE tenant_id = @t", new { t }));
        await using var worker = new NpgsqlConnection(db.WorkerConnectionString);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => worker.ExecuteScalarAsync<bool>("SELECT app.record_export_erasure(@t, @c, @o)", new { t, c, o = ready.Obj }));
        Assert.Equal("42501", ex.SqlState);
    }
}
