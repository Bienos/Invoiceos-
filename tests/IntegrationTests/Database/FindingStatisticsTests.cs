using Dapper;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>
/// Migration 0020: the worker refreshes app.findings statistics inside a large reconciliation merge so foreign-key checks use the
/// primary key (found by the 100k benchmark: without statistics the checks scanned all company findings and the merge became
/// quadratic). Only the worker gets MAINTAIN; the API role does not.
/// </summary>
public class FindingStatisticsTests(PostgresFixture db)
{
    [Fact]
    public async Task Worker_may_analyze_findings_inside_a_tenant_transaction_and_the_api_role_may_not()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);

        // Runs inside the worker's tenant transaction exactly like the reconciliation merge (ANALYZE is allowed in a transaction block).
        await db.Worker.RunAsync(ctx, s => s.ExecuteAsync("ANALYZE app.findings"), ct);

        var privileges = await db.Worker.RunSystemAsync((cn, tx) => cn.QuerySingleAsync<(bool Worker, bool App)>(new CommandDefinition(
            "SELECT has_table_privilege('invoiceos_worker', 'app.findings', 'MAINTAIN'), has_table_privilege('invoiceos_app', 'app.findings', 'MAINTAIN')",
            transaction: tx, cancellationToken: ct)), ct);
        Assert.Equal((true, false), privileges);
    }
}
