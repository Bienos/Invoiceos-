using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Audit;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0029 (threat model G-4 residual, F-8): chain heads anchored outside the database; a history rewrite that
/// recomputes every hash is caught by comparing the chain with the anchors read back from the sink.</summary>
public class AuditAnchorTests(PostgresFixture db)
{
    private (AuditAnchorService Service, FileAnchorSink Sink, string Root) NewService()
    {
        var root = Path.Combine(Path.GetTempPath(), "ios-anchors-" + Guid.NewGuid().ToString("N"));
        var sink = new FileAnchorSink(root);
        return (new AuditAnchorService(db.Worker, sink, TimeProvider.System, NullLogger<AuditAnchorService>.Instance), sink, root);
    }

    private async Task<(Guid T, Guid U, Guid C, AccessContext Ctx)> TenantWithEntriesAsync(int n)
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        for (var i = 0; i < n; i++) await db.App.RunAsync(ctx, s => s.AuditAsync("test.event", "company", c.ToString(), c, new { n = i }), ct);
        return (t, u, c, ctx);
    }

    private Task<long> HeadAsync(Guid t) => db.AdminScalarAsync<long>("SELECT last_seq FROM app.audit_heads WHERE tenant_id = @t", new { t });
    private Task<long> AnchoredAsync(Guid t) => db.AdminScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM app.audit_anchors WHERE tenant_id = @t", new { t });

    [Fact]
    public async Task Heads_are_anchored_incrementally_and_verify_against_the_sink()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, _, root) = NewService();
        var (t, _, c, ctx) = await TenantWithEntriesAsync(4);
        await svc.RunAsync(1000, ct);
        Assert.Equal(await HeadAsync(t), await AnchoredAsync(t));
        var first = await AnchoredAsync(t);
        Assert.True(File.Exists(Path.Combine(root, "audit-anchors", t.ToString("D"), first.ToString("D19") + ".json")));

        // Nothing new: no second anchor. New entries: the next run anchors the new head only.
        await svc.RunAsync(1000, ct);
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.audit_anchors WHERE tenant_id = @t", new { t }));
        await db.App.RunAsync(ctx, s => s.AuditAsync("test.more", "company", c.ToString(), c), ct);
        await svc.RunAsync(1000, ct);
        Assert.Equal(first + 1, await AnchoredAsync(t));

        var report = await svc.VerifyAsync(t, ct);
        Assert.True(report.Ok, string.Join(", ", report.Problems));
        Assert.Equal(2, report.AnchorsChecked);
        Assert.Equal("FILE", report.Sink);
        Assert.False(report.SinkIsWorm);
    }

    [Fact]
    public async Task A_rewrite_that_recomputes_the_whole_chain_passes_the_database_check_but_not_the_anchor_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, _, _) = NewService();
        var (t, _, _, ctx) = await TenantWithEntriesAsync(5);
        await svc.RunAsync(1000, ct);

        // A superuser edits entry 2 and recomputes every later hash and the head: the chain is internally consistent again.
        await db.AdminExecAsync("""
            ALTER TABLE app.audit_log DISABLE TRIGGER audit_no_update;
            UPDATE app.audit_log SET details = '{"n":"rewritten"}' WHERE tenant_id = @t AND seq = 2;
            DO $$
            DECLARE r app.audit_log; prev bytea := '\x00'::bytea; tid uuid := current_setting('ios.t')::uuid;
            BEGIN
              FOR r IN SELECT * FROM app.audit_log WHERE tenant_id = tid ORDER BY seq LOOP
                UPDATE app.audit_log SET prev_hash = prev, hash = sha256(prev || app.audit_canonical(r)) WHERE tenant_id = tid AND seq = r.seq;
                prev := sha256(prev || app.audit_canonical(r));
              END LOOP;
              UPDATE app.audit_heads SET last_hash = prev WHERE tenant_id = tid;
            END $$;
            ALTER TABLE app.audit_log ENABLE TRIGGER audit_no_update;
            """.Replace("current_setting('ios.t')::uuid", $"'{t:D}'::uuid"), new { t });
        Assert.Null(await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));

        var report = await svc.VerifyAsync(t, ct);
        Assert.False(report.Ok);
        Assert.Contains(report.Problems, p => p.TenantId == t && p.Code == "HASH_MISMATCH");

        // Truncating the tail after an anchor is caught too.
        var anchored = await AnchoredAsync(t);
        await db.AdminExecAsync("""
            ALTER TABLE app.audit_log DISABLE TRIGGER audit_no_update;
            DELETE FROM app.audit_log WHERE tenant_id = @t AND seq = @anchored;
            ALTER TABLE app.audit_log ENABLE TRIGGER audit_no_update;
            """, new { t, anchored });
        Assert.Contains((await svc.VerifyAsync(t, ct)).Problems, p => p.TenantId == t && p.Seq == anchored && p.Code == "CHAIN_ENTRY_MISSING");
    }

    [Fact]
    public async Task A_chain_that_does_not_verify_is_not_anchored_and_a_lost_anchor_is_reported()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, _, root) = NewService();
        var (t, _, _, ctx) = await TenantWithEntriesAsync(3);
        await svc.RunAsync(1000, ct);
        var good = await AnchoredAsync(t);

        await db.App.RunAsync(ctx, s => s.AuditAsync("test.after", "office", null, null), ct);
        await db.AdminExecAsync("""
            ALTER TABLE app.audit_log DISABLE TRIGGER audit_no_update;
            UPDATE app.audit_log SET details = '{"x":1}' WHERE tenant_id = @t AND seq = @s;
            ALTER TABLE app.audit_log ENABLE TRIGGER audit_no_update;
            """, new { t, s = good + 1 });
        var run = await svc.RunAsync(1000, ct);
        Assert.True(run.Broken >= 1);
        Assert.Equal(good, await AnchoredAsync(t));
        Assert.Contains((await svc.VerifyAsync(t, ct)).Problems, p => p.TenantId == t && p.Code == "CHAIN_BROKEN" && p.Seq == good + 1);

        // An anchor recorded in the database but gone from the sink is reported.
        File.Delete(Path.Combine(root, "audit-anchors", t.ToString("D"), good.ToString("D19") + ".json"));
        Assert.Contains((await svc.VerifyAsync(t, ct)).Problems, p => p.TenantId == t && p.Seq == good && p.Code == "ANCHOR_MISSING_FROM_SINK");
    }

    [Fact]
    public async Task File_sink_refuses_a_different_anchor_for_the_same_point_and_accepts_a_repeat()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, sink, _) = NewService();
        var t = Guid.NewGuid();
        var a = new AuditAnchor(t, 7, new string('a', 64), DateTimeOffset.UtcNow);
        var reference = await sink.WriteAsync(a, ct);
        Assert.Equal(reference, await sink.WriteAsync(a with { AnchoredAt = a.AnchoredAt.AddMinutes(5) }, ct));
        await Assert.ThrowsAsync<AuditAnchorConflictException>(() => sink.WriteAsync(a with { Hash = new string('b', 64) }, ct));
        var listed = new List<AnchorRead>();
        await foreach (var r in sink.ListAsync(t, ct)) listed.Add(r);
        Assert.Equal(a.Hash, Assert.Single(listed).Anchor!.Hash);
    }

    [Fact]
    public async Task Verification_is_independent_of_company_scope_and_runtime_roles_cannot_touch_anchors()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c, owner) = await TenantWithEntriesAsync(2);
        var c2 = await db.NewCompanyAsync(t, u);
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c2), s => s.AuditAsync("test.other_company", "company", c2.ToString(), c2), ct);
        // F-8: a company-scoped principal sees only its company's rows, but the verification covers the whole tenant chain.
        var companyOnly = owner with { Role = OfficeRole.Accountant, OfficePermissions = Permission.None };
        var visible = await db.App.RunAsync(companyOnly, s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.audit_log"), ct);
        var (entries, head) = await db.App.RunAsync(companyOnly, s => s.QuerySingleAsync<(long, long)>("SELECT entries, head_seq FROM app.audit_verify_current()"), ct);
        Assert.Equal(await HeadAsync(t), head);
        Assert.Equal(head, entries);
        Assert.True(visible < entries);

        // No user context: refused. Runtime roles cannot read or write anchors directly or call the worker functions.
        var noUser = await Assert.ThrowsAsync<PostgresException>(() =>
            db.App.RunAsync(AccessContext.System(t, null), s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));
        Assert.Equal("42501", noUser.SqlState);
        foreach (var sql in new[]
                 {
                     "SELECT count(*) FROM app.audit_anchors",
                     "SELECT app.record_audit_anchor(app.tenant_id(), 1, '\\x00'::bytea, 'FILE', 'x')",
                     "SELECT app.audit_verify(app.tenant_id())",
                     "SELECT count(*) FROM app.audit_anchor_due(10)",
                 })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(owner, s => s.ExecuteScalarAsync<long?>(sql), ct));
            Assert.Equal("42501", ex.SqlState);
        }
        var workerInsert = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(AccessContext.System(t, null, ActorKind.Worker),
            s => s.ExecuteAsync("INSERT INTO app.audit_anchors (tenant_id, seq, hash, sink, sink_ref) VALUES (@t, 1, sha256('x'), 'FILE', 'x')", new { t }), ct));
        Assert.Equal("42501", workerInsert.SqlState);
        // The worker can record only an anchor that matches the chain.
        var mismatch = await Assert.ThrowsAsync<PostgresException>(() => db.Worker.RunAsync(AccessContext.System(t, null, ActorKind.Worker),
            s => s.ExecuteScalarAsync<bool>("SELECT app.record_audit_anchor(@t, 1, sha256('forged'), 'FILE', 'x')", new { t }), ct));
        Assert.Equal("23514", mismatch.SqlState);
    }
}
