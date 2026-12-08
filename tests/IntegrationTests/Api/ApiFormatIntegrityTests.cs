using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>
/// File formats never coerce, truncate or partially apply: chart-of-accounts CSV and order CSV are parsed strictly (UTF-8 only,
/// explicit vocabularies, short rows reported), and an order with any rejected line produces no draft invoice.
/// </summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ApiFormatIntegrityTests(PostgresFixture pg)
{
    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostFileAsync(ApiClient c, string url, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        var f = new ByteArrayContent(bytes);
        f.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(f, "file", "plan.csv");
        using var res = await c.SendAsync(HttpMethod.Post, url, form);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public async Task Chart_csv_is_parsed_strictly_and_stored_as_import()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "chart-csv@example.test");
        var url = $"/api/o/{o}/c/{co}/charts/csv";

        // UTF-8 BOM, CRLF, blank lines and the explicit yes/no vocabulary are accepted.
        var ok = await PostFileAsync(c, url, [0xEF, 0xBB, 0xBF, .. Utf8("konto;nazwa;aktywne\r\n100;Kasa;tak\r\n\r\n201-01;Rozrachunki;nie\r\n402;Usługi obce;\r\n")]);
        Assert.True(ok.Status == HttpStatusCode.OK, ok.Body.ToString());
        var versions = await c.GetAsync($"/api/o/{o}/c/{co}/charts");
        var v = versions.EnumerateArray().Single();
        Assert.Equal("IMPORT_CSV", v.GetProperty("source").GetString());
        Assert.Equal(3, v.GetProperty("accountCount").GetInt32());
        var detail = await c.GetAsync($"/api/o/{o}/c/{co}/charts/{v.GetProperty("id").GetGuid()}");
        var accounts = detail.GetProperty("accounts").EnumerateArray().ToDictionary(a => a.GetProperty("code").GetString()!, a => a.GetProperty("active").GetBoolean());
        Assert.Equal(new Dictionary<string, bool> { ["100"] = true, ["201-01"] = false, ["402"] = true }, accounts);

        // A short row (code column not first) is reported with its line number instead of crashing.
        var shortRow = await PostFileAsync(c, url, Utf8("nazwa;konto\nKasa\n"));
        Assert.Equal(HttpStatusCode.BadRequest, shortRow.Status);
        Assert.Equal("CHART_INVALID", ApiClient.Code(shortRow.Body));
        Assert.Contains("ROW_TOO_SHORT", shortRow.Body.GetProperty("issues").ToString(), StringComparison.Ordinal);

        // Values outside the vocabulary are rejected, never read as "inactive".
        var maybe = await PostFileAsync(c, url, Utf8("konto;nazwa;aktywne\n100;Kasa;True\n101;Bank;może\n"));
        Assert.Equal("CHART_INVALID", ApiClient.Code(maybe.Body));
        Assert.Contains("ACTIVE_VALUE_INVALID", maybe.Body.GetProperty("issues").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"wiersz 2\"", maybe.Body.GetProperty("issues").ToString(), StringComparison.Ordinal); // "True" is accepted case-insensitively

        // Invalid UTF-8 and UTF-16 content are rejected, never decoded with replacement characters.
        var latin2 = await PostFileAsync(c, url, [.. Utf8("konto;nazwa\n100;Ka"), 0xB3, .. Utf8("a\n")]);
        Assert.Equal("CSV_ENCODING_INVALID", ApiClient.Code(latin2.Body));
        var utf16 = await PostFileAsync(c, url, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("konto;nazwa\n100;Kasa\n")]);
        Assert.Equal("CSV_ENCODING_INVALID", ApiClient.Code(utf16.Body));

        // The documented 5 MB limit is the one that applies (not the 2 MiB JSON default).
        var big = new byte[5 * 1024 * 1024 + 1];
        Array.Fill(big, (byte)'1');
        var tooBig = await PostFileAsync(c, url, big);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.Status);
        Assert.Equal("FILE_SIZE_INVALID", ApiClient.Code(tooBig.Body));
        Assert.Single((await c.GetAsync($"/api/o/{o}/c/{co}/charts")).EnumerateArray());
    }

    [Fact]
    public async Task Order_csv_never_creates_partial_or_guessed_drafts()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "orders-csv@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        await ApiBillingTests.MasterDataAsync(c, basePath); // customer with external ref K-1 and an active VAT series

        var csv = new StringBuilder("order_id;customer_ref;issue_date;sale_date;description;unit;quantity;unit_net_price;vat_rate;currency\r\n")
            .Append("Z1;K-1;2026-12-01;2026-12-01;Usługa A;usł.;1;100,00;23;PLN\r\n")
            .Append("Z1;K-1;2026-12-01;2026-12-01;Usługa B;;1;50,00;23;PLN\r\n")                         // no unit: rejected, not "szt."
            .Append("Z2;K-1;2026-12-01;2026-12-01;Usługa C;szt.;2;10.00;23;PLN\r\n")
            .Append("Z2;K-1;2026-12-01;2026-12-02;Usługa D;szt.;1;10.00;23;PLN\r\n")                     // different sale date in one order
            .Append("\r\n")
            .Append("Z3;K-1;2026-12-01;2026-12-01;Usługa E;godz.;3;200;23;PLN\r\n")
            .Append("Z4;K-1;2026-12-01;2026-12-01;Usługa F;jednostka-zbyt-dluga-21;1;1;23;PLN\r\n");    // unit longer than 20
        var importId = await c.UploadAsync($"{basePath}/imports", "ORDERS_CSV", "zamowienia.csv", Utf8(csv.ToString()));
        await host.DrainJobsAsync();

        var imp = (await c.GetAsync($"{basePath}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == importId);
        Assert.Equal("COMPLETED_WITH_REJECTIONS", imp.GetProperty("status").GetString());
        Assert.Equal(6, imp.GetProperty("rowsRead").GetInt64()); // six data rows; the blank line is not counted
        Assert.Equal(1, imp.GetProperty("rowsAccepted").GetInt64());
        var codes = JsonDocument.Parse(imp.GetProperty("rejections").GetString()!).RootElement.EnumerateArray()
            .Select(r => r.GetProperty("code").GetString()!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["ORDER_HAS_REJECTED_LINES", "ORDER_HAS_REJECTED_LINES", "ORDER_HEADER_INCONSISTENT", "UNIT_INVALID", "UNIT_INVALID"], codes);

        var list = await c.GetAsync($"{basePath}/invoices");
        var items = (list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items")).EnumerateArray().ToList();
        var draft = Assert.Single(items);
        Assert.Equal("ORDER_CSV", draft.GetProperty("source").GetString());
        var detail = (await c.GetAsync($"{basePath}/invoices/{draft.GetProperty("id").GetGuid()}")).ToString();
        Assert.Contains("Usługa E", detail, StringComparison.Ordinal); // Z3 only
        Assert.Contains("godz.", detail, StringComparison.Ordinal);
        foreach (var other in new[] { "Usługa A", "Usługa B", "Usługa C", "Usługa D", "Usługa F" }) Assert.DoesNotContain(other, detail, StringComparison.Ordinal);

        // A file that is not valid UTF-8 fails as a whole and creates nothing.
        var bad = await c.UploadAsync($"{basePath}/imports", "ORDERS_CSV", "zle.csv",
            [.. Utf8("order_id;customer_ref;issue_date;sale_date;description;unit;quantity;unit_net_price;vat_rate;currency\nZ9;K-1;2026-12-01;2026-12-01;Us"), 0xB3, .. Utf8("uga;szt.;1;1;23;PLN\n")]);
        await host.DrainJobsAsync();
        var failed = (await c.GetAsync($"{basePath}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == bad);
        Assert.Equal("FAILED", failed.GetProperty("status").GetString());
        Assert.Equal("CSV_ENCODING_INVALID", failed.GetProperty("errorCode").GetString());
        list = await c.GetAsync($"{basePath}/invoices");
        Assert.Single((list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items")).EnumerateArray());
    }
}
