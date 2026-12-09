extern alias workerhost;
using Dapper;
using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using workerhost::InvoiceOS.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Worker liveness (heartbeat file + --healthcheck) and the job-backlog metric (migration 0024).</summary>
public class WorkerHealthTests(PostgresFixture db)
{
    [Fact]
    public void Heartbeat_is_healthy_only_while_fresh()
    {
        var dir = Directory.CreateTempSubdirectory("ios-hb-").FullName;
        try
        {
            var file = Path.Combine(dir, "hb");
            var now = DateTimeOffset.UtcNow;
            Assert.False(WorkerHealth.IsHealthy(file, TimeSpan.FromSeconds(900), now)); // never written
            WorkerHealth.Beat(file, now);
            Assert.True(WorkerHealth.IsHealthy(file, TimeSpan.FromSeconds(900), now.AddSeconds(899)));
            Assert.False(WorkerHealth.IsHealthy(file, TimeSpan.FromSeconds(900), now.AddSeconds(901))); // stuck loop
            Assert.False(WorkerHealth.IsHealthy(file, TimeSpan.FromSeconds(900), now.AddSeconds(-120))); // clock nonsense
            File.WriteAllText(file, "garbage");
            Assert.False(WorkerHealth.IsHealthy(file, TimeSpan.FromSeconds(900), now));

            WorkerHealth.Beat(file, now);
            var env = new Dictionary<string, string?> { ["Worker__HeartbeatFile"] = file, ["Worker__HeartbeatMaxAgeSeconds"] = "60" };
            Assert.Equal(0, WorkerHealth.Check(k => env.GetValueOrDefault(k), now.AddSeconds(30)));
            Assert.Equal(1, WorkerHealth.Check(k => env.GetValueOrDefault(k), now.AddSeconds(61)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Backlog_counts_ready_jobs_and_their_age_but_not_deferred_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = new JobScheduler(db.Worker, TimeProvider.System, new FileSystemBlobStore(db.BlobRoot), new RetentionPolicy(30), NullLogger<JobScheduler>.Instance);
        var before = await scheduler.BacklogAsync(ct);

        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        // A kind no worker in this suite claims, so concurrent tests cannot run these jobs.
        await db.AdminExecAsync("""
            INSERT INTO app.jobs (tenant_id, kind, idempotency_key, run_after) VALUES
              (@t, 'it.backlog_probe', 'ready-old', now() - interval '10 minutes'),
              (@t, 'it.backlog_probe', 'ready-new', now()),
              (@t, 'it.backlog_probe', 'deferred', now() + interval '1 hour');
            INSERT INTO app.jobs (tenant_id, kind, idempotency_key, status, finished_at) VALUES (@t, 'it.backlog_probe', 'dead', 'DEAD', now());
            """, new { t });

        var after = await scheduler.BacklogAsync(ct);
        Assert.True(after.Ready - before.Ready >= 2, $"{before} -> {after}");
        Assert.True(after.Deferred - before.Deferred >= 1);
        Assert.True(after.Dead24h - before.Dead24h >= 1);
        Assert.True(after.OldestReadySeconds >= 590, $"oldest {after.OldestReadySeconds}");

        await db.AdminExecAsync("UPDATE app.jobs SET status = 'CANCELLED', finished_at = now() WHERE tenant_id = @t AND status = 'QUEUED'", new { t });
    }
}
