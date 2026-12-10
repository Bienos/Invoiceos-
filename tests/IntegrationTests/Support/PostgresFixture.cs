using System.Security.Cryptography;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Storage;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(InvoiceOS.IntegrationTests.Support.PostgresFixture))]

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>
/// Real PostgreSQL 17 for integration tests: Testcontainers by default, or an existing server when INVOICEOS_TEST_PG_ADMIN is
/// set (admin connection string; a fresh database is created per run). Roles are bootstrapped and migrations applied exactly as
/// in deployment. Synthetic data only.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public static readonly RolePasswords Passwords = new(
        "owner-test-synthetic-0001", "app-test-synthetic-00001", "worker-test-synthetic-001", "gwread-test-synthetic-001",
        "gwwrite-test-synthetic-01", "sim-test-synthetic-000001");

    public string AdminConnectionString { get; private set; } = "";
    public string DatabaseName { get; } = "ios_it_" + Guid.NewGuid().ToString("N")[..12];
    public Db App { get; private set; } = null!;
    public Db Worker { get; private set; } = null!;
    public Db GatewayRead { get; private set; } = null!;
    public Db GatewayWrite { get; private set; } = null!;
    public string OwnerConnectionString { get; private set; } = "";
    public string AppConnectionString { get; private set; } = "";
    public string WorkerConnectionString { get; private set; } = "";
    public string AdminDbConnectionString { get; private set; } = "";
    /// <summary>Master key shared by every API/worker host over this database, as one deployment shares one KMS key.</summary>
    public string HostMasterKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public TenantKeyRing Keys { get; } = new(new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:test"), TimeProvider.System);
    public string BlobRoot { get; } = Path.Combine(Path.GetTempPath(), "ios-blobs-" + Guid.NewGuid().ToString("N"));
    public IReadOnlyList<AppliedMigration> Migrations { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("INVOICEOS_TEST_PG_ADMIN");
        if (string.IsNullOrWhiteSpace(external))
        {
            Environment.SetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED", "true");
            _container = new PostgreSqlBuilder("postgres:17-alpine").WithPassword("synthetic-test-only").Build();
            await _container.StartAsync();
            AdminConnectionString = _container.GetConnectionString();
        }
        else
        {
            AdminConnectionString = external;
        }

        await using (var c = new NpgsqlConnection(AdminConnectionString))
        {
            await c.OpenAsync();
            await c.ExecuteAsync($"CREATE DATABASE {DatabaseName}");
        }
        AdminDbConnectionString = With(AdminConnectionString, DatabaseName, null, null);
        await RoleBootstrapper.BootstrapAsync(AdminDbConnectionString, Passwords);
        OwnerConnectionString = With(AdminConnectionString, DatabaseName, "invoiceos_owner", Passwords.Owner);
        Migrations = await MigrationRunner.MigrateAsync(OwnerConnectionString);
        AppConnectionString = With(AdminConnectionString, DatabaseName, "invoiceos_app", Passwords.App);
        WorkerConnectionString = With(AdminConnectionString, DatabaseName, "invoiceos_worker", Passwords.Worker);
        App = new Db(AppConnectionString, DbRole.App);
        Worker = new Db(WorkerConnectionString, DbRole.Worker);
        GatewayRead = new Db(With(AdminConnectionString, DatabaseName, "invoiceos_gw_read", Passwords.GatewayRead), DbRole.GatewayRead);
        GatewayWrite = new Db(With(AdminConnectionString, DatabaseName, "invoiceos_gw_write", Passwords.GatewayWrite), DbRole.GatewayWrite);
    }

    public static string With(string cs, string db, string? user, string? password, int? maxPool = null)
    {
        var b = new NpgsqlConnectionStringBuilder(cs) { Database = db };
        if (user is not null) { b.Username = user; b.Password = password; }
        if (maxPool is not null) b.MaxPoolSize = maxPool.Value;
        return b.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        await Worker.DisposeAsync();
        await GatewayRead.DisposeAsync();
        await GatewayWrite.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        if (_container is not null) await _container.DisposeAsync();
        else
        {
            await using var c = new NpgsqlConnection(AdminConnectionString);
            await c.OpenAsync();
            await c.ExecuteAsync($"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE)");
        }
        if (Directory.Exists(BlobRoot)) Directory.Delete(BlobRoot, true);
    }

    // ---------- synthetic data helpers (all through the runtime role and SECURITY DEFINER entry points) ----------

    private static int _nipSeq = 1000;

    public async Task<Guid> NewUserAsync(string? name = null)
    {
        var sub = Guid.NewGuid().ToString("N");
        return await App.RunSystemAsync(async (c, tx) =>
            (await c.QuerySingleAsync<(Guid Id, bool Disabled)>("SELECT * FROM app.upsert_user('https://idp.test/realms/invoiceos', @sub, @email, @name)",
                new { sub, email = $"{sub[..8]}@example.test", name = name ?? "Użytkownik testowy" }, tx)).Id);
    }

    public async Task<Guid> NewOfficeAsync(Guid owner)
    {
        var office = Guid.CreateVersion7();
        var (wrapped, mref) = await Keys.NewWrappedKeyAsync(office, CancellationToken.None);
        return await App.RunSystemAsync(async (c, tx) =>
            await c.ExecuteScalarAsync<Guid>("SELECT app.create_office(@office, @owner, 'Biuro testowe DEMO', NULL, true, 'BIURO', 14, @wrapped, @mref)",
                new { office, owner, wrapped, mref }, tx));
    }

    public static AccessContext OwnerContext(Guid tenant, Guid user, params Guid[] companies) => new()
    {
        TenantId = tenant,
        UserId = user,
        Actor = ActorKind.User,
        Role = OfficeRole.Owner,
        OfficePermissions = RolePermissions.Office(OfficeRole.Owner),
        Companies = companies.ToDictionary(c => c, _ => RolePermissions.CompanyAll),
    };

    public async Task<Guid> NewCompanyAsync(Guid tenant, Guid owner, bool grantOwner = true)
    {
        var nip = Nip.Synthetic(Interlocked.Increment(ref _nipSeq));
        var id = Guid.CreateVersion7();
        var ctx = OwnerContext(tenant, owner, id);
        await App.RunAsync(ctx, async s =>
        {
            await s.ExecuteAsync("INSERT INTO app.companies (tenant_id, id, name, nip, is_demo, created_by) VALUES (app.tenant_id(), @id, 'Firma DEMO', @nip, true, @owner)", new { id, nip, owner });
            await s.ExecuteAsync("INSERT INTO app.company_settings (tenant_id, company_id) VALUES (app.tenant_id(), @id)", new { id });
            if (grantOwner)
                await s.ExecuteAsync("INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @id, @owner, @p, @owner)",
                    new { id, owner, p = (long)RolePermissions.CompanyAll });
        });
        return id;
    }

    public async Task<T> AdminScalarAsync<T>(string sql, object? param = null)
    {
        await using var c = new NpgsqlConnection(AdminDbConnectionString);
        await c.OpenAsync();
        return (await c.ExecuteScalarAsync<T>(sql, param))!;
    }

    public async Task<IReadOnlyList<T>> AdminQueryAsync<T>(string sql, object? param = null)
    {
        await using var c = new NpgsqlConnection(AdminDbConnectionString);
        await c.OpenAsync();
        return (await c.QueryAsync<T>(sql, param)).ToList();
    }

    /// <summary>Runs a command inside the database container (e.g. pg_dump of the same major version). Null with an external server unless
    /// INVOICEOS_TEST_PG_CONTAINER names its container.</summary>
    public async Task<(long ExitCode, string Stdout, string Stderr)?> ExecInDatabaseContainerAsync(IList<string> command, CancellationToken ct)
    {
        if (_container is not null)
        {
            var r = await _container.ExecAsync(command, ct);
            return (r.ExitCode ?? -1, r.Stdout, r.Stderr);
        }
        // External server (CI service container): docker exec into the container named by INVOICEOS_TEST_PG_CONTAINER.
        var id = Environment.GetEnvironmentVariable("INVOICEOS_TEST_PG_CONTAINER");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var psi = new System.Diagnostics.ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "exec", id }.Concat(command)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout, await stderr);
    }

    public async Task AdminExecAsync(string sql, object? param = null)
    {
        await using var c = new NpgsqlConnection(AdminDbConnectionString);
        await c.OpenAsync();
        await c.ExecuteAsync(sql, param);
    }
}
