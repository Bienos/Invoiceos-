using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InvoiceOS.Domain.Common;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>
/// Import pipeline correctness through the real HTTP API, real PostgreSQL (runtime roles + RLS) and the real job runner:
/// failure atomicity, rejection counts, validated manifest/encoding errors, amount scale, multi-statement camt.053 and end-to-end
/// references. Synthetic DEMO data only.
/// </summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ImportCorrectnessTests(PostgresFixture pg)
{
    private const string ErpHeader = "id;nr;waluta;brutto;data;status";

    internal static JsonObject ErpManifest(byte[] csv, long count) => new()
    {
        ["format"] = "invoiceos.erp-neutral/1",
        ["sourceSystem"] = "demo-erp",
        ["periodFrom"] = "2026-11-01",
        ["periodTo"] = "2026-11-30",
        ["direction"] = "incoming",
        ["postingStates"] = new JsonArray("buffer", "posted"),
        ["completeness"] = "complete",
        ["recordCount"] = count,
        ["file"] = new JsonObject { ["sha256"] = Hashing.Sha256Hex(csv), ["encoding"] = "utf-8", ["delimiter"] = ";", ["decimalSeparator"] = "," },
        ["columns"] = new JsonObject { ["externalId"] = "id", ["invoiceNumber"] = "nr", ["currency"] = "waluta", ["grossTotal"] = "brutto", ["issueDate"] = "data", ["postingState"] = "status" },
        ["valueMaps"] = new JsonObject { ["postingState"] = new JsonObject { ["B"] = "buffer", ["Z"] = "posted" } },
    };

    internal static byte[] Json(JsonObject o) => Encoding.UTF8.GetBytes(o.ToJsonString());

    private static async Task<JsonElement> ImportAsync(ApiClient c, string basePath, Guid id) =>
        (await c.GetAsync($"{basePath}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);

    private Task<(string Status, int Attempts)> JobAsync(Guid importId) =>
        pg.AdminScalarAsync<string>("SELECT status || ':' || attempts FROM app.jobs WHERE idempotency_key = @k", new { k = importId.ToString() })
            .ContinueWith(t => (t.Result.Split(':')[0], int.Parse(t.Result.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture)), TaskScheduler.Default);

    [Fact]
    public async Task Bulk_import_over_the_monthly_document_cap_is_refused_as_a_whole_and_usage_is_unchanged()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "doc-cap@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var sub = await c.GetAsync($"/api/o/{o}/subscription");
        var cap = sub.GetProperty("documentImportCap").GetInt64();
        Assert.Equal(sub.GetProperty("includedDocuments").GetInt64() * 120 / 100, cap); // default tolerance 20 %
        var month = DateTime.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        await pg.AdminExecAsync("""
            INSERT INTO app.usage_monthly (tenant_id, month, documents_ingested, invoices_issued, recon_runs, active_companies)
            VALUES (@o, @month, @used, 0, 0, 1)
            ON CONFLICT (tenant_id, month) DO UPDATE SET documents_ingested = excluded.documents_ingested
            """, new { o, month, used = cap - 3 });
        Task<long> UsedAsync() => pg.AdminScalarAsync<long>("SELECT documents_ingested FROM app.usage_monthly WHERE tenant_id = @o AND month = @month", new { o, month });
        Task<long> DocsAsync() => pg.AdminScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @co", new { co });
        static byte[] Csv(string prefix, int n)
        {
            var sb = new StringBuilder(ErpHeader).Append('\n');
            for (var i = 1; i <= n; i++) sb.Append(prefix).Append(i).Append(";FV/").Append(prefix).Append(i).Append(";PLN;10,00;2026-11-05;Z\n");
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        // 5 new documents with room for 3: the whole import fails, nothing is visible downstream, usage unchanged.
        var tooMany = Csv("A", 5);
        var refused = await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", tooMany, Json(ErpManifest(tooMany, 5)));
        await host.DrainJobsAsync();
        var imp = await ImportAsync(c, basePath, refused);
        Assert.Equal("FAILED", imp.GetProperty("status").GetString());
        Assert.Equal("PLAN_DOCUMENT_LIMIT", imp.GetProperty("errorCode").GetString());
        Assert.Equal(0, await DocsAsync());
        Assert.Equal(0, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.source_snapshots WHERE company_id = @co AND source = 'ERP'", new { co }));
        Assert.Equal(cap - 3, await UsedAsync());

        // Exactly 3: fits, lands on the cap.
        var three = Csv("B", 3);
        var ok = await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", three, Json(ErpManifest(three, 3)));
        await host.DrainJobsAsync();
        Assert.Equal("COMPLETED", (await ImportAsync(c, basePath, ok)).GetProperty("status").GetString());
        Assert.Equal(3, await DocsAsync());
        Assert.Equal(cap, await UsedAsync());

        // At the cap the API refuses the next bulk upload up front (402) and says so; the subscription shows the level.
        var one = Csv("C", 1);
        using (var res = await c.UploadResponseAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", one, Json(ErpManifest(one, 1))))
        {
            Assert.Equal(System.Net.HttpStatusCode.PaymentRequired, res.StatusCode);
            Assert.Equal("PLAN_DOCUMENT_LIMIT", ApiClient.Code(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement));
        }
        sub = await c.GetAsync($"/api/o/{o}/subscription");
        Assert.Equal("IMPORTS_BLOCKED", sub.GetProperty("documentVolumeLevel").GetString());
        // Bank statements are not documents and stay available.
        await c.UploadAsync($"{basePath}/imports", "BANK_CSV", "wyciag.csv", Encoding.UTF8.GetBytes("x"));
    }

    [Fact]
    public async Task Erp_import_failing_mid_file_leaves_no_records_visible_downstream()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "erp-atomic@example.test");
        var basePath = $"/api/o/{o}/c/{co}";

        // 1500 valid rows (more than one 1000-row insert batch), then a record with an unterminated quote.
        var sb = new StringBuilder(ErpHeader).Append('\n');
        for (var i = 1; i <= 1500; i++) sb.Append('E').Append(i).Append(";FV/").Append(i).Append(";PLN;10,00;2026-11-05;Z\n");
        sb.Append("E1501;\"FV/1501;PLN;10,00;2026-11-05;Z\n");
        var csv = Encoding.UTF8.GetBytes(sb.ToString());
        var id = await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", csv, Json(ErpManifest(csv, 1501)));
        await host.DrainJobsAsync();

        var imp = await ImportAsync(c, basePath, id);
        Assert.Equal("FAILED", imp.GetProperty("status").GetString());
        Assert.Equal("CSV_UNTERMINATED_QUOTE", imp.GetProperty("errorCode").GetString());
        Assert.Equal(JsonValueKind.Null, imp.GetProperty("snapshotId").ValueKind);
        Assert.Equal(("SUCCEEDED", 1), await JobAsync(id)); // validated failure: no retry

        // Nothing from the failed import is visible to documents, snapshots, reconciliation, month-end or exports.
        Assert.Equal(0, (await c.GetAsync($"{basePath}/documents?source=ERP")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await c.GetAsync($"{basePath}/snapshots?source=ERP")).GetArrayLength());
        Assert.Equal(0L, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @co", new { co }));
        Assert.Equal(0L, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.source_snapshots WHERE company_id = @co", new { co }));
        var readiness = await c.GetAsync($"{basePath}/month-end/2026-11");
        var erpCheck = readiness.GetProperty("checks").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "ERP_COVERAGE");
        Assert.Equal("UNKNOWN", erpCheck.GetProperty("status").GetString());
        await c.PostAsync($"{basePath}/recon-runs", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" });
        await host.DrainJobsAsync();
        var run = (await c.GetAsync($"{basePath}/recon-runs"))[0];
        Assert.Equal("UNKNOWN", run.GetProperty("erpCoverage").GetString());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("erpSnapshotId").ValueKind);
    }

    [Fact]
    public async Task Erp_rows_rejected_counts_every_rejected_row_while_details_are_capped()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "erp-rejections@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var sb = new StringBuilder(ErpHeader).Append('\n');
        for (var i = 1; i <= 1003; i++) sb.Append('R').Append(i).Append(";FV/").Append(i).Append(";P1N;10,00;2026-11-05;Z\n");
        sb.Append("OK1;FV/OK;PLN;10,00;2026-11-05;Z\n");
        var csv = Encoding.UTF8.GetBytes(sb.ToString());
        var id = await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", csv, Json(ErpManifest(csv, 1004)));
        await host.DrainJobsAsync();

        var imp = await ImportAsync(c, basePath, id);
        Assert.Equal("COMPLETED_WITH_REJECTIONS", imp.GetProperty("status").GetString());
        Assert.Equal(1004, imp.GetProperty("rowsRead").GetInt64());
        Assert.Equal(1, imp.GetProperty("rowsAccepted").GetInt64());
        Assert.Equal(1003, imp.GetProperty("rowsRejected").GetInt64());
        Assert.Equal(1000, JsonDocument.Parse(imp.GetProperty("rejections").GetString()!).RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Erp_manifest_nulls_fail_validated_and_a_bom_is_accepted()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "erp-manifest@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var csv = Encoding.UTF8.GetBytes(ErpHeader + "\nE1;FV/1;PLN;10,00;2026-11-05;Z\n");

        var failed = new List<Guid>();
        foreach (var field in new[] { "file", "sourceSystem", "valueMaps", "columns" })
        {
            var m = ErpManifest(csv, 1);
            m[field] = null;
            failed.Add(await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", csv, Json(m)));
        }
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Json(ErpManifest(csv, 1))).ToArray();
        var ok = await c.UploadAsync($"{basePath}/imports", "ERP_NEUTRAL", "erp.csv", csv, bom);
        await host.DrainJobsAsync();

        foreach (var id in failed)
        {
            var imp = await ImportAsync(c, basePath, id);
            Assert.Equal("FAILED", imp.GetProperty("status").GetString());
            Assert.Equal("MANIFEST_INVALID", imp.GetProperty("errorCode").GetString());
            Assert.Equal(("SUCCEEDED", 1), await JobAsync(id));
        }
        Assert.Equal("COMPLETED", (await ImportAsync(c, basePath, ok)).GetProperty("status").GetString());
        Assert.Equal("COMPLETE", (await c.GetAsync($"{basePath}/snapshots?source=ERP"))[0].GetProperty("coverageStatus").GetString());
    }

    [Fact]
    public async Task Bank_csv_with_invalid_utf8_fails_validated_without_retry()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "bank-utf8@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var csv = Encoding.UTF8.GetBytes("externalRef;bookingDate;amount;currency;counterpartyName;remittance\nT1;2026-11-04;1,00;PLN;DEMO;")
            .Concat(new byte[] { 0xFF, 0xFE, 0x0A }).ToArray();
        var id = await c.UploadAsync($"{basePath}/imports", "BANK_CSV", "wyciag.csv", csv);
        await host.DrainJobsAsync();
        var imp = await ImportAsync(c, basePath, id);
        Assert.Equal("FAILED", imp.GetProperty("status").GetString());
        Assert.Equal("CSV_ENCODING_INVALID", imp.GetProperty("errorCode").GetString());
        Assert.Equal(("SUCCEEDED", 1), await JobAsync(id));
        Assert.Equal(0L, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.bank_transactions WHERE company_id = @co", new { co }));
    }

    [Fact]
    public async Task Manual_xml_amount_with_more_than_two_decimals_is_rejected_not_rounded()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(c, "xml-scale@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var xml = Encoding.UTF8.GetString(ApiWorkflowTests.IncomingInvoiceXml(nip, Nip.Synthetic(8811), "FV/SCALE/1", 100m, new DateOnly(2026, 11, 5)));
        Assert.Contains("<P_15>123.00</P_15>", xml, StringComparison.Ordinal);
        var id = await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv.xml", Encoding.UTF8.GetBytes(xml.Replace("<P_15>123.00</P_15>", "<P_15>123.456</P_15>", StringComparison.Ordinal)));
        await host.DrainJobsAsync();
        var imp = await ImportAsync(c, basePath, id);
        Assert.Equal("COMPLETED_WITH_REJECTIONS", imp.GetProperty("status").GetString());
        Assert.Equal(0, imp.GetProperty("rowsAccepted").GetInt64());
        var rejection = JsonDocument.Parse(imp.GetProperty("rejections").GetString()!).RootElement[0];
        Assert.Equal("AMOUNT_SCALE_EXCEEDED", rejection.GetProperty("code").GetString());
        Assert.Equal(0L, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @co", new { co }));
    }

    private static string Camt(params string[] statements) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Document xmlns=\"urn:iso:std:iso:20022:tech:xsd:camt.053.001.02\"><BkToCstmrStmt>" +
        "<GrpHdr><MsgId>DEMO</MsgId></GrpHdr>" + string.Concat(statements) + "</BkToCstmrStmt></Document>";

    private static string Stmt(string iban, params string[] entries) =>
        $"<Stmt><Id>S-{iban[^4..]}</Id><Acct><Id><IBAN>{iban}</IBAN></Id></Acct>{string.Concat(entries)}</Stmt>";

    private static string Entry(string amount, string cdi, string? reference, string? endToEnd, string? ustrd) =>
        $"<Ntry><Amt Ccy=\"PLN\">{amount}</Amt><CdtDbtInd>{cdi}</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>2026-11-10</Dt></BookgDt>" +
        (reference is null ? "" : $"<AcctSvcrRef>{reference}</AcctSvcrRef>") +
        "<NtryDtls><TxDtls>" + (endToEnd is null ? "" : $"<Refs><EndToEndId>{endToEnd}</EndToEndId></Refs>") +
        (ustrd is null ? "" : $"<RmtInf><Ustrd>{ustrd}</Ustrd></RmtInf>") + "</TxDtls></NtryDtls></Ntry>";

    [Fact]
    public async Task Camt_statements_keep_their_own_account_and_end_to_end_ids_are_stored_and_matched()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(c, "camt-multi@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        await c.UploadAsync($"{basePath}/imports", "MANUAL_XML", "fv.xml", ApiWorkflowTests.IncomingInvoiceXml(nip, Nip.Synthetic(8812), "FV/E2E/1", 100m, new DateOnly(2026, 11, 2)));
        await host.DrainJobsAsync();

        const string ibanA = "PL10000000000000000000000001";
        const string ibanB = "PL20000000000000000000000002";
        var feeA = Entry("5.00", "DBIT", null, "NOTPROVIDED", "Oplata za prowadzenie rachunku");
        var feeB = Entry("7.00", "DBIT", null, null, "Oplata za karte");
        var camt = Camt(
            Stmt(ibanA, Entry("123.00", "DBIT", "BANK-REF-A1", "FV/E2E/1", null)), // the only invoice reference is the end-to-end id
            Stmt(ibanB, feeA, feeB));
        var first = await c.UploadAsync($"{basePath}/imports", "BANK_CAMT053", "camt.xml", Encoding.UTF8.GetBytes(camt));
        await host.DrainJobsAsync();
        var imp = await ImportAsync(c, basePath, first);
        Assert.Equal("COMPLETED", imp.GetProperty("status").GetString());
        Assert.Equal(3, imp.GetProperty("rowsAccepted").GetInt64());

        var statements = (await c.GetAsync($"{basePath}/bank/statements")).EnumerateArray().ToList();
        Assert.Equal(2, statements.Count);
        Assert.Equal([BankMask(ibanA), BankMask(ibanB)], statements.Select(s => s.GetProperty("accountIbanMasked").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(1, statements.Single(s => s.GetProperty("accountIbanMasked").GetString() == BankMask(ibanA)).GetProperty("transactionCount").GetInt32());
        Assert.Equal(2, statements.Single(s => s.GetProperty("accountIbanMasked").GetString() == BankMask(ibanB)).GetProperty("transactionCount").GetInt32());
        // Each transaction belongs to the statement of its own account.
        Assert.Equal(2L, await pg.AdminScalarAsync<long>("""
            SELECT count(DISTINCT s.account_iban_masked) FROM app.bank_transactions t
            JOIN app.bank_statements s ON s.tenant_id = t.tenant_id AND s.company_id = t.company_id AND s.id = t.statement_id WHERE t.company_id = @co
            """, new { co }));

        var txs = (await c.GetAsync($"{basePath}/bank/transactions")).GetProperty("items").EnumerateArray().ToList();
        var paid = txs.Single(t => t.GetProperty("amount").GetDecimal() == -123.00m);
        Assert.Equal("PROPOSED", paid.GetProperty("matchStatus").GetString());
        Assert.Equal("REFERENCE_FULL", paid.GetProperty("matchReason").GetString());
        Assert.Equal("{FV/E2E/1}", await pg.AdminScalarAsync<string>(
            "SELECT end_to_end_ids::text FROM app.bank_transactions WHERE company_id = @co AND amount = -123.00", new { co }));
        Assert.Equal("{}", await pg.AdminScalarAsync<string>(
            "SELECT end_to_end_ids::text FROM app.bank_transactions WHERE company_id = @co AND amount = -5.00", new { co }));

        // Re-import of the same entries in another order (and in another file) is deduplicated: the surrogate key is content-based.
        var again = await c.UploadAsync($"{basePath}/imports", "BANK_CAMT053", "camt-2.xml", Encoding.UTF8.GetBytes(Camt(Stmt(ibanB, feeB, feeA))));
        await host.DrainJobsAsync();
        var imp2 = await ImportAsync(c, basePath, again);
        Assert.Equal(0, imp2.GetProperty("rowsAccepted").GetInt64());
        Assert.Equal(3L, await pg.AdminScalarAsync<long>("SELECT count(*) FROM app.bank_transactions WHERE company_id = @co", new { co }));
    }

    private static string BankMask(string iban) => iban[..2] + new string('•', iban.Length - 6) + iban[^4..];
}
