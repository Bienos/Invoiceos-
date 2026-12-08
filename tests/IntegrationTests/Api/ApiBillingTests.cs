using System.Net;
using System.Text.Json;
using InvoiceOS.Domain.Common;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Billing through the HTTP API: master data, numbering, FA(3) validation, hash-bound approval, and fail-closed submission
/// when no write gateway is configured (never a fake success). Synthetic DEMO data only.</summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ApiBillingTests(PostgresFixture pg)
{
    internal static async Task<(Guid Customer, Guid Series)> MasterDataAsync(ApiClient c, string basePath)
    {
        var settings = await c.GetAsync($"{basePath}/settings");
        await c.PutAsync($"{basePath}/seller", new { addressLine1 = "ul. Syntetyczna 1, 00-001 Warszawa", addressLine2 = (string?)null,
            bankAccount = "61109010140000071219812874", version = settings.GetProperty("version").GetInt32() });
        var customer = (await c.PostAsync($"{basePath}/customers", new { name = "Klient DEMO sp. z o.o.", nip = Nip.Synthetic(9101), countryCode = "PL",
            addressLine1 = "ul. Testowa 5, 30-001 Kraków", addressLine2 = (string?)null, email = "klient@example.test", externalRef = "K-1" })).GetProperty("id").GetGuid();
        Assert.Equal("SERIES_PATTERN_AMBIGUOUS", ApiClient.Code(await c.PostAsync($"{basePath}/series",
            new { name = "Zła", pattern = "FV/{SEQ}", resetPolicy = "Monthly", kind = "Vat" }, HttpStatusCode.BadRequest)));
        var series = (await c.PostAsync($"{basePath}/series", new { name = "FV", pattern = "FV/{YYYY}/{MM}/{SEQ:3}", resetPolicy = "Monthly", kind = "Vat" }))
            .GetProperty("id").GetGuid();
        var list = await c.GetAsync($"{basePath}/series");
        Assert.EndsWith("/001", list[0].GetProperty("preview").GetString(), StringComparison.Ordinal);
        return (customer, series);
    }

    internal static object Draft(Guid customer, Guid series, decimal qty, string description = "Usługa księgowa DEMO") => new
    {
        seriesId = series, customerId = customer, issueDate = "2026-12-01", saleDate = "2026-12-01", currency = "PLN",
        lines = new[] { new { description, unit = "usł.", quantity = qty, unitNetPrice = 1000.00m, vatRateCode = "23" } },
        paymentDueDate = "2026-12-15", bankAccount = (string?)null, exemptionBasis = (string?)null, issuanceMode = "Online", issuePlace = (string?)null, annex15Declared = (bool?)null,
    };

    [Fact]
    public async Task Draft_validate_approve_and_submit_fail_closed_without_gateway()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "billing@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var (customer, series) = await MasterDataAsync(c, basePath);

        var id = (await c.PostAsync($"{basePath}/invoices", Draft(customer, series, 1m))).GetProperty("id").GetGuid();
        var inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("Draft", inv.GetProperty("invoice").GetProperty("status").GetString());
        var rv = inv.GetProperty("invoice").GetProperty("rowVersion").GetInt32();

        // Stale row version is rejected; current one validates and allocates the number.
        Assert.Equal("VERSION_CONFLICT", ApiClient.Code(await c.PostAsync($"{basePath}/invoices/{id}/validate", new { rowVersion = rv + 7 }, HttpStatusCode.Conflict)));
        var validation = await c.PostAsync($"{basePath}/invoices/{id}/validate", new { rowVersion = rv });
        Assert.True(validation.GetProperty("valid").GetBoolean());
        var sha = validation.GetProperty("xmlSha256").GetString()!;
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("Validated", inv.GetProperty("invoice").GetProperty("status").GetString());
        Assert.Equal("FV/2026/12/001", inv.GetProperty("invoice").GetProperty("number").GetString());
        Assert.Equal(1230.00m, inv.GetProperty("invoice").GetProperty("grossTotal").GetDecimal());
        rv = inv.GetProperty("invoice").GetProperty("rowVersion").GetInt32();

        // The generated XML is exactly what was hashed.
        var xml = await c.Http.GetByteArrayAsync($"{basePath}/invoices/{id}/xml");
        Assert.Equal(sha, Hashing.Sha256Hex(xml));

        // Approval binds to the exact XML hash.
        Assert.Equal("HASH_MISMATCH", ApiClient.Code(await c.PostAsync($"{basePath}/invoices/{id}/approve", new { xmlSha256 = new string('0', 64), rowVersion = rv }, HttpStatusCode.Conflict)));
        await c.PostAsync($"{basePath}/invoices/{id}/approve", new { xmlSha256 = sha, rowVersion = rv });
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("Approved", inv.GetProperty("invoice").GetProperty("status").GetString());
        Assert.Equal(sha, inv.GetProperty("approval").GetProperty("xmlSha256").GetString());
        rv = inv.GetProperty("invoice").GetProperty("rowVersion").GetInt32();

        // No write connection → precondition failure, nothing queued.
        Assert.Equal("WRITE_CONNECTION_MISSING", ApiClient.Code(await c.PostAsync($"{basePath}/invoices/{id}/submit", new { rowVersion = rv }, HttpStatusCode.PreconditionFailed)));
        // A real (TEST) environment is refused for a demo company; DEMO simulator connection is created active.
        Assert.Equal("ENV_NOT_ALLOWED", ApiClient.Code(await c.PostAsync($"{basePath}/connections",
            new { kind = "KSEF_WRITE", environment = "TEST", displayName = "KSeF TEST", syncFrom = (string?)null }, HttpStatusCode.BadRequest)));
        await c.PostAsync($"{basePath}/connections", new { kind = "KSEF_WRITE", environment = "DEMO", displayName = "Symulator DEMO", syncFrom = (string?)null });
        var conns = await c.GetAsync($"{basePath}/connections");
        Assert.Equal("ACTIVE", conns[0].GetProperty("status").GetString());

        await c.PostAsync($"{basePath}/invoices/{id}/submit", new { rowVersion = rv });
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("Queued", inv.GetProperty("invoice").GetProperty("status").GetString());
        await host.DrainJobsAsync();

        // The gateway is not configured in this host: the attempt fails with a known outcome (nothing reached KSeF), never "Submitted".
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("Failed", inv.GetProperty("invoice").GetProperty("status").GetString());
        var attempt = inv.GetProperty("attempts")[0];
        Assert.True(attempt.GetProperty("outcomeKnown").GetBoolean());
        Assert.Equal(JsonValueKind.Null, inv.GetProperty("invoice").GetProperty("ksefNumber").ValueKind);
        Assert.Equal(JsonValueKind.Null, inv.GetProperty("upoObjectId").ValueKind);
        Assert.Equal("NOT_FOUND", ApiClient.Code(await c.GetAsync($"{basePath}/invoices/{id}/upo", HttpStatusCode.NotFound)));

        // Failed invoice can be edited (new version invalidates nothing already sent) and re-validated with the same number.
        rv = inv.GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        await c.PutAsync($"{basePath}/invoices/{id}", new { invoice = Draft(customer, series, 2m), rowVersion = rv });
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        rv = inv.GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        var v2 = await c.PostAsync($"{basePath}/invoices/{id}/validate", new { rowVersion = rv });
        Assert.NotEqual(sha, v2.GetProperty("xmlSha256").GetString());
        inv = await c.GetAsync($"{basePath}/invoices/{id}");
        Assert.Equal("FV/2026/12/001", inv.GetProperty("invoice").GetProperty("number").GetString());
        Assert.Equal(2460.00m, inv.GetProperty("invoice").GetProperty("grossTotal").GetDecimal());

        // Second invoice gets the next number in the same monthly series.
        var id2 = (await c.PostAsync($"{basePath}/invoices", Draft(customer, series, 1m))).GetProperty("id").GetGuid();
        var rv2 = (await c.GetAsync($"{basePath}/invoices/{id2}")).GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        await c.PostAsync($"{basePath}/invoices/{id2}/validate", new { rowVersion = rv2 });
        Assert.Equal("FV/2026/12/002", (await c.GetAsync($"{basePath}/invoices/{id2}")).GetProperty("invoice").GetProperty("number").GetString());
        var listed = await c.GetAsync($"{basePath}/invoices?size=10");
        Assert.Equal(2, listed.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Invalid_invoice_reports_issues_and_stays_draft()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "billing-invalid@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var (customer, series) = await MasterDataAsync(c, basePath);
        var bad = new
        {
            seriesId = series, customerId = customer, issueDate = "2026-12-01", saleDate = "2026-12-01", currency = "PLN",
            lines = new[] { new { description = "Pozycja ze stawką spoza katalogu", unit = "szt.", quantity = 1m, unitNetPrice = 10m, vatRateCode = "17" } },
        };
        var id = (await c.PostAsync($"{basePath}/invoices", bad)).GetProperty("id").GetGuid();
        var rv = (await c.GetAsync($"{basePath}/invoices/{id}")).GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        var problem = await c.PostAsync($"{basePath}/invoices/{id}/validate", new { rowVersion = rv }, HttpStatusCode.BadRequest);
        Assert.NotEqual(JsonValueKind.Undefined, problem.TryGetProperty("issues", out var issues) ? issues.ValueKind : JsonValueKind.Undefined);
        Assert.True(issues.GetArrayLength() >= 1);
        Assert.Equal("Draft", (await c.GetAsync($"{basePath}/invoices/{id}")).GetProperty("invoice").GetProperty("status").GetString());
    }
}
