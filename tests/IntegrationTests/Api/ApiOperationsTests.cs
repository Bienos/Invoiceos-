using System.Net;
using System.Text;
using System.Text.Json;
using InvoiceOS.Domain.Common;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Bank matching, AI suggestions (DEMO mock only), DEMO subscription checkout/webhooks and the kill switch through the HTTP API.</summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ApiOperationsTests(PostgresFixture pg)
{
    [Fact]
    public async Task Bank_import_proposes_reference_matches_and_requires_human_confirmation()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(c, "bank@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var supplier = Nip.Synthetic(8801);
        await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv.xml", ApiWorkflowTests.IncomingInvoiceXml(nip, supplier, "FV/B/77", 100m, new DateOnly(2026, 11, 2)));
        await host.DrainJobsAsync();

        var csv = Encoding.UTF8.GetBytes(
            "externalRef;bookingDate;amount;currency;counterpartyName;remittance\n" +
            "TX-1;2026-11-10;-123,00;PLN;DEMO Dostawca;Zapłata za FV/B/77\n" +
            "TX-2;2026-11-11;-50,00;PLN;Inny DEMO;Opłata bez referencji\n" +
            "TX-2;2026-11-11;-50,00;PLN;Inny DEMO;Duplikat referencji\n");
        await c.UploadAsync($"{basePath}/imports", "BANK_CSV", "wyciag.csv", csv);
        await host.DrainJobsAsync();
        var imp = (await c.GetAsync($"{basePath}/imports")).EnumerateArray().First(i => i.GetProperty("kind").GetString() == "BANK_CSV");
        Assert.Equal("COMPLETED_WITH_REJECTIONS", imp.GetProperty("status").GetString());
        var statements = await c.GetAsync($"{basePath}/bank/statements");
        Assert.Equal(2, statements[0].GetProperty("transactionCount").GetInt32());

        var txs = (await c.GetAsync($"{basePath}/bank/transactions")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, txs.Count);
        var paid = txs.Single(t => t.GetProperty("amount").GetDecimal() == -123.00m);
        Assert.Equal("PROPOSED", paid.GetProperty("matchStatus").GetString());
        var other = txs.Single(t => t.GetProperty("amount").GetDecimal() == -50.00m);
        Assert.NotEqual("PROPOSED", other.GetProperty("matchStatus").GetString());

        var detail = await c.GetAsync($"{basePath}/bank/transactions/{paid.GetProperty("id").GetGuid()}");
        var link = detail.GetProperty("links")[0];
        Assert.Equal("FV/B/77", link.GetProperty("invoiceNumber").GetString());
        Assert.Equal(123.00m, link.GetProperty("allocatedAmount").GetDecimal());
        Assert.Equal("PROPOSED", link.GetProperty("status").GetString());

        await c.PostAsync($"{basePath}/bank/transactions/{paid.GetProperty("id").GetGuid()}/confirm");
        detail = await c.GetAsync($"{basePath}/bank/transactions/{paid.GetProperty("id").GetGuid()}");
        Assert.Equal("CONFIRMED", detail.GetProperty("links")[0].GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("links")[0].GetProperty("decidedBy").ValueKind);
    }

    [Fact]
    public async Task Ai_is_off_by_default_and_demo_model_only_suggests()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(c, "ai@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv.xml", ApiWorkflowTests.IncomingInvoiceXml(nip, Nip.Synthetic(8802), "FV/AI/1", 10m, new DateOnly(2026, 11, 2)));
        await host.DrainJobsAsync();
        var docId = (await c.GetAsync($"{basePath}/documents")).GetProperty("items")[0].GetProperty("id").GetGuid();

        Assert.Equal("AI_DISABLED", ApiClient.Code(await c.PostAsync($"{basePath}/ai/suggestions", new { documentIds = new[] { docId } }, HttpStatusCode.Conflict)));
        var settings = await c.GetAsync($"{basePath}/settings");
        Assert.Equal("OFF", settings.GetProperty("aiMode").GetString());
        await c.PutAsync($"{basePath}/settings", new
        {
            reconAmountTolerance = 0m, reconRequirePosted = false, ksefWriteEnvironment = "DEMO", defaultCurrency = "PLN", aiEnabled = true,
            version = settings.GetProperty("version").GetInt32(),
        });
        Assert.Equal("MOCK_DEMO", (await c.GetAsync($"{basePath}/settings")).GetProperty("aiMode").GetString());
        await c.PostAsync($"{basePath}/ai/suggestions", new { documentIds = new[] { docId } });
        await host.DrainJobsAsync();
        var suggestions = await c.GetAsync($"{basePath}/ai/suggestions");
        var sug = Assert.Single(suggestions.EnumerateArray());
        Assert.Equal("MOCK_DEMO", sug.GetProperty("modelMode").GetString());
        Assert.Equal("PENDING", sug.GetProperty("reviewStatus").GetString());
        // Without an approved chart the model may never place an account; any account suggestion would have been rejected by validation.
        Assert.Equal(JsonValueKind.Null, sug.GetProperty("accountCode").ValueKind);
        // Nothing was posted.
        Assert.Equal(0, (await c.GetAsync($"{basePath}/postings")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Demo_checkout_activates_subscription_and_forged_webhooks_are_rejected()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, _, _) = await ApiWorkflowTests.SetupAsync(c, "plans@example.test");
        var sub = await c.GetAsync($"/api/o/{o}/subscription");
        Assert.Equal("Trialing", sub.GetProperty("status").GetString());

        var checkout = await c.PostAsync($"/api/o/{o}/subscription/checkout", new { planCode = "PRO" });
        Assert.Equal("DEMO", checkout.GetProperty("mode").GetString());
        var done = await c.PostAsync($"/api/o/{o}/subscription/demo-complete", new { planCode = "PRO" });
        Assert.Equal("APPLIED", done.GetProperty("result").GetString());
        sub = await c.GetAsync($"/api/o/{o}/subscription");
        Assert.Equal("Active", sub.GetProperty("status").GetString());
        Assert.Equal("PRO", sub.GetProperty("planCode").GetString());

        // Unsigned / wrongly signed webhook: rejected, state unchanged.
        var forged = JsonSerializer.SerializeToUtf8Bytes(new { id = "evt_forged", type = "customer.subscription.updated", data = new { tenantId = o, status = "canceled", planCode = "START" } });
        using var anon = host.NewClient();
        var res = await anon.Http.PostAsync("/api/webhooks/payments/demo", new ByteArrayContent(forged) { Headers = { { "Demo-Signature", "t=1,v1=deadbeef" } } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("Active", (await c.GetAsync($"/api/o/{o}/subscription")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Kill_switch_blocks_writes_but_not_reads()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "kill@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        await c.PostAsync($"/api/o/{o}/kill-switch", new { on = true, reason = "Test incydentu (DEMO)" });
        Assert.Equal("KILL_SWITCH_ACTIVE", ApiClient.Code(await c.PostAsync($"{basePath}/recon-runs",
            new { periodFrom = "2026-11-01", periodTo = "2026-11-30" }, HttpStatusCode.Conflict)));
        Assert.Equal(0, (await c.GetAsync($"{basePath}/documents")).GetProperty("items").GetArrayLength());
        await c.PostAsync($"/api/o/{o}/kill-switch", new { on = false, reason = (string?)null });
        await c.PostAsync($"{basePath}/recon-runs", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" });
    }
}
