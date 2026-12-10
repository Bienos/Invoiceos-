using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

public class TenantIsolationTests(PostgresFixture db)
{
    internal static async Task<Guid> InsertDocumentAsync(DbSession s, Guid company, string ksefNumber)
    {
        var snap = Guid.CreateVersion7();
        var doc = Guid.CreateVersion7();
        await s.ExecuteAsync("INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status) VALUES (app.tenant_id(), @company, @snap, 'KSEF', 'COMPLETE')", new { company, snap });
        await s.ExecuteAsync("""
            INSERT INTO app.documents (tenant_id, company_id, id, source, snapshot_id, original_sha256, ksef_number, direction, gross_total, gross_status, schema_version, parser_version, normalized, currency)
            VALUES (app.tenant_id(), @company, @doc, 'KSEF', @snap, sha256(convert_to(@ksefNumber, 'UTF8')), @ksefNumber, 'INCOMING', 123.45, 'PRESENT', 'FA(3)', 'test', '{}'::jsonb, 'PLN')
            """, new { company, doc, snap, ksefNumber });
        return doc;
    }

    [Fact]
    public async Task Migrations_are_recorded_and_rerun_is_a_noop_with_checksums()
    {
        Assert.Contains(db.Migrations, m => m.Version == "0001");
        var again = await MigrationRunner.MigrateAsync(db.OwnerConnectionString, TestContext.Current.CancellationToken);
        Assert.All(again, m => Assert.False(m.AppliedNow));
        Assert.Equal(db.Migrations.Select(m => m.Sha256), again.Select(m => m.Sha256));
    }

    [Fact]
    public async Task Runtime_roles_are_not_superuser_and_cannot_bypass_rls_and_all_tenant_tables_are_forced()
    {
        // No invoiceos role is superuser or can create roles; only the optional read-only backup role (pg_dump) bypasses RLS.
        var bypass = await db.AdminScalarAsync<string>("""
            SELECT coalesce(string_agg(rolname, ','), '') FROM pg_roles WHERE rolname LIKE 'invoiceos_%'
              AND (rolsuper OR rolcreaterole OR (rolbypassrls AND rolname <> 'invoiceos_backup'))
            """);
        Assert.Equal("", bypass);
        // No runtime role can reach the backup role's rights through membership.
        var inherited = await db.AdminScalarAsync<long>("""
            SELECT count(*) FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.roleid JOIN pg_roles g ON g.oid = m.member
            WHERE r.rolname IN ('invoiceos_backup', 'pg_read_all_data', 'pg_write_all_data') AND g.rolname LIKE 'invoiceos_%' AND g.rolname <> 'invoiceos_backup'
            """);
        Assert.Equal(0, inherited);
        // If the backup role exists, its sessions are read-only by default.
        var backupConfig = await db.AdminScalarAsync<string?>("SELECT array_to_string(rolconfig, ',') FROM pg_roles WHERE rolname = 'invoiceos_backup'");
        if (backupConfig is not null) Assert.Contains("default_transaction_read_only=on", backupConfig);
        var notForced = await db.AdminScalarAsync<string>("""
            SELECT coalesce(string_agg(c.relname, ','), '') FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'app' AND c.relkind = 'r' AND NOT c.relforcerowsecurity
              AND c.relname NOT IN ('jobs','job_fairness','job_kind_limits','outage_declarations','payment_webhook_events','telemetry_daily','dataprotection_keys')
            """);
        Assert.Equal("", notForced);
        var noRls = await db.AdminScalarAsync<long>("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'app' AND c.relkind = 'r' AND NOT c.relrowsecurity");
        Assert.Equal(0, noRls);
        var ownerOwnsAll = await db.AdminScalarAsync<long>("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'app' AND c.relkind = 'r' AND pg_get_userbyid(c.relowner) <> 'invoiceos_owner'");
        Assert.Equal(0, ownerOwnsAll);
    }

    [Fact]
    public async Task Tenant_a_cannot_read_or_write_tenant_b_data()
    {
        var ct = TestContext.Current.CancellationToken;
        var ua = await db.NewUserAsync();
        var ub = await db.NewUserAsync();
        var ta = await db.NewOfficeAsync(ua);
        var tb = await db.NewOfficeAsync(ub);
        var ca = await db.NewCompanyAsync(ta, ua);
        var cb = await db.NewCompanyAsync(tb, ub);
        await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => InsertDocumentAsync(s, ca, "KSEF-A-1"), ct);
        await db.App.RunAsync(PostgresFixture.OwnerContext(tb, ub, cb), s => InsertDocumentAsync(s, cb, "KSEF-B-1"), ct);

        // Tenant A sees only its own document even when asking for B's company explicitly.
        var visible = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => s.QueryAsync<string>("SELECT ksef_number FROM app.documents"), ct);
        Assert.Equal(["KSEF-A-1"], visible);
        var cross = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @cb", new { cb }), ct);
        Assert.Equal(0, cross);

        // Claiming B's company id in A's context does not help: tenant predicate still applies.
        var spoof = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca, cb), s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @cb", new { cb }), ct);
        Assert.Equal(0, spoof);

        // Writing into B's company from A's context is rejected by WITH CHECK.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca),
            s => s.ExecuteAsync("INSERT INTO app.source_snapshots (tenant_id, company_id, source) VALUES (@tb, @cb, 'KSEF')", new { tb, cb }), ct));
        Assert.Equal("42501", ex.SqlState);

        // Other tenant's office and users are invisible.
        var offices = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => s.QueryAsync<Guid>("SELECT id FROM app.offices"), ct);
        Assert.Equal([ta], offices);
        var users = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => s.QueryAsync<Guid>("SELECT id FROM app.users"), ct);
        Assert.DoesNotContain(ub, users);
    }

    [Fact]
    public async Task Company_without_grant_is_invisible_within_the_same_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var c1 = await db.NewCompanyAsync(t, owner);
        var c2 = await db.NewCompanyAsync(t, owner);
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, owner, c1, c2), async s =>
        {
            await InsertDocumentAsync(s, c1, "K-1");
            await InsertDocumentAsync(s, c2, "K-2");
        }, ct);
        var onlyC1 = new AccessContext { TenantId = t, UserId = owner, Actor = ActorKind.User, Companies = new Dictionary<Guid, Permission> { [c1] = Permission.DocumentsRead } };
        var docs = await db.App.RunAsync(onlyC1, s => s.QueryAsync<string>("SELECT ksef_number FROM app.documents"), ct);
        Assert.Equal(["K-1"], docs);
        // Without office scope the company list is limited to granted companies.
        var companies = await db.App.RunAsync(onlyC1, s => s.QueryAsync<Guid>("SELECT id FROM app.companies"), ct);
        Assert.Equal([c1], companies);
    }

    [Fact]
    public async Task No_context_means_no_rows_and_context_does_not_leak_across_pooled_transactions()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => InsertDocumentAsync(s, c, "LEAK-1"), ct);

        // Single-connection pool: the second transaction necessarily reuses the physical connection.
        await using var single = new Db(PostgresFixture.With(db.AdminConnectionString, db.DatabaseName, "invoiceos_app", PostgresFixture.Passwords.App, maxPool: 1), DbRole.App);
        var first = await single.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.documents"), ct);
        Assert.Equal(1, first);
        var after = await single.RunSystemAsync(async (conn, tx) => (
            await conn.ExecuteScalarAsync<string>("SELECT coalesce(current_setting('app.tenant_id', true), '')", transaction: tx),
            await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM app.documents", transaction: tx)), ct);
        Assert.Equal("", after.Item1);
        Assert.Equal(0, after.Item2);

        // Without a transaction-scoped context even a session-level attempt sees nothing after commit.
        await using var conn2 = await single.DataSource.OpenConnectionAsync(ct);
        Assert.Equal(0, await conn2.ExecuteScalarAsync<long>("SELECT count(*) FROM app.companies"));
    }

    [Fact]
    public async Task Original_documents_audit_and_versions_are_immutable_for_runtime_roles()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var doc = await db.App.RunAsync(ctx, s => InsertDocumentAsync(s, c, "IMM-1"), ct);

        var upd = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.documents SET gross_total = 0 WHERE id = @doc", new { doc }), ct));
        Assert.Equal("42501", upd.SqlState);
        var del = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync("DELETE FROM app.documents WHERE id = @doc", new { doc }), ct));
        Assert.Equal("42501", del.SqlState);
        var audit = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.audit_log SET action = 'x.y.z'"), ct));
        Assert.Equal("42501", audit.SqlState);
        // The owner role is subject to FORCE RLS too: without tenant context it sees nothing...
        await using (var conn = new NpgsqlConnection(db.OwnerConnectionString))
        {
            await conn.OpenAsync(ct);
            Assert.Equal(0, await conn.ExecuteAsync("UPDATE app.documents SET gross_total = 1 WHERE id = @doc", new { doc }));
        }
        // ...and with context the immutability trigger still rejects rewriting original values (only legal hold may change).
        var ownerEx = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var conn = new NpgsqlConnection(db.OwnerConnectionString);
            await conn.OpenAsync(ct);
            await conn.ExecuteAsync("SELECT set_config('app.tenant_id', @t, false), set_config('app.company_ids', @cs, false)", new { t = t.ToString(), cs = "{" + c + "}" });
            await conn.ExecuteAsync("UPDATE app.documents SET gross_total = 1 WHERE id = @doc", new { doc });
        });
        Assert.Equal("42501", ownerEx.SqlState);
        await using (var conn = new NpgsqlConnection(db.OwnerConnectionString))
        {
            await conn.OpenAsync(ct);
            await conn.ExecuteAsync("SELECT set_config('app.tenant_id', @t, false), set_config('app.company_ids', @cs, false)", new { t = t.ToString(), cs = "{" + c + "}" });
            Assert.Equal(1, await conn.ExecuteAsync("UPDATE app.documents SET legal_hold = true WHERE id = @doc", new { doc }));
        }
    }

    [Fact]
    public async Task Gateway_roles_have_no_table_access_and_secrets_need_live_connection_epoch()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var conn = Guid.CreateVersion7();
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("""
            INSERT INTO app.connections (tenant_id, company_id, id, kind, environment, status, display_name, auth_method, created_by, granted_by, granted_at)
            VALUES (app.tenant_id(), @c, @conn, 'KSEF_READ', 'TEST', 'ACTIVE', 'KSeF TEST odczyt', 'KSEF_TOKEN', @u, @u, now())
            """, new { c, conn, u }), ct);

        await db.GatewayRead.RunSystemAsync(async (cn, tx) =>
            await cn.ExecuteAsync("SELECT app.gateway_store_credential(@t, @c, @conn, 'KSEF_READ', 'gw-read:v1', '\\x0102'::bytea)", new { t, c, conn }, tx), ct);
        var secret = await db.GatewayRead.RunSystemAsync(async (cn, tx) =>
            await cn.QuerySingleAsync<(string KeyRef, byte[] Cipher)>("SELECT * FROM app.gateway_get_credential(@t, @c, @conn, 'KSEF_READ', 1)", new { t, c, conn }, tx), ct);
        Assert.Equal([1, 2], secret.Cipher);

        // Direct table access is denied for gateway and app roles.
        var denied = await Assert.ThrowsAsync<PostgresException>(() => db.GatewayRead.RunSystemAsync(async (cn, tx) =>
            await cn.ExecuteScalarAsync<long>("SELECT count(*) FROM app.connection_secrets", transaction: tx), ct));
        Assert.Equal("42501", denied.SqlState);
        var deniedApp = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.connection_secrets"), ct));
        Assert.Equal("42501", deniedApp.SqlState);
        // Write gateway cannot use read connection; read gateway cannot call the submission check.
        var wrongPurpose = await Assert.ThrowsAsync<PostgresException>(() => db.GatewayWrite.RunSystemAsync(async (cn, tx) =>
            await cn.QuerySingleAsync<(string, byte[])>("SELECT * FROM app.gateway_get_credential(@t, @c, @conn, 'KSEF_WRITE', 1)", new { t, c, conn }, tx), ct));
        Assert.Contains("CONNECTION_PURPOSE_MISMATCH", wrongPurpose.MessageText, StringComparison.Ordinal);

        // Revocation: epoch bump + status change makes credentials unreadable immediately.
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.connections SET status = 'REVOKED', revoked_at = now(), revoked_by = @u, revocation_epoch = revocation_epoch + 1 WHERE id = @conn", new { conn, u }), ct);
        var revoked = await Assert.ThrowsAsync<PostgresException>(() => db.GatewayRead.RunSystemAsync(async (cn, tx) =>
            await cn.QuerySingleAsync<(string, byte[])>("SELECT * FROM app.gateway_get_credential(@t, @c, @conn, 'KSEF_READ', 1)", new { t, c, conn }, tx), ct));
        Assert.Contains("CONNECTION_REVOKED", revoked.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sql_role_ceiling_matches_domain_role_ceiling()
    {
        foreach (var role in Enum.GetValues<OfficeRole>())
        {
            var sql = await db.AdminScalarAsync<long>("SELECT app.role_company_ceiling(@r)", new { r = role.ToString() });
            Assert.Equal((long)RolePermissions.CompanyCeiling(role), sql);
        }
    }

    [Fact]
    public async Task Grants_respect_role_ceiling_and_membership_revocation_cascades_immediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(owner);
        var c = await db.NewCompanyAsync(t, owner);
        var reviewer = await db.NewUserAsync("Recenzent");
        var ctx = PostgresFixture.OwnerContext(t, owner, c);
        await db.App.RunAsync(ctx, s => s.ExecuteAsync("INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (app.tenant_id(), @reviewer, 'Reviewer', @owner)", new { reviewer, owner }), ct);

        var tooMuch = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync(
            "INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @c, @reviewer, @p, @owner)",
            new { c, reviewer, owner, p = (long)Permission.InvoicesEdit }), ct));
        Assert.Equal("23514", tooMuch.SqlState);

        await db.App.RunAsync(ctx, s => s.ExecuteAsync(
            "INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @c, @reviewer, @p, @owner)",
            new { c, reviewer, owner, p = (long)(Permission.DocumentsRead | Permission.FindingsReview) }), ct);
        var before = await db.App.RunSystemAsync(async (cn, tx) => (await cn.QueryAsync<(string Role, bool K, Guid? Company, long? Perm, bool? CK)>(
            "SELECT * FROM app.principal_context(@reviewer, @t)", new { reviewer, t }, tx)).ToList(), ct);
        Assert.Single(before);
        Assert.Equal(c, before[0].Company);

        await db.App.RunAsync(ctx, s => s.ExecuteAsync("UPDATE app.memberships SET status = 'REVOKED', revoked_at = now(), revoked_by = @owner WHERE user_id = @reviewer", new { owner, reviewer }), ct);
        var after = await db.App.RunSystemAsync(async (cn, tx) => (await cn.QueryAsync<(string, bool, Guid?, long?, bool?)>(
            "SELECT * FROM app.principal_context(@reviewer, @t)", new { reviewer, t }, tx)).ToList(), ct);
        Assert.Empty(after);
        var grantRevoked = await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<bool>("SELECT revoked_at IS NOT NULL FROM app.company_grants WHERE user_id = @reviewer", new { reviewer }), ct);
        Assert.True(grantRevoked);
        // Revoked memberships cannot simply be flipped back.
        var reactivate = await Assert.ThrowsAsync<PostgresException>(() => db.App.RunAsync(ctx, s => s.ExecuteAsync(
            "UPDATE app.memberships SET status = 'ACTIVE', revoked_at = NULL WHERE user_id = @reviewer", new { reviewer }), ct));
        Assert.Equal("23514", reactivate.SqlState);
    }

    [Fact]
    public async Task Audit_chain_verifies_and_detects_tampering()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        for (var i = 0; i < 5; i++)
            await db.App.RunAsync(ctx, s => s.AuditAsync("test.event", "company", c.ToString(), c, new { n = i }), ct);
        Assert.Null(await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));
        Assert.Throws<InvalidOperationException>(() => AuditDetails.EnsureSafe("{\"nip\":\"5260250995\"}"));

        await db.AdminExecAsync("ALTER TABLE app.audit_log DISABLE TRIGGER audit_no_update; UPDATE app.audit_log SET details = '{\"n\":99}' WHERE tenant_id = @t AND seq = 3; ALTER TABLE app.audit_log ENABLE TRIGGER audit_no_update;", new { t });
        Assert.Equal(3, await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long?>("SELECT broken_seq FROM app.audit_verify_current()"), ct));
    }
}
