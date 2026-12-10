using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>
/// Migration 0022 (threat model G-4): runtime roles can no longer write audit entries attributed to someone other than the
/// transaction's verified context, nor claim an actor kind their role does not own, nor name a non-member of the tenant.
/// </summary>
public class AuditActorBindingTests(PostgresFixture db)
{
    private const string Insert = """
        INSERT INTO app.audit_log (tenant_id, actor_user_id, actor_kind, action, object_type, prev_hash, hash)
        VALUES (app.tenant_id(), @actor, @kind, 'test.forged', 'test', '\x'::bytea, '\x'::bytea)
        """;

    private static async Task<string> RefusedAsync(Func<Task> act)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(act);
        Assert.Equal("42501", ex.SqlState);
        return ex.MessageText;
    }

    [Fact]
    public async Task Api_role_cannot_attribute_an_entry_to_another_user_or_kind()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var victim = await db.NewUserAsync();
        await db.AdminExecAsync("INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (@t, @victim, 'ReadOnly', @owner)", new { t, victim, owner });
        var ctx = PostgresFixture.OwnerContext(t, owner);

        // The normal writer (actor taken from the context) works.
        await db.App.RunAsync(ctx, s => s.AuditAsync("test.ok", "test", null, null), ct);
        await db.App.RunAsync(ctx, s => s.ExecuteAsync(Insert, new { actor = owner, kind = "user" }), ct);

        Assert.Equal("AUDIT_ACTOR_MISMATCH", await RefusedAsync(() => db.App.RunAsync(ctx, s => s.ExecuteAsync(Insert, new { actor = victim, kind = "user" }), ct)));
        Assert.Equal("AUDIT_ACTOR_MISMATCH", await RefusedAsync(() => db.App.RunAsync(ctx, s => s.ExecuteAsync(Insert, new { actor = (Guid?)null, kind = "user" }), ct)));
        Assert.Equal("AUDIT_ACTOR_MISMATCH", await RefusedAsync(() => db.App.RunAsync(ctx, s => s.ExecuteAsync(Insert, new { actor = owner, kind = "system" }), ct)));

        // Even with a matching context the API role may not claim worker/system kinds.
        var asWorker = AccessContext.System(t, null, ActorKind.Worker) with { UserId = owner };
        Assert.Equal("AUDIT_ACTOR_KIND_NOT_ALLOWED", await RefusedAsync(() => db.App.RunAsync(asWorker, s => s.AuditAsync("test.forged", "test", null, null), ct)));
        var system = AccessContext.System(t, null);
        Assert.Equal("AUDIT_ACTOR_KIND_NOT_ALLOWED", await RefusedAsync(() => db.App.RunAsync(system, s => s.AuditAsync("test.forged", "test", null, null), ct)));

        // Webhook entries carry no user.
        await db.App.RunAsync(AccessContext.System(t, null, ActorKind.Webhook), s => s.AuditAsync("test.webhook", "test", null, null), ct);
        Assert.Equal("AUDIT_ACTOR_KIND_NOT_ALLOWED", await RefusedAsync(() =>
            db.App.RunAsync(AccessContext.System(t, null, ActorKind.Webhook) with { UserId = owner }, s => s.AuditAsync("test.forged", "test", null, null), ct)));

        // The chain stays intact after the refused attempts.
        Assert.Null(await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));
    }

    [Fact]
    public async Task Named_actor_must_belong_to_the_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var outsider = await db.NewUserAsync();
        var otherOffice = await db.NewOfficeAsync(outsider);
        Assert.NotEqual(t, otherOffice);

        var forged = PostgresFixture.OwnerContext(t, outsider);
        Assert.Equal("AUDIT_ACTOR_NOT_MEMBER", await RefusedAsync(() => db.App.RunAsync(forged, s => s.AuditAsync("test.forged", "test", null, null), ct)));
        var job = AccessContext.System(t, null, ActorKind.Worker) with { UserId = outsider };
        Assert.Equal("AUDIT_ACTOR_NOT_MEMBER", await RefusedAsync(() => db.Worker.RunAsync(job, s => s.AuditAsync("test.forged", "test", null, null), ct)));
    }

    [Fact]
    public async Task Worker_role_writes_only_worker_entries()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);

        // As the job runner does: worker kind, user = requester (or none).
        await db.Worker.RunAsync(AccessContext.System(t, null, ActorKind.Worker) with { UserId = owner }, s => s.AuditAsync("test.job", "test", null, null), ct);
        await db.Worker.RunAsync(AccessContext.System(t, null, ActorKind.Worker), s => s.AuditAsync("test.job", "test", null, null), ct);

        Assert.Equal("AUDIT_ACTOR_KIND_NOT_ALLOWED", await RefusedAsync(() =>
            db.Worker.RunAsync(PostgresFixture.OwnerContext(t, owner), s => s.AuditAsync("test.forged", "test", null, null), ct)));
        var kinds = await db.AdminScalarAsync<long>("SELECT count(*) FROM app.audit_log WHERE tenant_id = @t AND action = 'test.job' AND actor_kind = 'worker'", new { t });
        Assert.Equal(2, kinds);
    }
}
