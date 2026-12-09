extern alias workerhost;
using Dapper;
using InvoiceOS.KsefGateway;
using workerhost::InvoiceOS.Worker;
using Xunit;

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>Regressions found by running the real containers (docker compose), which in-process tests had not exercised.</summary>
public sealed class ProcessStartupTests
{
    // Found by the 100k reconciliation benchmark: a 5 000-row findings merge exceeded Npgsql's default 30 s client timeout
    // (the worker role's server statement_timeout is 300 s), failing the job as DB_UNAVAILABLE and retrying it.
    [Theory]
    [InlineData(InvoiceOS.Infrastructure.Database.DbRole.Worker, "", 330)]
    [InlineData(InvoiceOS.Infrastructure.Database.DbRole.Worker, ";Command Timeout=45", 45)]
    [InlineData(InvoiceOS.Infrastructure.Database.DbRole.App, "", 30)]
    public async Task Client_command_timeout_follows_the_role(InvoiceOS.Infrastructure.Database.DbRole role, string extra, int expected)
    {
        await using var db = new InvoiceOS.Infrastructure.Database.Db("Host=127.0.0.1;Username=x;Password=y" + extra, role);
        Assert.Equal(expected, new Npgsql.NpgsqlConnectionStringBuilder(db.DataSource.ConnectionString).CommandTimeout);
    }

    [Theory]
    [InlineData("a", 1)]                     // container: short host name and PID 1 (used to throw ArgumentOutOfRangeException)
    [InlineData("invoiceos-worker-7f9c", 1)]
    [InlineData("host", 2147483647)]
    public void Worker_id_is_bounded_and_keeps_the_unique_suffix(string machine, int pid)
    {
        var g = Guid.NewGuid();
        var id = WorkerLoop.CreateWorkerId(machine, pid, g);
        Assert.Equal($"{machine}:{pid}:{g:N}", id);
        Assert.True(id.Length <= 100);
    }

    [Fact]
    public void Worker_id_truncates_only_the_host_part_of_very_long_names()
    {
        var g = Guid.NewGuid();
        var id = WorkerLoop.CreateWorkerId(new string('h', 300), 42, g);
        Assert.Equal(100, id.Length);
        Assert.EndsWith($":42:{g:N}", id, StringComparison.Ordinal);
    }

    [Fact]
    public void Gateway_configures_its_own_dapper_column_mapping()
    {
        // A standalone gateway process (no API/Worker infrastructure loaded) must still map snake_case columns onto records.
        GatewayDapper.Ensure();
        Assert.True(DefaultTypeMap.MatchNamesWithUnderscores);
    }
}
