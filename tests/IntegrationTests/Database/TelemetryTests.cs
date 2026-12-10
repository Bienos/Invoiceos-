using Dapper;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.IntegrationTests.Support;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0033: activation telemetry is aggregate-only and counts each office at most once per milestone. Other test
/// classes run in parallel and also create offices, so deltas are measured inside one transaction that first locks the counter rows
/// (an upsert of +0); concurrent writers wait for it, and the transaction is rolled back so nothing leaks into other tests.</summary>
public class TelemetryTests(PostgresFixture db)
{
    private static async Task LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, params string[] metrics)
    {
        foreach (var m in metrics)
            await c.ExecuteAsync("INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, @m, 0) ON CONFLICT (day, metric) DO UPDATE SET count = app.telemetry_daily.count",
                new { m }, tx);
    }

    private static Task<long> CountAsync(NpgsqlConnection c, NpgsqlTransaction tx, string m) =>
        c.ExecuteScalarAsync<long>("SELECT count FROM app.telemetry_daily WHERE day = current_date AND metric = @m", new { m }, tx);

    [Fact]
    public async Task Each_office_counts_once_per_milestone_and_a_new_trial_is_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var office = Guid.CreateVersion7();
        var (wrapped, mref) = await db.Keys.NewWrappedKeyAsync(office, ct);
        await using var c = new NpgsqlConnection(db.AdminDbConnectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string[] metrics = ["office_created", "trial_started", "first_company", "first_sync", "first_invoice"];
        await LockAsync(c, tx, metrics);
        var before = new Dictionary<string, long>();
        foreach (var m in metrics) before[m] = await CountAsync(c, tx, m);

        await c.ExecuteAsync("SELECT app.create_office(@office, @u, 'Biuro telemetrii DEMO', NULL, true, 'BIURO', 14, @wrapped, @mref)",
            new { office, u, wrapped, mref }, tx);
        foreach (var step in new[] { "company", "first_sync", "first_sync", "company", "first_invoice", "billing_series" })
            await c.ExecuteAsync("INSERT INTO app.onboarding_steps (tenant_id, step) VALUES (@office, @step) ON CONFLICT DO NOTHING", new { office, step }, tx);

        foreach (var m in metrics) Assert.Equal(before[m] + 1, await CountAsync(c, tx, m));
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Backfill_records_milestones_reached_before_0033_without_counting_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var conn = Guid.CreateVersion7();
        await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.ExecuteAsync("""
            INSERT INTO app.connections (tenant_id, company_id, id, kind, environment, status, display_name, auth_method, created_by)
            VALUES (app.tenant_id(), @c, @conn, 'KSEF_READ', 'DEMO', 'ACTIVE', 'DEMO', 'DEMO', @u);
            -- A synchronisation persisted before the milestone existed (no onboarding row for it).
            INSERT INTO app.ksef_export_runs (tenant_id, company_id, connection_id, connection_epoch, subject_type, window_from, status, completed_at)
            VALUES (app.tenant_id(), @c, @conn, 0, 'Subject2', now() - interval '2 days', 'PERSISTED', now() - interval '1 day');
            """, new { c, conn, u }), ct);
        var script = await new StreamReader(typeof(MigrationRunner).Assembly.GetManifestResourceStream("InvoiceOS.Migrations.0034_activation_backfill.sql")!)
            .ReadToEndAsync(ct);

        await using var o = new NpgsqlConnection(db.OwnerConnectionString);
        await o.OpenAsync(ct);
        await using var tx = await o.BeginTransactionAsync(ct);
        // Table lock first, then the counter row: inserts into onboarding_steps (the only writers of first_sync) wait for us.
        await o.ExecuteAsync("LOCK TABLE app.onboarding_steps IN ACCESS EXCLUSIVE MODE", transaction: tx);
        await LockAsync(o, tx, "first_sync");
        var before = await CountAsync(o, tx, "first_sync");
        await o.ExecuteAsync(script, transaction: tx);

        Assert.Equal(1, await o.ExecuteScalarAsync<long>("SELECT count(*) FROM app.onboarding_steps WHERE tenant_id = @t AND step = 'first_sync'", new { t }, tx));
        Assert.Equal(before, await CountAsync(o, tx, "first_sync"));
        Assert.Equal("O", await o.ExecuteScalarAsync<string>("SELECT tgenabled::text FROM pg_trigger WHERE tgname = 'onboarding_steps_telemetry'", transaction: tx));
        // FORCE RLS is back: the owner sees no tenant rows again.
        Assert.True(await o.ExecuteScalarAsync<bool>("SELECT bool_and(relforcerowsecurity) FROM pg_class WHERE oid IN ('app.ksef_export_runs'::regclass, 'app.invoices'::regclass)", transaction: tx));
        Assert.Equal(0, await o.ExecuteScalarAsync<long>("SELECT count(*) FROM app.ksef_export_runs WHERE tenant_id = @t", new { t }, tx));
        // Idempotent: a second run inserts nothing.
        await o.ExecuteAsync(script, transaction: tx);
        Assert.Equal(1, await o.ExecuteScalarAsync<long>("SELECT count(*) FROM app.onboarding_steps WHERE tenant_id = @t AND step = 'first_sync'", new { t }, tx));
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Weekly_active_offices_is_a_gauge_refreshed_by_the_worker_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        await db.NewOfficeAsync(u);
        await db.AdminExecAsync("INSERT INTO app.user_sessions (user_id, expires_at) VALUES (@u, now() + interval '1 hour')", new { u });

        await using (var w = new NpgsqlConnection(db.WorkerConnectionString))
        {
            await w.OpenAsync(ct);
            await using var tx = await w.BeginTransactionAsync(ct);
            var first = await w.ExecuteScalarAsync<long>("SELECT app.record_weekly_active_offices()", transaction: tx);
            Assert.True(first >= 1);
            // Same transaction: the row is ours, so a second refresh must replace the value, not add to it.
            var second = await w.ExecuteScalarAsync<long>("SELECT app.record_weekly_active_offices()", transaction: tx);
            Assert.Equal(second, await CountAsync(w, tx, "weekly_active_office"));
            await tx.CommitAsync(ct);
        }

        await using var app = new NpgsqlConnection(db.AppConnectionString);
        await app.OpenAsync(ct);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteScalarAsync<long>("SELECT app.record_weekly_active_offices()"));
        Assert.Equal("42501", ex.SqlState);
        // The counters accept only the documented metric names (no free text can be smuggled in as a metric).
        var bad = await Assert.ThrowsAsync<PostgresException>(() => db.AdminExecAsync(
            "INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, 'nip_5260001246', 1)"));
        Assert.Equal("23514", bad.SqlState);
    }

    [Fact]
    public async Task Report_sums_events_reports_gauges_by_latest_value_and_has_no_ratio_without_a_denominator()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        await db.NewOfficeAsync(u);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var lines = await TelemetryReport.BuildAsync(db.OwnerConnectionString, 30, today, ct);
        Assert.Equal(TelemetryReport.Metrics, lines.Select(l => l.Metric));
        Assert.True(lines.Single(l => l.Metric == "office_created").Value >= 1);
        Assert.True(lines.Single(l => l.Metric == "weekly_active_office").Gauge);
        var synthetic = new List<TelemetryLine> { new("office_created", 0, false, null), new("first_sync", 3, false, today) };
        Assert.Null(TelemetryReport.Ratio(synthetic, "first_sync", "office_created"));
        var some = new List<TelemetryLine> { new("office_created", 3, false, today), new("first_sync", 2, false, today) };
        Assert.Equal(66.7m, TelemetryReport.Ratio(some, "first_sync", "office_created"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TelemetryReport.BuildAsync(db.OwnerConnectionString, 0, today, ct));
    }
}
