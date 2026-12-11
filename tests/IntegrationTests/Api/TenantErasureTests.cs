using System.Net;
using System.Text;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Audit;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Migration 0030 (privacy R-1/R-2/R-3): four-eyes office erasure, frozen on approval, executed by the worker only when a grace
/// period is configured, blocked by legal hold, deleting every row and blob of the office and nothing of any other office.</summary>
[Collection(JobRunnerCollection.Name)]
public sealed class TenantErasureTests(PostgresFixture pg)
{
    /// <summary>Rows of the office in every table that has a tenant_id (admin view, RLS bypassed), plus the office row itself.</summary>
    private async Task<Dictionary<string, long>> RowsAsync(Guid tenant)
    {
        var tables = await pg.AdminQueryAsync<string>("""
            SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'app' AND c.relkind = 'r'
              AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped)
              AND c.relname <> 'tenant_erasures'
            ORDER BY 1
            """);
        var result = new Dictionary<string, long>();
        foreach (var t in tables)
        {
            var n = await pg.AdminScalarAsync<long>($"SELECT count(*) FROM app.\"{t}\" WHERE tenant_id = @tenant", new { tenant });
            if (n > 0) result[t] = n;
        }
        var offices = await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.offices WHERE id = @tenant", new { tenant });
        if (offices > 0) result["offices"] = offices;
        return result;
    }

    private static async Task<(Guid Office, Guid Company)> OfficeWithDataAsync(ApiHost host, ApiClient c, string email)
    {
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, email);
        var csv = Encoding.UTF8.GetBytes("id;nr;waluta;brutto;data;status\nE1;FV/1;PLN;10,00;2026-11-05;Z\nE2;FV/2;PLN;20,00;2026-11-06;B\n");
        await c.UploadAsync($"/api/o/{o}/c/{co}/imports", "ERP_NEUTRAL", "erp.csv", csv,
            ImportCorrectnessTests.Json(ImportCorrectnessTests.ErpManifest(csv, 2)));
        await c.PostAsync($"/api/o/{o}/support-requests", new { category = "OTHER", subject = "Zgłoszenie DEMO", message = "Syntetyczna treść.", companyId = co });
        await host.DrainJobsAsync();
        return (o, co);
    }

    [Fact]
    public async Task Approved_erasure_freezes_then_removes_every_row_and_blob_of_the_office_and_nothing_else()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        using var other = host.NewClient();
        var (o, co) = await OfficeWithDataAsync(host, c, "erase-me@example.test");
        var (keep, _) = await OfficeWithDataAsync(host, other, "keep-me@example.test");
        var userId = await pg.AdminScalarAsync<Guid>("SELECT user_id FROM app.memberships WHERE tenant_id = @o LIMIT 1", new { o });
        var keys = (await pg.AdminQueryAsync<string>("SELECT storage_key FROM app.objects WHERE tenant_id = @o", new { o })).ToList();
        var blobs = host.WorkerServices.GetRequiredService<IBlobStore>();
        Assert.NotEmpty(keys);
        foreach (var k in keys) Assert.True(await blobs.ExistsAsync(k, ct), k);
        var before = await RowsAsync(o);
        Assert.True(before.ContainsKey("documents") && before.ContainsKey("audit_log") && before.ContainsKey("tenant_keys") && before.ContainsKey("support_requests"), string.Join(",", before.Keys));

        // External anchors exist for the office before the erasure.
        var anchorRoot = Path.Combine(pg.BlobRoot, "anchors-" + Guid.NewGuid().ToString("N")[..8]);
        var anchors = new AuditAnchorService(pg.Worker, new FileAnchorSink(anchorRoot), TimeProvider.System, NullLogger<AuditAnchorService>.Instance);
        await anchors.RunAsync(1000, ct);
        var keepBefore = await RowsAsync(keep);

        // Four eyes: the proposer cannot approve.
        var id = await TenantErasureOperations.ProposeAsync(pg.OwnerConnectionString, o, "CONTRACT_ENDED", "TICKET-1234", "operator-a", ct);
        var self = await Assert.ThrowsAsync<PostgresException>(() => TenantErasureOperations.DecideAsync(pg.OwnerConnectionString, id, "Operator-A", true, ct));
        Assert.Contains("ERASURE_FOUR_EYES", self.MessageText);
        Assert.Equal("APPROVED", await TenantErasureOperations.DecideAsync(pg.OwnerConnectionString, id, "operator-b", true, ct));

        // Frozen at once: members lose access, kill switch on; nothing deleted yet.
        using (var res = await c.SendAsync(HttpMethod.Get, $"/api/o/{o}/c/{co}/documents", null))
            Assert.True(res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized, res.StatusCode.ToString());
        Assert.True(await pg.AdminScalarAsync<bool>("SELECT kill_switch FROM app.offices WHERE id = @o", new { o }));
        Assert.Equal(before["documents"], (await RowsAsync(o))["documents"]);

        // Disabled without a configured grace period; not due before the grace period ends.
        TenantErasureService Service(int? grace) => new(pg.Worker, blobs, new TenantErasurePolicy(grace), NullLogger<TenantErasureService>.Instance);
        Assert.Equal(0, (await Service(null).RunAsync(ct)).Executed);
        Assert.Equal(0, (await Service(1).RunAsync(ct)).Executed);
        await pg.AdminExecAsync("UPDATE app.tenant_erasures SET decided_at = now() - interval '2 days' WHERE id = @id", new { id });

        // Legal hold blocks the erasure.
        await pg.AdminExecAsync("UPDATE app.documents SET legal_hold = true WHERE tenant_id = @o AND id = (SELECT id FROM app.documents WHERE tenant_id = @o LIMIT 1)", new { o });
        Assert.Equal(0, (await Service(1).RunAsync(ct)).Executed);
        Assert.Equal("BLOCKED_LEGAL_HOLD", await pg.AdminScalarAsync<string>("SELECT status FROM app.tenant_erasures WHERE id = @id", new { id }));
        Assert.True(await blobs.ExistsAsync(keys[0], ct));
        await pg.AdminExecAsync("UPDATE app.documents SET legal_hold = false WHERE tenant_id = @o", new { o });

        var run = await Service(1).RunAsync(ct);
        Assert.Equal((1, 0), (run.Executed, run.Failed));
        Assert.Empty(await RowsAsync(o));
        foreach (var k in keys) Assert.False(await blobs.ExistsAsync(k, ct), k);
        Assert.Equal(0, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.users WHERE id = @userId", new { userId }));
        var record = (await TenantErasureOperations.ListAsync(pg.OwnerConnectionString, ct)).Single(e => e.Id == id);
        Assert.Equal("EXECUTED", record.Status);
        Assert.Equal(keys.Count, record.BlobsErased);
        Assert.Equal(keepBefore, await RowsAsync(keep));

        // The erased office's anchors are reported as erased, not as missing chain entries.
        var report = await anchors.VerifyAsync(o, ct);
        Assert.True(report.Ok, string.Join(", ", report.Problems));
        Assert.True(report.ErasedTenantAnchors > 0);
        Assert.True((await anchors.VerifyAsync(keep, ct)).Ok);

        // A second erasure of the same office cannot be proposed (the office no longer exists).
        await Assert.ThrowsAsync<PostgresException>(() => TenantErasureOperations.ProposeAsync(pg.OwnerConnectionString, o, "CONTRACT_ENDED", "TICKET-1235", "operator-a", ct));
    }

    [Fact]
    public async Task Runtime_roles_cannot_erase_or_use_the_erasure_marker()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await pg.NewUserAsync();
        var t = await pg.NewOfficeAsync(u);
        var c = await pg.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        await pg.App.RunAsync(ctx, s => s.AuditAsync("test.event", "company", c.ToString(), c), ct);
        var id = await TenantErasureOperations.ProposeAsync(pg.OwnerConnectionString, t, "CUSTOMER_REQUEST", "TICKET-9", "operator-a", ct);

        // The app role cannot call the worker functions or the operator functions.
        foreach (var sql in new[] { "SELECT app.execute_tenant_erasure(@id, 0)", "SELECT app.erasure_decide(@id, 'operator-z', true)", "SELECT count(*) FROM app.tenant_erasures" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => pg.App.RunAsync(ctx, s => s.ExecuteScalarAsync<object>(sql, new { id }), ct));
            Assert.Equal("42501", ex.SqlState);
        }
        // The worker cannot execute an erasure that was not approved.
        var notApproved = await Assert.ThrowsAsync<PostgresException>(() => pg.Worker.RunAsync(AccessContext.System(t, null, ActorKind.Worker),
            s => s.ExecuteScalarAsync<object>("SELECT app.execute_tenant_erasure(@id, 0)", new { id }), ct));
        Assert.Contains("ERASURE_NOT_APPROVED", notApproved.MessageText);
        // Setting the marker as a runtime role does not unlock deletes of immutable rows.
        foreach (var db in new[] { pg.App, pg.Worker })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => db.RunAsync(ctx, async s =>
            {
                await s.ExecuteScalarAsync<string>("SELECT set_config('app.erasing_tenant', @t, true)", new { t = t.ToString() });
                return await s.ExecuteAsync("DELETE FROM app.audit_log WHERE tenant_id = @t", new { t });
            }, ct));
            Assert.Equal("42501", ex.SqlState);
        }
        await TenantErasureOperations.CancelAsync(pg.OwnerConnectionString, id, "operator-b", ct);
        Assert.Equal("CANCELLED", (await TenantErasureOperations.ListAsync(pg.OwnerConnectionString, ct)).Single(e => e.Id == id).Status);
        Assert.True(await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.audit_log WHERE tenant_id = @t", new { t }) > 0);
    }
}
