using Dapper;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Runbook §2.1: backups must not need a superuser. The optional invoiceos_backup role (bootstrap-roles with a backup password)
/// reads every row of FORCE-RLS tables, can run pg_dump, and cannot write.</summary>
public class BackupRoleTests(PostgresFixture db)
{
    private const string BackupPassword = "synthetic-backup-test-only-01";

    [Fact]
    public async Task Backup_role_reads_all_rows_through_rls_dumps_and_cannot_write()
    {
        var ct = TestContext.Current.CancellationToken;
        await RoleBootstrapper.BootstrapAsync(db.AdminDbConnectionString, PostgresFixture.Passwords with { Backup = BackupPassword }, ct);
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        await db.NewCompanyAsync(t, u);

        var role = await db.AdminQueryAsync<(bool Super, bool Bypass)>("SELECT rolsuper, rolbypassrls FROM pg_roles WHERE rolname = 'invoiceos_backup'");
        Assert.Equal((false, true), Assert.Single(role));

        var cs = PostgresFixture.With(db.AdminConnectionString, db.DatabaseName, "invoiceos_backup", BackupPassword);
        await using (var c = new NpgsqlConnection(cs))
        {
            await c.OpenAsync(ct);
            // FORCE RLS tables return every row, without any tenant context.
            Assert.Equal(await db.AdminScalarAsync<long>("SELECT count(*) FROM app.companies"), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM app.companies"));
            Assert.Equal(await db.AdminScalarAsync<long>("SELECT count(*) FROM app.audit_log"), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM app.audit_log"));
            // Read-only: writes and DDL are refused.
            var write = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("UPDATE app.offices SET name = name WHERE id = @t", new { t }));
            Assert.Equal("25006", write.SqlState); // read_only_sql_transaction
            var ddl = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("CREATE TABLE app.x (id int)"));
            Assert.Contains(ddl.SqlState, new[] { "25006", "42501" });
        }

        // pg_dump of the same major version as the server, inside the database container.
        var dump = await db.ExecInDatabaseContainerAsync(
            ["env", $"PGPASSWORD={BackupPassword}", "pg_dump", "-h", "127.0.0.1", "-U", "invoiceos_backup", "-d", db.DatabaseName, "--data-only", "-t", "app.offices"], ct);
        Assert.NotNull(dump); // the suite runs its own container; an external server cannot exec pg_dump here
        Assert.True(dump.Value.ExitCode == 0, dump.Value.Stderr);
        Assert.Contains("COPY app.offices", dump.Value.Stdout);
        Assert.Contains(t.ToString(), dump.Value.Stdout);
    }
}
