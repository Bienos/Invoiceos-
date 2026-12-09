using Dapper;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0025 (runbook OPS-5): outage declarations need two different operators before runtime roles can see them.
/// Dates are in 2020 so no declaration here can cover an invoice issued by another test.</summary>
public class OutageDeclarationTests(PostgresFixture db)
{
    private const string Official = "https://ksef.podatki.gov.pl/komunikaty/synthetic-test-announcement";
    private static readonly DateOnly Start = new(2020, 3, 2);

    private async Task<bool> AppSeesAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(db.AppConnectionString);
        return await c.ExecuteScalarAsync<long>("SELECT count(*) FROM app.outage_declarations WHERE id = @id", new { id }) == 1;
    }

    private static async Task<PostgresException> RefusedAsync(Func<Task> act) => await Assert.ThrowsAsync<PostgresException>(act);

    [Fact]
    public async Task Declaration_becomes_visible_only_after_a_second_operator_approves()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = db.OwnerConnectionString;
        var id = await OutageOperations.ProposeAsync(owner, "OfflineUnavailability", Start, null, false, Official, "TEST", "operator-anna", ct);
        Assert.False(await AppSeesAsync(id)); // PENDING is invisible to the runtime roles

        var self = await RefusedAsync(() => OutageOperations.DecideAsync(owner, id, "Operator-Anna", true, ct));
        Assert.Contains("OUTAGE_FOUR_EYES", self.MessageText);
        Assert.False(await AppSeesAsync(id));

        Assert.Equal("ACTIVE", await OutageOperations.DecideAsync(owner, id, "operator-bartek", true, ct));
        Assert.True(await AppSeesAsync(id));
        var again = await RefusedAsync(() => OutageOperations.DecideAsync(owner, id, "operator-celina", false, ct));
        Assert.Contains("OUTAGE_NOT_PENDING", again.MessageText);

        await OutageOperations.CloseAsync(owner, id, Start.AddDays(1), "operator-anna", ct);
        var row = (await OutageOperations.ListAsync(owner, ct)).Single(o => o.Id == id);
        Assert.Equal(("ACTIVE", "operator-anna", "operator-bartek", "operator-anna"), (row.Status, row.EnteredBy, row.ApprovedBy, row.ClosedBy));
        Assert.Equal(Start.AddDays(1), row.EndDate);
        Assert.Contains("OUTAGE_ALREADY_CLOSED", (await RefusedAsync(() => OutageOperations.CloseAsync(owner, id, Start.AddDays(2), "operator-anna", ct))).MessageText);
    }

    [Fact]
    public async Task Rejected_and_unofficial_declarations_never_take_effect()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = db.OwnerConnectionString;
        var id = await OutageOperations.ProposeAsync(owner, "Emergency", Start, Start.AddDays(3), false, Official, "TEST", "operator-anna", ct);
        Assert.Equal("REJECTED", await OutageOperations.DecideAsync(owner, id, "operator-bartek", false, ct));
        Assert.False(await AppSeesAsync(id));
        Assert.Contains("OUTAGE_NOT_ACTIVE", (await RefusedAsync(() => OutageOperations.CloseAsync(owner, id, Start.AddDays(4), "operator-anna", ct))).MessageText);

        foreach (var bad in new[] { "http://ksef.podatki.gov.pl/x", "https://gov.pl.example.com/x", "https://status.example.com/ksef", "our timeouts" })
            Assert.Contains("OUTAGE_REFERENCE_NOT_OFFICIAL",
                (await RefusedAsync(() => OutageOperations.ProposeAsync(owner, "Emergency", Start, null, false, bad, "TEST", "operator-anna", ct))).MessageText);
        Assert.Contains("OUTAGE_START_IN_FUTURE", (await RefusedAsync(() => OutageOperations.ProposeAsync(owner, "Emergency",
            DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30), null, false, Official, "TEST", "operator-anna", ct))).MessageText);
        await Assert.ThrowsAsync<InvalidOperationException>(() => OutageOperations.ProposeAsync(owner, "Emergency", Start, null, false, Official, "TEST", " x ", ct));
    }

    [Fact]
    public async Task Runtime_roles_cannot_declare_or_decide()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var cs in new[] { db.AppConnectionString, db.WorkerConnectionString })
        {
            var propose = await RefusedAsync(() => OutageOperations.ProposeAsync(cs, "Emergency", Start, null, false, Official, "TEST", "operator-anna", ct));
            Assert.Equal("42501", propose.SqlState);
            await using var c = new NpgsqlConnection(cs);
            var insert = await RefusedAsync(() => c.ExecuteAsync("""
                INSERT INTO app.outage_declarations (mode, start_date, official_reference, environment, entered_by, status)
                VALUES ('Emergency', DATE '2020-03-02', 'https://x.gov.pl/a', 'TEST', 'rogue', 'ACTIVE')
                """));
            Assert.Equal("42501", insert.SqlState);
        }
    }
}
