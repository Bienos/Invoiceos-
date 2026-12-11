using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0035: support requests are tenant-scoped, members see only their own (office-scope members see all of the office's),
/// inserts cannot pre-set answers, operator reads and answers go into the office's audit chain, and the runtime role cannot call the
/// operator functions.</summary>
public class SupportRequestTests(PostgresFixture db)
{
    private static readonly SupportService Svc = new();

    private static AccessContext Member(Guid tenant, Guid user, params Guid[] companies) =>
        PostgresFixture.OwnerContext(tenant, user, companies) with { Role = OfficeRole.Accountant, OfficePermissions = Permission.None };

    /// <summary>A new user who is an Accountant member of the office (the audit chain only accepts actors with a membership).</summary>
    private async Task<Guid> NewMemberAsync(Guid tenant, Guid owner)
    {
        var u = await db.NewUserAsync();
        await db.AdminExecAsync("INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (@tenant, @u, 'Accountant', @owner)", new { tenant, u, owner });
        return u;
    }

    private static SupportRequestCreate Req(string subject = "Synchronizacja nie startuje", Guid? company = null) =>
        new("KSEF", subject, "Syntetyczny opis problemu DEMO.", company);

    [Fact]
    public async Task Members_see_their_own_requests_office_scope_sees_all_and_other_offices_see_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var c = await db.NewCompanyAsync(t, owner);
        var m1 = await NewMemberAsync(t, owner);
        var m2 = await NewMemberAsync(t, owner);

        var r1 = await db.App.RunAsync(Member(t, m1, c), s => Svc.CreateAsync(s, Req("Prośba pierwsza", c)), ct);
        var r2 = await db.App.RunAsync(Member(t, m2), s => Svc.CreateAsync(s, Req("Prośba druga")), ct);

        var own1 = await db.App.RunAsync(Member(t, m1, c), Svc.ListAsync, ct);
        Assert.Equal([r1], own1.Select(x => x.Id));
        Assert.True(own1[0].Mine);
        Assert.Equal(c, own1[0].CompanyId);
        Assert.Equal([r2], (await db.App.RunAsync(Member(t, m2), Svc.ListAsync, ct)).Select(x => x.Id));

        var all = await db.App.RunAsync(PostgresFixture.OwnerContext(t, owner, c), Svc.ListAsync, ct);
        Assert.Equal(new HashSet<Guid> { r1, r2 }, all.Select(x => x.Id).ToHashSet());
        Assert.All(all, x => Assert.False(x.Mine));

        var ou = await db.NewUserAsync();
        var other = await db.NewOfficeAsync(ou);
        Assert.Empty(await db.App.RunAsync(PostgresFixture.OwnerContext(other, ou), Svc.ListAsync, ct));

        // The audit entry carries the category only, never the subject or message.
        var details = await db.AdminScalarAsync<string>("SELECT details::text FROM app.audit_log WHERE tenant_id = @t AND action = 'support.request_created' AND object_id = @id",
            new { t, id = r1.ToString() });
        Assert.Contains("KSEF", details);
        Assert.DoesNotContain("Prośba", details);
        Assert.DoesNotContain("Syntetyczny", details);
    }

    [Fact]
    public async Task Validation_rejects_bad_input_and_companies_the_member_cannot_access()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var c = await db.NewCompanyAsync(t, owner);
        var m = await NewMemberAsync(t, owner);

        async Task<string> Code(SupportRequestCreate r, AccessContext ctx) =>
            (await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(ctx, s => Svc.CreateAsync(s, r), ct))).Code;

        Assert.Equal("SUPPORT_CATEGORY_INVALID", await Code(Req() with { Category = "URGENT" }, Member(t, m)));
        Assert.Equal("SUPPORT_SUBJECT_INVALID", await Code(Req("  a "), Member(t, m)));
        Assert.Equal("SUPPORT_MESSAGE_INVALID", await Code(Req() with { Message = "   " }, Member(t, m)));
        Assert.Equal("SUPPORT_MESSAGE_INVALID", await Code(Req() with { Message = new string('x', 4001) }, Member(t, m)));
        // Member without a grant on the company: same answer as a company that does not exist.
        var notFound = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(Member(t, m), s => Svc.CreateAsync(s, Req(company: c)), ct));
        Assert.Equal(AppErrorKind.NotFoundOrForbidden, notFound.Kind);
    }

    [Fact]
    public async Task Open_requests_per_member_are_bounded()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var m = await NewMemberAsync(t, owner);
        for (var i = 0; i < SupportService.MaxOpenPerUser; i++)
            await db.App.RunAsync(Member(t, m), s => Svc.CreateAsync(s, Req($"Zgłoszenie {i}")), ct);
        var ex = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(Member(t, m), s => Svc.CreateAsync(s, Req("Jedno za dużo")), ct));
        Assert.Equal("SUPPORT_TOO_MANY_OPEN", ex.Code);
        // Another member of the same office is not affected.
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, owner), s => Svc.CreateAsync(s, Req("Od właściciela")), ct);
    }

    [Fact]
    public async Task Runtime_role_cannot_forge_answers_update_rows_or_call_operator_functions()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var m = await NewMemberAsync(t, owner);
        var id = await db.App.RunAsync(Member(t, m), s => Svc.CreateAsync(s, Req()), ct);

        async Task<string?> State(Func<InvoiceOS.Infrastructure.Database.DbSession, Task> f) =>
            (await Assert.ThrowsAnyAsync<PostgresException>(() => db.App.RunAsync(Member(t, m), f, ct))).SqlState;

        // Pre-answered insert, insert on behalf of someone else, update, and the operator functions.
        Assert.Equal("42501", await State(s => s.ExecuteAsync("""
            INSERT INTO app.support_requests (tenant_id, category, subject, message, created_by, status, answer, answered_by, answered_at)
            VALUES (app.tenant_id(), 'OTHER', 'Fałszywa', 'x', app.user_id(), 'ANSWERED', 'ok', 'operator', now())
            """)));
        Assert.Equal("42501", await State(s => s.ExecuteAsync(
            "INSERT INTO app.support_requests (tenant_id, category, subject, message, created_by) VALUES (app.tenant_id(), 'OTHER', 'Cudza', 'x', @o)", new { o = owner })));
        Assert.Equal("42501", await State(s => s.ExecuteAsync("UPDATE app.support_requests SET status = 'CLOSED' WHERE id = @id", new { id })));
        Assert.Equal("42501", await State(s => s.ExecuteAsync("SELECT * FROM app.support_list(NULL)")));
        Assert.Equal("42501", await State(s => s.ExecuteAsync("SELECT * FROM app.support_open(@id, 'Operator testowy')", new { id })));
        Assert.Equal("42501", await State(s => s.ExecuteAsync("SELECT app.support_answer(@id, 'Operator testowy', 'Odpowiedź', true)", new { id })));
        Assert.Equal("OPEN", await db.AdminScalarAsync<string>("SELECT status FROM app.support_requests WHERE id = @id", new { id }));
    }

    [Fact]
    public async Task Operator_reads_and_answers_are_audited_in_the_office_chain_and_a_closed_request_stays_closed()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var m = await NewMemberAsync(t, owner);
        var id = await db.App.RunAsync(Member(t, m), s => Svc.CreateAsync(s, Req()), ct);

        var listed = await SupportOperations.ListAsync(db.OwnerConnectionString, "OPEN", ct);
        var row = Assert.Single(listed, x => x.Id == id);
        Assert.False(row.ReadByOperator);

        await Assert.ThrowsAsync<PostgresException>(() => SupportOperations.OpenAsync(db.OwnerConnectionString, id, " x ", ct));
        var opened = await SupportOperations.OpenAsync(db.OwnerConnectionString, id, "Operator testowy", ct);
        Assert.Equal("Syntetyczny opis problemu DEMO.", opened.Message);
        Assert.Equal(t, opened.TenantId);

        var mine = Assert.Single(await db.App.RunAsync(Member(t, m), Svc.ListAsync, ct));
        Assert.True(mine.ReadByOperator);
        Assert.Null(mine.Answer);

        await SupportOperations.AnswerAsync(db.OwnerConnectionString, id, "Operator testowy", "Proszę ponowić synchronizację.", close: true, ct);
        mine = Assert.Single(await db.App.RunAsync(Member(t, m), Svc.ListAsync, ct));
        Assert.Equal("CLOSED", mine.Status);
        Assert.Equal("Proszę ponowić synchronizację.", mine.Answer);
        Assert.Equal("Operator testowy", mine.AnsweredBy);

        var again = await Assert.ThrowsAsync<PostgresException>(() =>
            SupportOperations.AnswerAsync(db.OwnerConnectionString, id, "Operator testowy", "Druga odpowiedź", close: false, ct));
        Assert.Contains("SUPPORT_REQUEST_CLOSED", again.MessageText);
        Assert.DoesNotContain(await SupportOperations.ListAsync(db.OwnerConnectionString, "OPEN", ct), x => x.Id == id);

        var audit = (await db.AdminQueryAsync<(string Action, string ActorKind, string Details)>("""
            SELECT action, actor_kind, details::text FROM app.audit_log WHERE tenant_id = @t AND object_type = 'support_request' ORDER BY seq
            """, new { t })).ToList();
        Assert.Equal(["support.request_created", "support.read_by_operator", "support.answered_and_closed"], audit.Select(a => a.Action));
        Assert.All(audit.Skip(1), a => { Assert.Equal("operator", a.ActorKind); Assert.Contains("Operator testowy", a.Details); });
        // The chain still verifies after the owner-written entries.
        Assert.Null(await db.App.RunAsync(PostgresFixture.OwnerContext(t, owner),
            s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));
    }

    [Fact]
    public async Task Each_new_request_increments_the_aggregate_support_counter()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        await using var c = new NpgsqlConnection(db.AdminDbConnectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync("INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, 'support_request', 0) ON CONFLICT (day, metric) DO UPDATE SET count = app.telemetry_daily.count",
            transaction: tx);
        var before = await c.ExecuteScalarAsync<long>("SELECT count FROM app.telemetry_daily WHERE day = current_date AND metric = 'support_request'", transaction: tx);
        await c.ExecuteAsync("""
            INSERT INTO app.support_requests (tenant_id, category, subject, message, created_by) VALUES (@t, 'OTHER', 'Pierwsze', 'x', @owner), (@t, 'OTHER', 'Drugie', 'y', @owner)
            """, new { t, owner }, tx);
        Assert.Equal(before + 2, await c.ExecuteScalarAsync<long>("SELECT count FROM app.telemetry_daily WHERE day = current_date AND metric = 'support_request'", transaction: tx));
        await tx.RollbackAsync(ct);
    }
}
