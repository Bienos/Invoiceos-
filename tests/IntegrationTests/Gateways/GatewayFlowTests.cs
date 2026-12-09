using System.Net;
using System.Text;
using System.Text.Json;
using InvoiceOS.IntegrationTests.Api;
using InvoiceOS.IntegrationTests.Support;
using InvoiceOS.KsefContracts;
using InvoiceOS.KsefGateway;
using Xunit;

namespace InvoiceOS.IntegrationTests.Gateways;

/// <summary>
/// End-to-end issuance and synchronisation through the real API, worker job runner and both gateway applications over HTTP with HMAC,
/// against the InvoiceOS DEMO simulator (synthetic, labelled data; never an MF environment). Covers acceptance with UPO, unknown outcomes
/// resolved by hash, proved absence, rejection, duplicate delivery, and the gateway's own authorization checks.
/// </summary>
[Collection(JobRunnerCollection.Name)]
public sealed class GatewayFlowTests(PostgresFixture pg)
{
    private sealed record Ctx(ApiHost Host, ApiClient Client, GatewayHosts Gateways, Guid Office, Guid Company, string Nip, string BasePath) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Host.Dispose();
            await Gateways.DisposeAsync();
        }
    }

    private async Task<Ctx> StartAsync(string email)
    {
        var gw = await GatewayHosts.StartAsync(pg);
        var host = new ApiHost(pg, GatewayHosts.ApiSettings(), gw.Route);
        var c = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(c, email);
        return new Ctx(host, c, gw, o, co, nip, $"/api/o/{o}/c/{co}");
    }

    /// <summary>Creates, validates and approves an invoice; returns its id and current row version.</summary>
    private static async Task<(Guid Id, int RowVersion, string Sha)> ApprovedInvoiceAsync(Ctx x, string description)
    {
        var (customer, series) = await ApiBillingTests.MasterDataAsync(x.Client, x.BasePath);
        var id = (await x.Client.PostAsync($"{x.BasePath}/invoices", ApiBillingTests.Draft(customer, series, 1m, description))).GetProperty("id").GetGuid();
        var rv = (await x.Client.GetAsync($"{x.BasePath}/invoices/{id}")).GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        var sha = (await x.Client.PostAsync($"{x.BasePath}/invoices/{id}/validate", new { rowVersion = rv })).GetProperty("xmlSha256").GetString()!;
        rv = (await x.Client.GetAsync($"{x.BasePath}/invoices/{id}")).GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        await x.Client.PostAsync($"{x.BasePath}/invoices/{id}/approve", new { xmlSha256 = sha, rowVersion = rv });
        rv = (await x.Client.GetAsync($"{x.BasePath}/invoices/{id}")).GetProperty("invoice").GetProperty("rowVersion").GetInt32();
        return (id, rv, sha);
    }

    private static async Task<Guid> DemoConnectionAsync(Ctx x, string kind) =>
        (await x.Client.PostAsync($"{x.BasePath}/connections", new { kind, environment = "DEMO", displayName = "Symulator DEMO " + kind, syncFrom = (string?)null }))
        .GetProperty("id").GetGuid();

    private async Task SubmitAndDrainAsync(Ctx x, Guid id, int rv)
    {
        await x.Client.PostAsync($"{x.BasePath}/invoices/{id}/submit", new { rowVersion = rv });
        await x.Host.DrainJobsAsync();
    }

    /// <summary>Makes scheduled follow-up jobs (reconciliation back-off) of this company due now, then runs them.</summary>
    private async Task RunDueFollowUpsAsync(Ctx x)
    {
        await pg.AdminExecAsync("UPDATE app.jobs SET run_after = now() WHERE company_id = @c AND status = 'QUEUED'", new { c = x.Company });
        await x.Host.DrainJobsAsync();
    }

    private static async Task<JsonElement> InvoiceAsync(Ctx x, Guid id) => await x.Client.GetAsync($"{x.BasePath}/invoices/{id}");
    private static string Status(JsonElement inv) => inv.GetProperty("invoice").GetProperty("status").GetString()!;

    private Task<long> SimulatorInvoicesAsync(Ctx x) =>
        pg.AdminScalarAsync<long>("SELECT count(*) FROM sim.invoices WHERE company_id = @c AND direction = 'OUTGOING'", new { c = x.Company });

    [Fact]
    public async Task Demo_invoice_is_sent_once_accepted_and_gets_number_and_upo()
    {
        await using var x = await StartAsync("gw-accept@example.test");
        var (id, rv, sha) = await ApprovedInvoiceAsync(x, "Usługa księgowa DEMO");
        await DemoConnectionAsync(x, "KSEF_WRITE");
        x.Gateways.DuplicateSubmitDelivery = true; // the same signed request arrives twice

        await SubmitAndDrainAsync(x, id, rv);
        var inv = await InvoiceAsync(x, id);
        Assert.Equal("Submitted", Status(inv));
        var attempt = inv.GetProperty("attempts")[0];
        Assert.StartsWith("DEMO-EL-", attempt.GetProperty("elementReference").GetString(), StringComparison.Ordinal);

        // Duplicate delivery: both responses describe the same single transmission; the simulator registered one invoice.
        var responses = x.Gateways.SubmitResponses.ToArray();
        Assert.Equal(2, responses.Length);
        Assert.All(responses, r => Assert.Equal(200, r.Status));
        var first = JsonDocument.Parse(responses[0].Body).RootElement;
        var second = JsonDocument.Parse(responses[1].Body).RootElement;
        Assert.Equal(first.GetProperty("elementReference").GetString(), second.GetProperty("elementReference").GetString());
        Assert.Equal(1, await SimulatorInvoicesAsync(x));

        await RunDueFollowUpsAsync(x);
        inv = await InvoiceAsync(x, id);
        Assert.Equal("Accepted", Status(inv));
        var ksef = inv.GetProperty("invoice").GetProperty("ksefNumber").GetString()!;
        Assert.StartsWith($"DEMO-{x.Nip}-", ksef, StringComparison.Ordinal);
        attempt = inv.GetProperty("attempts")[0];
        Assert.Equal("Accepted", attempt.GetProperty("state").GetString());
        Assert.True(attempt.GetProperty("outcomeKnown").GetBoolean());
        Assert.Equal(200, attempt.GetProperty("statusCode").GetInt32());

        // The confirmation is stored and is visibly a DEMO document, not an MF UPO.
        var upo = Encoding.UTF8.GetString(await x.Client.Http.GetByteArrayAsync($"{x.BasePath}/invoices/{id}/upo"));
        Assert.Contains("urn:invoiceos:demo:potwierdzenie:1", upo, StringComparison.Ordinal);
        Assert.Contains(ksef, upo, StringComparison.Ordinal);

        // The registered content is exactly the approved XML.
        Assert.Equal(sha, await pg.AdminScalarAsync<string>("SELECT sha256_hex FROM sim.invoices WHERE company_id = @c", new { c = x.Company }));
    }

    [Fact]
    public async Task Upo_not_yet_available_at_acceptance_is_fetched_later_without_touching_the_invoice()
    {
        await using var x = await StartAsync("gw-upo-late@example.test");
        var (id, rv, _) = await ApprovedInvoiceAsync(x, "Usługa DEMO [DEMO-FAULT:UPO_LATE]");
        await DemoConnectionAsync(x, "KSEF_WRITE");
        await SubmitAndDrainAsync(x, id, rv);

        await RunDueFollowUpsAsync(x); // reconciliation: accepted, confirmation not downloadable yet
        var inv = await InvoiceAsync(x, id);
        Assert.Equal("Accepted", Status(inv));
        var ksef = inv.GetProperty("invoice").GetProperty("ksefNumber").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, (await x.Client.Http.GetAsync($"{x.BasePath}/invoices/{id}/upo")).StatusCode);

        await RunDueFollowUpsAsync(x); // still not available: the fetch reschedules itself, the invoice is unchanged
        Assert.Equal(HttpStatusCode.NotFound, (await x.Client.Http.GetAsync($"{x.BasePath}/invoices/{id}/upo")).StatusCode);
        Assert.Equal(1, await pg.AdminScalarAsync<long>(
            "SELECT count(*) FROM app.jobs WHERE company_id = @c AND kind = 'ksef.fetch_upo' AND status = 'QUEUED'", new { c = x.Company }));

        // The simulator makes the confirmation available (as if the delay had passed); the next round stores it.
        await pg.AdminExecAsync("UPDATE sim.invoices SET ready_at = ready_at - interval '3 minutes' WHERE company_id = @c", new { c = x.Company });
        await RunDueFollowUpsAsync(x);
        inv = await InvoiceAsync(x, id);
        Assert.Equal("Accepted", Status(inv));
        Assert.Equal(ksef, inv.GetProperty("invoice").GetProperty("ksefNumber").GetString());
        var upo = Encoding.UTF8.GetString(await x.Client.Http.GetByteArrayAsync($"{x.BasePath}/invoices/{id}/upo"));
        Assert.Contains(ksef, upo, StringComparison.Ordinal);
        Assert.Equal(1, await pg.AdminScalarAsync<long>(
            "SELECT count(*) FROM app.audit_log WHERE company_id = @c AND action = 'invoice.upo_received'", new { c = x.Company }));
        Assert.Equal(0, await pg.AdminScalarAsync<long>(
            "SELECT count(*) FROM app.jobs WHERE company_id = @c AND kind = 'ksef.fetch_upo' AND status = 'QUEUED'", new { c = x.Company }));
        Assert.Equal(1, await SimulatorInvoicesAsync(x)); // nothing was resent
    }

    [Fact]
    public async Task Lost_response_is_an_unknown_outcome_resolved_by_hash_lookup_without_resending()
    {
        await using var x = await StartAsync("gw-unknown@example.test");
        var (id, rv, _) = await ApprovedInvoiceAsync(x, "Usługa DEMO [DEMO-FAULT:UNKNOWN]");
        await DemoConnectionAsync(x, "KSEF_WRITE");
        x.Gateways.DuplicateSubmitDelivery = true;

        await SubmitAndDrainAsync(x, id, rv);
        var inv = await InvoiceAsync(x, id);
        Assert.Equal("SubmittedUnknown", Status(inv));
        Assert.False(inv.GetProperty("attempts")[0].GetProperty("outcomeKnown").GetBoolean());
        // Both deliveries report an unknown outcome; the replay did not register a second invoice.
        Assert.All(x.Gateways.SubmitResponses, r => Assert.Equal(502, r.Status));
        Assert.All(x.Gateways.SubmitResponses, r => Assert.Contains("KSEF_OUTCOME_UNKNOWN", r.Body, StringComparison.Ordinal));
        Assert.Equal(1, await SimulatorInvoicesAsync(x));

        await RunDueFollowUpsAsync(x);
        inv = await InvoiceAsync(x, id);
        Assert.Equal("Accepted", Status(inv));
        var attempt = inv.GetProperty("attempts")[0];
        Assert.Equal("FOUND_BY_HASH", attempt.GetProperty("reconciliationNote").GetString());
        Assert.StartsWith("DEMO-", inv.GetProperty("invoice").GetProperty("ksefNumber").GetString(), StringComparison.Ordinal);
        Assert.Single(inv.GetProperty("attempts").EnumerateArray());
        Assert.Equal(1, await SimulatorInvoicesAsync(x));
    }

    [Fact]
    public async Task Request_lost_before_registration_is_proved_absent_and_returns_to_approved()
    {
        await using var x = await StartAsync("gw-lost@example.test");
        var (id, rv, _) = await ApprovedInvoiceAsync(x, "Usługa DEMO [DEMO-FAULT:LOST]");
        await DemoConnectionAsync(x, "KSEF_WRITE");

        await SubmitAndDrainAsync(x, id, rv);
        Assert.Equal("SubmittedUnknown", Status(await InvoiceAsync(x, id)));
        Assert.Equal(0, await SimulatorInvoicesAsync(x));

        await RunDueFollowUpsAsync(x);
        var inv = await InvoiceAsync(x, id);
        // Absence proved (policy delay 0 in this test): the invoice may be resent by a person; nothing was resent automatically.
        Assert.Equal("Approved", Status(inv));
        var attempt = inv.GetProperty("attempts")[0];
        Assert.Equal("ProvedAbsent", attempt.GetProperty("state").GetString());
        Assert.StartsWith("NOT_FOUND_BY_HASH:", attempt.GetProperty("reconciliationNote").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, inv.GetProperty("invoice").GetProperty("ksefNumber").ValueKind);
        Assert.Equal(0, await SimulatorInvoicesAsync(x));
    }

    [Fact]
    public async Task Semantic_rejection_is_recorded_with_the_ksef_status()
    {
        await using var x = await StartAsync("gw-reject@example.test");
        var (id, rv, _) = await ApprovedInvoiceAsync(x, "Usługa DEMO [DEMO-FAULT:REJECT]");
        await DemoConnectionAsync(x, "KSEF_WRITE");

        await SubmitAndDrainAsync(x, id, rv);
        Assert.Equal("Submitted", Status(await InvoiceAsync(x, id)));
        await RunDueFollowUpsAsync(x);
        var inv = await InvoiceAsync(x, id);
        Assert.Equal("Rejected", Status(inv));
        var attempt = inv.GetProperty("attempts")[0];
        Assert.Equal("Rejected", attempt.GetProperty("state").GetString());
        Assert.Equal(450, attempt.GetProperty("statusCode").GetInt32());
        Assert.StartsWith("[DEMO]", attempt.GetProperty("statusDescription").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, inv.GetProperty("invoice").GetProperty("ksefNumber").ValueKind);
    }

    [Fact]
    public async Task Kill_switch_stops_queued_submission_before_it_reaches_the_gateway()
    {
        await using var x = await StartAsync("gw-kill@example.test");
        var (id, rv, _) = await ApprovedInvoiceAsync(x, "Usługa księgowa DEMO");
        await DemoConnectionAsync(x, "KSEF_WRITE");
        await x.Client.PostAsync($"{x.BasePath}/invoices/{id}/submit", new { rowVersion = rv });
        await x.Client.PostAsync($"/api/o/{x.Office}/kill-switch", new { on = true, reason = "Test wyłącznika" });

        await x.Host.DrainJobsAsync();
        Assert.Empty(x.Gateways.SubmitResponses);
        Assert.Equal(0, await SimulatorInvoicesAsync(x));
        Assert.NotEqual("Submitted", Status(await InvoiceAsync(x, id)));
    }

    [Fact]
    public async Task Demo_sync_imports_seeded_incoming_invoices_with_complete_coverage()
    {
        await using var x = await StartAsync("gw-sync@example.test");
        var conn = await DemoConnectionAsync(x, "KSEF_READ");
        await x.Client.PostAsync($"{x.BasePath}/connections/{conn}/sync");
        await x.Host.DrainJobsAsync();

        var status = await x.Client.GetAsync($"{x.BasePath}/sync-status");
        var runs = status.GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal("PERSISTED", r.GetProperty("status").GetString()));
        var incoming = runs.Single(r => r.GetProperty("subjectType").GetString() == "Subject2");
        Assert.Equal(8, incoming.GetProperty("invoiceCount").GetInt32());
        Assert.False(incoming.GetProperty("isTruncated").GetBoolean());
        Assert.All(status.GetProperty("cursors").EnumerateArray(), cur => Assert.NotEqual(JsonValueKind.Null, cur.GetProperty("completeUpTo").ValueKind));

        var docs = (await x.Client.GetAsync($"{x.BasePath}/documents?size=50")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(8, docs.Count);
        Assert.All(docs, d =>
        {
            Assert.Equal("KSEF", d.GetProperty("source").GetString());
            Assert.True(d.GetProperty("isDemo").GetBoolean());
            Assert.StartsWith("DEMO-", d.GetProperty("ksefNumber").GetString(), StringComparison.Ordinal);
            Assert.Equal(x.Nip, d.GetProperty("buyerNip").GetString());
        });
        var coverage = await pg.AdminScalarAsync<string>(
            "SELECT string_agg(DISTINCT coverage_status, ',') FROM app.source_snapshots WHERE company_id = @c AND source = 'KSEF'", new { c = x.Company });
        Assert.Equal("COMPLETE", coverage);
    }

    [Fact]
    public async Task Gateways_authenticate_every_request_and_recheck_authorization_themselves()
    {
        await using var x = await StartAsync("gw-security@example.test");
        var conn = await DemoConnectionAsync(x, "KSEF_WRITE");
        var (id, rv, sha) = await ApprovedInvoiceAsync(x, "Usługa księgowa DEMO");
        using var http = x.Gateways.DirectClient(GatewayKind.Write);
        var epoch = (await x.Client.GetAsync($"{x.BasePath}/connections"))[0].GetProperty("revocationEpoch").GetInt32();
        var c = new ConnectionRef(x.Office, x.Company, conn, epoch);
        var lookup = new LookupByHashRequest(c, sha, DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(1), x.Nip);

        // Health is public; internal routes are not.
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(GatewayRoutes.Health)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.GetAsync(GatewayRoutes.LookupByHash)).StatusCode);
        using (var unsigned = await http.PostAsync(GatewayRoutes.LookupByHash, new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
            Assert.Equal("GATEWAY_AUTH_FAILED", (await GatewayHosts.ErrorAsync(unsigned)).Code);
        }
        // Wrong secret (e.g. the read gateway's), stale signature, and a signature for another path are all rejected.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup, GatewayHosts.ReadSecret)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup, GatewayHosts.WriteSecret, DateTimeOffset.UtcNow.AddMinutes(-5))).StatusCode);
        using (var read = x.Gateways.DirectClient(GatewayKind.Read))
            Assert.Equal(HttpStatusCode.Unauthorized, (await GatewayHosts.SignedPostAsync(read, GatewayRoutes.Exports,
                new StartExportRequest(c, "Subject2", DateTimeOffset.UtcNow.AddDays(-1), null, true), GatewayHosts.WriteSecret)).StatusCode);

        // Correctly signed lookup works; a stale connection epoch is refused.
        using (var ok = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup, GatewayHosts.WriteSecret))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup with { Connection = c with { Epoch = epoch - 1 } }, GatewayHosts.WriteSecret))
            Assert.Equal("CONNECTION_EPOCH_CHANGED", (await GatewayHosts.ErrorAsync(res)).Code);

        // A caller holding the HMAC secret still cannot send: the gateway checks the attempt, fence, hash and approval in the database.
        var xml = await x.Client.Http.GetByteArrayAsync($"{x.BasePath}/invoices/{id}/xml");
        var forged = new SubmitInvoiceRequest(c, id, Guid.CreateVersion7(), 1, Convert.ToBase64String(xml), sha, false, "forged");
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.Submit, forged, GatewayHosts.WriteSecret))
        {
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Equal("ATTEMPT_NOT_SUBMITTING", (await GatewayHosts.ErrorAsync(res)).Code);
        }
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.Submit, forged with { XmlSha256Hex = new string('a', 64) }, GatewayHosts.WriteSecret))
            Assert.Equal("XML_HASH_MISMATCH", (await GatewayHosts.ErrorAsync(res)).Code);
        // Purpose separation: a write connection is not usable for reading.
        using (var read = x.Gateways.DirectClient(GatewayKind.Read))
        using (var res = await GatewayHosts.SignedPostAsync(read, GatewayRoutes.Exports, new StartExportRequest(c, "Subject2", DateTimeOffset.UtcNow.AddDays(-1), null, true),
                   GatewayHosts.ReadSecret))
            Assert.Equal("CONNECTION_PURPOSE_MISMATCH", (await GatewayHosts.ErrorAsync(res)).Code);
        Assert.Equal(0, await SimulatorInvoicesAsync(x));

        // Kill switch and revocation are enforced by the gateway, not only by the caller.
        await x.Client.PostAsync($"/api/o/{x.Office}/c/{x.Company}/kill-switch", new { on = true, reason = "Test" });
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup, GatewayHosts.WriteSecret))
            Assert.Equal("KILL_SWITCH_ACTIVE", (await GatewayHosts.ErrorAsync(res)).Code);
        await x.Client.PostAsync($"/api/o/{x.Office}/c/{x.Company}/kill-switch", new { on = false, reason = "Test" });
        await x.Client.PostAsync($"{x.BasePath}/connections/{conn}/revoke", new { reason = "Test odwołania" });
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup, GatewayHosts.WriteSecret))
        {
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.StartsWith("CONNECTION_", (await GatewayHosts.ErrorAsync(res)).Code, StringComparison.Ordinal);
        }
        // Another tenant's identifiers do not resolve (RLS-scoped lookup of the connection).
        using (var res = await GatewayHosts.SignedPostAsync(http, GatewayRoutes.LookupByHash, lookup with { Connection = c with { TenantId = Guid.CreateVersion7() } },
                   GatewayHosts.WriteSecret))
            Assert.Equal("CONNECTION_NOT_FOUND", (await GatewayHosts.ErrorAsync(res)).Code);
        _ = rv;
    }
}
