using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace InvoiceOS.Infrastructure.Database;

public sealed record AppliedMigration(string Version, string Name, string Sha256, bool AppliedNow);

/// <summary>
/// Forward-only SQL migrations embedded in the assembly, applied as invoiceos_owner, each in its own transaction, under a
/// session advisory lock. Applied migrations are checksummed; a changed file fails the run (never silently re-applied).
/// Rollback policy: write a new forward migration (see docs/operations/runbooks.md).
/// </summary>
public static class MigrationRunner
{
    private const long AdvisoryLockKey = 0x1A01CE05L;

    public static IReadOnlyList<(string Version, string Name, string Sql)> Embedded()
    {
        var asm = typeof(MigrationRunner).Assembly;
        const string prefix = "InvoiceOS.Migrations.";
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(n =>
            {
                var file = n[prefix.Length..];
                using var s = asm.GetManifestResourceStream(n)!;
                using var r = new StreamReader(s, Encoding.UTF8);
                var version = file.Split('_')[0];
                return (version, file, r.ReadToEnd());
            })
            .OrderBy(m => m.version, StringComparer.Ordinal)
            .ToList();
    }

    public static async Task<IReadOnlyList<AppliedMigration>> MigrateAsync(string ownerConnectionString, CancellationToken ct = default)
    {
        var result = new List<AppliedMigration>();
        await using var conn = new NpgsqlConnection(ownerConnectionString);
        await conn.OpenAsync(ct);
        await Exec(conn, null, $"SELECT pg_advisory_lock({AdvisoryLockKey})", ct);
        try
        {
            await Exec(conn, null, """
                CREATE SCHEMA IF NOT EXISTS invoiceos_meta;
                CREATE TABLE IF NOT EXISTS invoiceos_meta.schema_migrations (
                  version text PRIMARY KEY, name text NOT NULL, sha256 text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now());
                REVOKE ALL ON SCHEMA invoiceos_meta FROM PUBLIC;
                """, ct);
            var applied = new Dictionary<string, (string Name, string Sha)>(StringComparer.Ordinal);
            await using (var cmd = new NpgsqlCommand("SELECT version, name, sha256 FROM invoiceos_meta.schema_migrations", conn))
            await using (var rd = await cmd.ExecuteReaderAsync(ct))
            {
                while (await rd.ReadAsync(ct)) applied[rd.GetString(0)] = (rd.GetString(1), rd.GetString(2));
            }

            foreach (var (version, name, sql) in Embedded())
            {
                var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
                if (applied.TryGetValue(version, out var existing))
                {
                    if (!string.Equals(existing.Sha, sha, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Migration {name} was modified after being applied (checksum mismatch). Write a new migration instead.");
                    result.Add(new AppliedMigration(version, name, sha, false));
                    continue;
                }
                await using var tx = await conn.BeginTransactionAsync(ct);
                await Exec(conn, tx, sql, ct);
                await using (var ins = new NpgsqlCommand("INSERT INTO invoiceos_meta.schema_migrations (version, name, sha256) VALUES ($1, $2, $3)", conn, tx))
                {
                    ins.Parameters.Add(new NpgsqlParameter { Value = version });
                    ins.Parameters.Add(new NpgsqlParameter { Value = name });
                    ins.Parameters.Add(new NpgsqlParameter { Value = sha });
                    await ins.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                result.Add(new AppliedMigration(version, name, sha, true));
            }
        }
        finally
        {
            await Exec(conn, null, $"SELECT pg_advisory_unlock({AdvisoryLockKey})", CancellationToken.None);
        }
        return result;
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>Role passwords for bootstrap. <paramref name="Backup"/> is optional: when given, the read-only BYPASSRLS backup role is created.</summary>
public sealed record RolePasswords(string Owner, string App, string Worker, string GatewayRead, string GatewayWrite, string Simulator, string? Backup = null);

/// <summary>Creates/updates the database roles. Run with an administrative identity, once per environment.</summary>
public static class RoleBootstrapper
{
    public static async Task BootstrapAsync(string adminConnectionString, RolePasswords pw, CancellationToken ct = default)
    {
        string sql;
        using (var s = typeof(RoleBootstrapper).Assembly.GetManifestResourceStream("InvoiceOS.Bootstrap.bootstrap_roles.sql")!)
        using (var r = new StreamReader(s, Encoding.UTF8)) sql = await r.ReadToEndAsync(ct);
        await using var conn = new NpgsqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "SELECT set_config('bootstrap.owner_password', $1, true), set_config('bootstrap.app_password', $2, true), " +
            "set_config('bootstrap.worker_password', $3, true), set_config('bootstrap.gw_read_password', $4, true), " +
            "set_config('bootstrap.gw_write_password', $5, true), set_config('bootstrap.sim_password', $6, true), " +
            "set_config('bootstrap.backup_password', $7, true)", conn, tx))
        {
            foreach (var p in new[] { pw.Owner, pw.App, pw.Worker, pw.GatewayRead, pw.GatewayWrite, pw.Simulator, pw.Backup ?? "" })
                cmd.Parameters.Add(new NpgsqlParameter { Value = p });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand(sql, conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
