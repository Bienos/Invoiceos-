using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Jobs run in their own claim namespace per test (unique kind names) so tests do not steal each other's jobs.</summary>
public class JobsTests(PostgresFixture db)
{
    private static string Kind(string name) => $"test.{name}.{Guid.NewGuid():N}"[..40].TrimEnd('.');

    private async Task<(Guid Tenant, Guid User, Guid Company)> SetupAsync()
    {
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        return (t, u, c);
    }

    [Fact]
    public async Task Enqueue_is_idempotent_and_runs_in_the_business_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c) = await SetupAsync();
        var kind = Kind("idem");
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var a = await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind, "k1", c)), ct);
        var b = await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind, "k1", c)), ct);
        Assert.True(a.Created);
        Assert.False(b.Created);
        Assert.Equal(a.JobId, b.JobId);

        // Rolled-back business transaction leaves no job behind (outbox atomicity).
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.App.RunAsync<bool>(ctx, async s =>
        {
            await s.EnqueueAsync(new JobRequest(kind, "k2", c));
            throw new InvalidOperationException("business failure");
        }, ct));
        var count = await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.jobs WHERE kind = @kind", new { kind }), ct);
        Assert.Equal(1, count);

        // Runtime roles cannot mutate job state directly.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.jobs SET status = 'SUCCEEDED' WHERE kind = @kind", new { kind }), ct));
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task Fencing_token_rejects_stale_worker_after_lease_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c) = await SetupAsync();
        var kind = Kind("fence");
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind, "f1", c)), ct);
        var jobs = new JobClient(db.Worker);
        var first = Assert.Single(await jobs.ClaimAsync("w1", [kind], 5, ct));
        Assert.Empty(await jobs.ClaimAsync("w2", [kind], 5, ct)); // leased

        // Simulate a stalled worker: lease expires.
        await db.AdminExecAsync("UPDATE app.jobs SET lease_expires_at = now() - interval '1 second' WHERE id = @Id", new { first.Id });
        var second = Assert.Single(await jobs.ClaimAsync("w2", [kind], 5, ct));
        Assert.Equal(first.Id, second.Id);
        Assert.True(second.FencingToken > first.FencingToken);

        var worker = AccessContext.System(t, c, ActorKind.Worker);
        // Stale worker cannot persist results nor complete.
        var stale = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(worker, s => s.AssertFenceAsync(first), ct));
        Assert.Contains("JOB_FENCE_LOST", stale.MessageText, StringComparison.Ordinal);
        Assert.False(await jobs.CompleteAsync(first, null, ct));
        Assert.Equal("STALE", await jobs.FailAsync(first, "X", TimeSpan.Zero, false, ct));

        // Current holder can heartbeat, persist and complete.
        Assert.True(await jobs.HeartbeatAsync(second, TimeSpan.FromMinutes(2), ct));
        await db.Worker.RunAsync(worker, s => s.AssertFenceAsync(second), ct);
        Assert.True(await jobs.CompleteAsync(second, new { ok = true }, ct));
        Assert.False(await jobs.CompleteAsync(second, null, ct)); // no double completion
    }

    [Fact]
    public async Task Failure_retries_with_backoff_then_dead_letters()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c) = await SetupAsync();
        var kind = Kind("retry");
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.EnqueueAsync(new JobRequest(kind, "r1", c, MaxAttempts: 2)), ct);
        var jobs = new JobClient(db.Worker);
        var j1 = Assert.Single(await jobs.ClaimAsync("w", [kind], 1, ct));
        Assert.Equal("QUEUED", await jobs.FailAsync(j1, "HTTP_503", TimeSpan.FromHours(1), false, ct));
        Assert.Empty(await jobs.ClaimAsync("w", [kind], 1, ct)); // backoff respected
        await db.AdminExecAsync("UPDATE app.jobs SET run_after = now() WHERE id = @Id", new { j1.Id });
        var j2 = Assert.Single(await jobs.ClaimAsync("w", [kind], 1, ct));
        Assert.Equal("DEAD", await jobs.FailAsync(j2, "HTTP_503", TimeSpan.Zero, false, ct));
        var j3 = await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.QuerySingleAsync<(string Status, string Err)>("SELECT status, last_error_code FROM app.jobs WHERE id = @Id", new { j1.Id }), ct);
        Assert.Equal(("DEAD", "HTTP_503"), j3);
    }

    [Fact]
    public async Task Claim_is_fair_across_companies_and_honours_per_company_kind_limits()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, busy) = await SetupAsync();
        var quiet = await db.NewCompanyAsync(t, u);
        var kind = Kind("fair");
        var ctx = PostgresFixture.OwnerContext(t, u, busy, quiet);
        await db.App.RunAsync(ctx, async s =>
        {
            for (var i = 0; i < 20; i++) await s.EnqueueAsync(new JobRequest(kind, $"busy-{i}", busy));
            await s.EnqueueAsync(new JobRequest(kind, "quiet-0", quiet));
        }, ct);
        var jobs = new JobClient(db.Worker);
        var batch = await jobs.ClaimAsync("w", [kind], 2, ct);
        Assert.Equal(2, batch.Count);
        Assert.Contains(batch, j => j.CompanyId == quiet);
        Assert.Contains(batch, j => j.CompanyId == busy);

        // Kind limited to one running job per company (as ksef.sync is).
        await db.AdminExecAsync("INSERT INTO app.job_kind_limits (kind, max_per_company, lease_seconds) VALUES (@kind, 1, 60)", new { kind });
        Assert.Empty(await jobs.ClaimAsync("w", [kind], 10, ct)); // busy already has one running, quiet has none left
        foreach (var j in batch) await jobs.CompleteAsync(j, null, ct);
        var next = await jobs.ClaimAsync("w", [kind], 10, ct);
        Assert.Single(next);
    }

    [Fact]
    public async Task Kill_switch_requester_revocation_and_connection_epoch_stop_jobs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, owner, c) = await SetupAsync();
        var ctx = PostgresFixture.OwnerContext(t, owner, c);
        var jobs = new JobClient(db.Worker);
        var worker = AccessContext.System(t, c, ActorKind.Worker);

        // Kill switch: queued jobs are not claimed; running job cannot persist.
        var kind = Kind("kill");
        await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind, "k1", c)), ct);
        await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind, "k2", c)), ct);
        var running = Assert.Single(await jobs.ClaimAsync("w", [kind], 1, ct));
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.companies SET kill_switch = true, kill_switch_at = now() WHERE id = @c", new { c }), ct);
        Assert.Empty(await jobs.ClaimAsync("w", [kind], 5, ct));
        var killed = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(worker, s => s.AssertFenceAsync(running), ct));
        Assert.Contains("KILL_SWITCH_ACTIVE", killed.MessageText, StringComparison.Ordinal);
        var cancelled = await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<int>("SELECT app.cancel_company_jobs(@c, 'KILL_SWITCH')", new { c }), ct);
        Assert.Equal(1, cancelled);
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.companies SET kill_switch = false WHERE id = @c", new { c }), ct);

        // Requester revoked between enqueue and execution (async revocation).
        var member = await db.NewUserAsync();
        await db.App.RunAsync(ctx, async s =>
        {
            await s.ExecuteAsync("INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (app.tenant_id(), @member, 'Accountant', @owner)", new { member, owner });
            await s.ExecuteAsync("INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @c, @member, 1, @owner)", new { c, member, owner });
        }, ct);
        var kind2 = Kind("revoke");
        await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind2, "e1", c, RequestedBy: member)), ct);
        var exportJob = Assert.Single(await jobs.ClaimAsync("w", [kind2], 1, ct));
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.memberships SET status = 'REVOKED', revoked_at = now(), revoked_by = @owner WHERE user_id = @member", new { owner, member }), ct);
        var revoked = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(worker, s => s.AssertFenceAsync(exportJob), ct));
        Assert.Contains("REQUESTER_REVOKED", revoked.MessageText, StringComparison.Ordinal);

        // Connection epoch changed after enqueue.
        var conn = Guid.CreateVersion7();
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("""
            INSERT INTO app.connections (tenant_id, company_id, id, kind, environment, status, display_name, auth_method, created_by)
            VALUES (app.tenant_id(), @c, @conn, 'KSEF_READ', 'DEMO', 'ACTIVE', 'DEMO', 'DEMO', @owner)
            """, new { c, conn, owner }), ct);
        var kind3 = Kind("epoch");
        await db.App.RunAsync(ctx, s => s.EnqueueAsync(new JobRequest(kind3, "s1", c, ConnectionId: conn, ConnectionEpoch: 1)), ct);
        var sync = Assert.Single(await jobs.ClaimAsync("w", [kind3], 1, ct));
        await db.Worker.RunAsync(worker, s => s.AssertFenceAsync(sync), ct);
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.connections SET revocation_epoch = revocation_epoch + 1 WHERE id = @conn", new { conn }), ct);
        var epoch = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(worker, s => s.AssertFenceAsync(sync), ct));
        Assert.Contains("CONNECTION_REVOKED", epoch.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_context_for_one_tenant_cannot_assert_another_tenants_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t1, u1, c1) = await SetupAsync();
        var (t2, _, c2) = await SetupAsync();
        var kind = Kind("xt");
        await db.App.RunAsync(PostgresFixture.OwnerContext(t1, u1, c1), s => s.EnqueueAsync(new JobRequest(kind, "x", c1)), ct);
        var job = Assert.Single(await new JobClient(db.Worker).ClaimAsync("w", [kind], 1, ct));
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(AccessContext.System(t2, c2, ActorKind.Worker), s => s.AssertFenceAsync(job), ct));
        Assert.Contains("JOB_FENCE_MISMATCH", ex.MessageText, StringComparison.Ordinal);
        var visible = await db.Worker.RunAsync(AccessContext.System(t2, c2, ActorKind.Worker), s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.jobs WHERE id = @Id", new { job.Id }), ct);
        Assert.Equal(0, visible);
    }
}
