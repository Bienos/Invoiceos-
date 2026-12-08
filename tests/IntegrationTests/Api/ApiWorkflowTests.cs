using System.Net;
using System.Text;
using System.Text.Json;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>
/// End-to-end through the real HTTP API, real PostgreSQL (runtime roles + FORCE RLS) and the real job runner. Synthetic DEMO data only.
/// </summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ApiWorkflowTests(PostgresFixture pg)
{
    private static int _seed = 5000;

    private static string NewNip() => Nip.Synthetic(Interlocked.Increment(ref _seed));

    internal static async Task<(Guid Office, Guid Company, string Nip)> SetupAsync(ApiClient c, string email)
    {
        await c.LoginAsync(email, "Księgowa DEMO");
        var office = (await c.PostAsync("/api/offices", new { name = "Biuro DEMO " + email, nip = (string?)null, demo = true, planCode = "BIURO" })).GetProperty("id").GetGuid();
        var nip = NewNip();
        var company = (await c.PostAsync($"/api/o/{office}/companies", new { name = "Firma DEMO sp. z o.o.", nip, demo = true })).GetProperty("id").GetGuid();
        return (office, company, nip);
    }

    internal static byte[] IncomingInvoiceXml(string buyerNip, string sellerNip, string number, decimal net, DateOnly issue) =>
        Fa3Builder.Build(new InvoiceDraft
        {
            Kind = InvoiceKind.Vat,
            Number = number,
            IssueDate = issue,
            SaleDate = issue,
            Currency = CurrencyCode.Pln,
            Seller = new Party(sellerNip, "DEMO Dostawca sp. z o.o.", "PL", "ul. Syntetyczna 1, 00-001 Warszawa", null),
            Buyer = new Party(buyerNip, "Firma DEMO sp. z o.o.", "PL", "ul. Testowa 2, 30-001 Kraków", null),
            Lines = [new InvoiceLineInput("Usługa hostingu DEMO", "szt.", 1m, net, "23")],
        }, new DateTimeOffset(issue.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero)).Xml;

    [Fact]
    public async Task Unauthenticated_requests_are_rejected_and_csrf_is_enforced()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("/api/me")).StatusCode);
        // State-changing request without CSRF token
        var res = await c.SendAsync(HttpMethod.Post, "/api/auth/dev-login", new { email = "a@example.test" }, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("CSRF_INVALID", ApiClient.Code(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement));

        await c.LoginAsync("csrf-user@example.test");
        var me = await c.GetAsync("/api/me");
        Assert.Equal("csrf-user@example.test", me.GetProperty("email").GetString());
        // Cross-origin state change is refused even with a valid token
        var cross = await c.SendAsync(HttpMethod.Post, "/api/offices", new { name = "X", demo = true, planCode = "START" }, configure: r => r.Headers.Add("Origin", "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        // Unknown API route is a JSON 404, not the SPA shell
        var unknown = await c.Http.GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        // Security headers
        Assert.Equal("nosniff", unknown.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("frame-ancestors 'none'", unknown.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("no-store", unknown.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Cross_tenant_access_through_the_api_is_not_found()
    {
        using var host = new ApiHost(pg);
        using var a = host.NewClient();
        using var b = host.NewClient();
        var (officeA, companyA, _) = await SetupAsync(a, "tenant-a@example.test");
        var (officeB, _, _) = await SetupAsync(b, "tenant-b@example.test");

        // B cannot see A's office at all, nor reach A's company through its own office id.
        Assert.Equal("NOT_FOUND", ApiClient.Code(await b.GetAsync($"/api/o/{officeA}/companies", HttpStatusCode.NotFound)));
        Assert.Equal("COMPANY_ACCESS_DENIED", ApiClient.Code(await b.GetAsync($"/api/o/{officeB}/c/{companyA}/documents", HttpStatusCode.NotFound)));
        Assert.Equal("COMPANY_ACCESS_DENIED", ApiClient.Code(await b.PostAsync($"/api/o/{officeB}/c/{companyA}/recon-runs",
            new { periodFrom = "2026-11-01", periodTo = "2026-11-30" }, HttpStatusCode.NotFound)));
        // A still works.
        Assert.Equal(1, (await a.GetAsync($"/api/o/{officeA}/companies")).GetArrayLength());
    }

    [Fact]
    public async Task Import_reconcile_review_month_end_audit_and_export_workflow()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, nip) = await SetupAsync(c, "workflow@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var supplier = NewNip();

        // 1. Manual XML import (two synthetic incoming invoices), processed by the worker.
        var xml1 = IncomingInvoiceXml(nip, supplier, "FV/DEMO/11/1", 100m, new DateOnly(2026, 11, 5));
        var xml2 = IncomingInvoiceXml(nip, supplier, "FV/DEMO/11/2", 250m, new DateOnly(2026, 11, 6));
        var imp1 = await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv1.xml", xml1);
        await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv2.xml", xml2);
        Assert.True(await host.DrainJobsAsync() >= 2);
        var imports = await c.GetAsync($"{basePath}/imports");
        Assert.All(imports.EnumerateArray(), i => Assert.Equal("COMPLETED", i.GetProperty("status").GetString()));
        var docs = await c.GetAsync($"{basePath}/documents?size=10");
        Assert.Equal(2, docs.GetProperty("items").GetArrayLength());
        var doc = docs.GetProperty("items")[0];
        Assert.Equal("INCOMING", doc.GetProperty("direction").GetString());
        var docId = doc.GetProperty("id").GetGuid();
        var detail = await c.GetAsync($"{basePath}/documents/{docId}");
        Assert.Equal(64, detail.GetProperty("originalSha256").GetString()!.Length);
        // Original bytes are returned exactly as uploaded (decrypted, hash-identical).
        var original = await c.Http.GetByteArrayAsync($"{basePath}/documents/{docId}/original");
        Assert.Contains(Hashing.Sha256Hex(original), new[] { Hashing.Sha256Hex(xml1), Hashing.Sha256Hex(xml2) });
        // Re-uploading the same file does not duplicate the document.
        await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv1-again.xml", xml1);
        await host.DrainJobsAsync();
        Assert.Equal(2, (await c.GetAsync($"{basePath}/documents?size=10")).GetProperty("items").GetArrayLength());

        // 2. Neutral ERP import with manifest: one matching record, one ERP-only record.
        var csv = Encoding.UTF8.GetBytes($"id;nip;nr;waluta;brutto;data;status\nE1;{supplier};FV/DEMO/11/1;PLN;123,00;2026-11-05;Z\nE2;{supplier};FV/DEMO/11/9;PLN;50,00;2026-11-07;B\n");
        var manifest = Encoding.UTF8.GetBytes($$"""
            {"format":"invoiceos.erp-neutral/1","sourceSystem":"demo-erp","periodFrom":"2026-11-01","periodTo":"2026-11-30","direction":"incoming",
             "postingStates":["buffer","posted"],"completeness":"complete","recordCount":2,
             "file":{"sha256":"{{Hashing.Sha256Hex(csv)}}","encoding":"utf-8","delimiter":";","decimalSeparator":","},
             "columns":{"externalId":"id","issuerNip":"nip","invoiceNumber":"nr","currency":"waluta","grossTotal":"brutto","issueDate":"data","postingState":"status"},
             "valueMaps":{"postingState":{"B":"buffer","Z":"posted"} } }
            """);
        await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", csv, manifest);
        await host.DrainJobsAsync();
        var erpImport = (await c.GetAsync($"{basePath}/imports")).EnumerateArray().First(i => i.GetProperty("kind").GetString() == "ERP_NEUTRAL");
        Assert.Equal("COMPLETED", erpImport.GetProperty("status").GetString());
        var snapshots = await c.GetAsync($"{basePath}/snapshots?source=ERP");
        Assert.Equal("COMPLETE", snapshots[0].GetProperty("coverageStatus").GetString());

        // 3. Reconciliation run (idempotent by key) → findings; KSeF coverage is UNKNOWN without a KSeF connection, never assumed complete.
        var run = await c.PostAsync($"{basePath}/recon-runs", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" }, idempotencyKey: "recon-1");
        var run2 = await c.PostAsync($"{basePath}/recon-runs", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" }, idempotencyKey: "recon-1");
        Assert.Equal(run.GetProperty("id").GetGuid(), run2.GetProperty("id").GetGuid());
        await host.DrainJobsAsync();
        var runs = await c.GetAsync($"{basePath}/recon-runs");
        Assert.Equal(1, runs.GetArrayLength());
        Assert.Equal("UNKNOWN", runs[0].GetProperty("ksefCoverage").GetString());
        var findings = await c.GetAsync($"/api/o/{o}/findings?companyId={co}");
        var items = findings.GetProperty("items");
        Assert.True(items.GetArrayLength() >= 2, findings.ToString());
        Assert.All(items.EnumerateArray(), f => Assert.Equal("OPEN", f.GetProperty("reviewStatus").GetString()));
        // Manual XML carries no KSeF number, so it is never identity-matched; ERP records are never claimed "missing in KSeF" while coverage is unknown.
        Assert.Equal(2, items.EnumerateArray().Count(f => f.GetProperty("reasonCode").GetString() == "KSEF_NUMBER_MISSING"));
        Assert.All(items.EnumerateArray().Where(f => f.GetProperty("code").GetString() == "COVERAGE_INCOMPLETE"),
            f => Assert.Equal("Unknown", f.GetProperty("coverageStatus").GetString()));
        Assert.DoesNotContain(items.EnumerateArray(), f => f.GetProperty("code").GetString() == "MISSING_IN_KSEF");

        // 4. Review: comment, stale version rejected, status change with reason, bulk assign.
        var f0 = items[0];
        var fid = f0.GetProperty("id").GetGuid();
        var ver = f0.GetProperty("version").GetInt32();
        await c.PostAsync($"{basePath}/findings/{fid}/comments", new { comment = "Sprawdzam z klientem (DEMO)." });
        Assert.Equal("VERSION_CONFLICT", ApiClient.Code(await c.PostAsync($"{basePath}/findings/{fid}/status",
            new { toStatus = "IN_REVIEW", expectedVersion = ver - 1, reasonCode = (string?)null, comment = (string?)null }, HttpStatusCode.Conflict)));
        await c.PostAsync($"{basePath}/findings/{fid}/status", new { toStatus = "IN_REVIEW", expectedVersion = ver, reasonCode = (string?)null, comment = (string?)null });
        var fd = await c.GetAsync($"{basePath}/findings/{fid}");
        Assert.Equal("IN_REVIEW", fd.GetProperty("summary").GetProperty("reviewStatus").GetString());
        Assert.True(fd.GetProperty("events").GetArrayLength() >= 2);

        // 5. Month-end readiness: cannot be READY while KSeF coverage is unknown and findings are open.
        var readiness = await c.GetAsync($"{basePath}/month-end/2026-11");
        Assert.NotEqual("READY", readiness.GetProperty("readiness").GetString());
        var report = await c.PostAsync($"{basePath}/month-end/2026-11/reports");
        var reportCsv = await c.Http.GetByteArrayAsync($"{basePath}/month-end-reports/{report.GetProperty("id").GetGuid()}/download");
        Assert.Equal(report.GetProperty("reportHash").GetString(), Hashing.Sha256Hex(reportCsv));

        // 6. Today aggregates; audit chain verifies; export is produced by the worker and downloadable.
        var today = await c.GetAsync($"/api/o/{o}/today");
        Assert.Equal(1, today.GetProperty("companies").GetArrayLength());
        var verify = await c.PostAsync($"/api/o/{o}/audit/verify");
        Assert.True(verify.GetProperty("intact").GetBoolean());
        Assert.True(verify.GetProperty("entries").GetInt64() > 5);
        var audit = await c.GetAsync($"/api/o/{o}/audit?companyId={co}&size=5");
        Assert.Equal(5, audit.GetProperty("items").GetArrayLength());
        var export = await c.PostAsync($"{basePath}/exports", new { kind = "DOCUMENTS_CSV" });
        await host.DrainJobsAsync();
        var exports = await c.GetAsync($"{basePath}/exports");
        Assert.Equal("READY", exports[0].GetProperty("status").GetString());
        var exportCsv = Encoding.UTF8.GetString(await c.Http.GetByteArrayAsync($"{basePath}/exports/{export.GetProperty("id").GetGuid()}/download"));
        Assert.Contains("FV/DEMO/11/1", exportCsv, StringComparison.Ordinal);
        Assert.Equal(5, exportCsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length); // header + 2 manual XML + 2 ERP records
        _ = imp1;
    }
}
