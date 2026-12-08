using System.Net;
using System.Text;
using System.Text.Json;
using InvoiceOS.Domain.Common;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Automate through the HTTP API with two real people: invitation bound to e-mail, two-person approvals bound to the subject hash,
/// simulation before activation, hash-bound posting decisions, neutral ERP buffer export and hash-checked posting confirmation.</summary>
[Collection(JobRunnerCollection.Name)]
public sealed class ApiAutomateTests(PostgresFixture pg)
{
    private const long ReviewerGrant = 1 | 8 | 64 | 128; // DocumentsRead | FindingsReview | RulesApprove | PostingsApprove

    private static async Task<JsonElement> PendingApprovalAsync(ApiClient c, Guid office, Guid company, string subjectType)
    {
        var list = await c.GetAsync($"/api/o/{office}/approvals?companyId={company}&status=PENDING");
        return list.EnumerateArray().Single(a => a.GetProperty("subjectType").GetString() == subjectType);
    }

    [Fact]
    public async Task Two_person_rules_postings_erp_export_and_confirmation()
    {
        using var host = new ApiHost(pg);
        using var owner = host.NewClient();
        using var reviewer = host.NewClient();
        using var intruder = host.NewClient();
        var (o, co, nip) = await ApiWorkflowTests.SetupAsync(owner, "automate-owner@example.test");
        var basePath = $"/api/o/{o}/c/{co}";
        var supplier = Nip.Synthetic(7301);

        // Two synthetic incoming invoices from the same supplier.
        await owner.UploadAsync($"{basePath}/imports", "MANUAL_XML", "a.xml", ApiWorkflowTests.IncomingInvoiceXml(nip, supplier, "FV/H/1", 100m, new DateOnly(2026, 11, 3)));
        await owner.UploadAsync($"{basePath}/imports", "MANUAL_XML", "b.xml", ApiWorkflowTests.IncomingInvoiceXml(nip, supplier, "FV/H/2", 40m, new DateOnly(2026, 11, 4)));
        await host.DrainJobsAsync();

        // Invitation: grants cannot exceed the role ceiling; the link only works for the invited address.
        Assert.Equal("GRANT_EXCEEDS_ROLE", ApiClient.Code(await owner.PostAsync($"/api/o/{o}/invitations",
            new { email = "ro@example.test", role = "ReadOnly", grants = new[] { new { companyId = co, permissions = 1L << 9 } } }, HttpStatusCode.BadRequest)));
        var invitation = await owner.PostAsync($"/api/o/{o}/invitations",
            new { email = "automate-reviewer@example.test", role = "Reviewer", grants = new[] { new { companyId = co, permissions = ReviewerGrant } } });
        var token = invitation.GetProperty("token").GetString()!;
        await intruder.LoginAsync("someone-else@example.test");
        Assert.Equal("INVITATION_EMAIL_MISMATCH", ApiClient.Code(await intruder.PostAsync("/api/invitations/accept", new { token }, HttpStatusCode.Forbidden)));
        Assert.Equal("NOT_FOUND", ApiClient.Code(await intruder.GetAsync($"/api/o/{o}/companies", HttpStatusCode.NotFound)));
        await reviewer.LoginAsync("automate-reviewer@example.test", "Recenzent DEMO");
        await reviewer.PostAsync("/api/invitations/accept", new { token });
        Assert.Equal("INVITATION_INVALID", ApiClient.Code(await reviewer.PostAsync("/api/invitations/accept", new { token }, HttpStatusCode.Conflict)));
        // Reviewer role has no import/edit permission.
        Assert.Equal("PERMISSION_DENIED", ApiClient.Code(await reviewer.PostAsync($"{basePath}/charts",
            new { accounts = new[] { new { code = "100", name = "Kasa", active = true } } }, HttpStatusCode.Forbidden)));

        // Chart of accounts: draft → approval request → the requester cannot approve → reviewer approves the exact hash.
        var chartId = (await owner.PostAsync($"{basePath}/charts", new
        {
            accounts = new[]
            {
                new { code = "402-01", name = "Usługi obce (DEMO)", active = true },
                new { code = "221-01", name = "VAT naliczony (DEMO)", active = true },
                new { code = "202-01", name = "Rozrachunki z dostawcami (DEMO)", active = true },
            },
        })).GetProperty("id").GetGuid();
        await owner.PostAsync($"{basePath}/charts/{chartId}/submit", new { reason = "Plan kont DEMO" });
        var chartApproval = await PendingApprovalAsync(owner, o, co, "CHART");
        var chartApprovalId = chartApproval.GetProperty("id").GetGuid();
        var chartHash = chartApproval.GetProperty("subjectHash").GetString()!;
        Assert.Equal("TWO_PERSON_RULE", ApiClient.Code(await owner.PostAsync($"{basePath}/approvals/{chartApprovalId}/decide",
            new { approve = true, subjectHash = chartHash, reason = (string?)null }, HttpStatusCode.Forbidden)));
        Assert.Equal("SUBJECT_CHANGED", ApiClient.Code(await reviewer.PostAsync($"{basePath}/approvals/{chartApprovalId}/decide",
            new { approve = true, subjectHash = new string('a', 64), reason = (string?)null }, HttpStatusCode.Conflict)));
        await reviewer.PostAsync($"{basePath}/approvals/{chartApprovalId}/decide", new { approve = true, subjectHash = chartHash, reason = "OK" });
        Assert.Equal("APPROVED", (await owner.GetAsync($"{basePath}/charts")).EnumerateArray().Single().GetProperty("status").GetString());

        // Rule set referencing an unknown account is rejected; valid one needs a simulation before it can be submitted.
        object Rule(string debitAccount) => new
        {
            rules = new[]
            {
                new
                {
                    key = "hosting", name = "Hosting DEMO", priority = 10, lowRisk = true,
                    conditions = new[] { new { field = "counterpartyNip", op = "eq", values = new[] { supplier } } },
                    posting = new[]
                    {
                        new { account = debitAccount, side = "Dr", amount = "net" },
                        new { account = "221-01", side = "Dr", amount = "vat" },
                        new { account = "202-01", side = "Cr", amount = "gross" },
                    },
                },
            },
            notes = "DEMO",
        };
        Assert.Equal("RULES_INVALID", ApiClient.Code(await owner.PostAsync($"{basePath}/rule-sets", Rule("999-99"), HttpStatusCode.BadRequest)));
        var ruleSetId = (await owner.PostAsync($"{basePath}/rule-sets", Rule("402-01"))).GetProperty("id").GetGuid();
        Assert.Equal("SIMULATION_REQUIRED", ApiClient.Code(await owner.PostAsync($"{basePath}/rule-sets/{ruleSetId}/submit",
            new { mode = "ACTIVE", effectiveFrom = (string?)null, reason = (string?)null }, HttpStatusCode.BadRequest)));
        var sim = await owner.PostAsync($"{basePath}/rule-sets/{ruleSetId}/simulate", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" });
        Assert.Equal(2, sim.GetProperty("items").GetInt32());
        Assert.Equal(64, sim.GetProperty("reportHash").GetString()!.Length);
        await owner.PostAsync($"{basePath}/rule-sets/{ruleSetId}/submit", new { mode = "ACTIVE", effectiveFrom = (string?)null, reason = "Reguła DEMO" });
        var rsApproval = await PendingApprovalAsync(reviewer, o, co, "RULE_SET");
        await reviewer.PostAsync($"{basePath}/approvals/{rsApproval.GetProperty("id").GetGuid()}/decide",
            new { approve = true, subjectHash = rsApproval.GetProperty("subjectHash").GetString(), reason = (string?)null });
        Assert.Equal("ACTIVE", (await owner.GetAsync($"{basePath}/rule-sets/{ruleSetId}")).GetProperty("ruleSet").GetProperty("status").GetString());

        // Apply: automation policy is off, so every proposal waits for review.
        await owner.PostAsync($"{basePath}/postings/apply", new { periodFrom = "2026-11-01", periodTo = "2026-11-30" });
        await host.DrainJobsAsync();
        var proposals = (await owner.GetAsync($"{basePath}/postings?mode=ACTIVE")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, proposals.Count);
        Assert.All(proposals, p => Assert.Equal("NEEDS_REVIEW", p.GetProperty("status").GetString()));
        var p100 = proposals.Single(p => p.GetProperty("invoiceNumber").GetString() == "FV/H/1");
        using (var lines = JsonDocument.Parse(p100.GetProperty("lines").GetString()!))
        {
            var l = lines.RootElement.EnumerateArray().ToList();
            Assert.Equal(3, l.Count);
            Assert.Equal(100.00m, l.Single(x => x.GetProperty("account").GetString() == "402-01").GetProperty("amount").GetDecimal());
            Assert.Equal(23.00m, l.Single(x => x.GetProperty("account").GetString() == "221-01").GetProperty("amount").GetDecimal());
            Assert.Equal(123.00m, l.Single(x => x.GetProperty("account").GetString() == "202-01").GetProperty("amount").GetDecimal());
        }

        // Decisions are bound to the proposal hash the reviewer saw.
        var decided = await reviewer.PostAsync($"{basePath}/postings/decide", new
        {
            approve = true, reason = (string?)null,
            items = proposals.Select((p, i) => new { proposalId = p.GetProperty("id").GetGuid(), proposalHash = i == 0 ? new string('b', 64) : p.GetProperty("proposalHash").GetString() }).ToArray(),
        });
        Assert.Equal(["HASH_MISMATCH", "APPLIED"], decided.EnumerateArray().Select(x => x.GetProperty("outcome").GetString()!).ToArray());
        await reviewer.PostAsync($"{basePath}/postings/decide", new
        {
            approve = true, reason = (string?)null,
            items = new[] { new { proposalId = proposals[0].GetProperty("id").GetGuid(), proposalHash = proposals[0].GetProperty("proposalHash").GetString() } },
        });

        // Neutral ERP buffer export (nothing is written to an ERP) and hash-checked confirmation import.
        var export = await owner.PostAsync($"{basePath}/postings/exports");
        Assert.Equal(2, export.GetProperty("proposalCount").GetInt32());
        var file = await owner.Http.GetByteArrayAsync($"{basePath}/postings/exports/{export.GetProperty("id").GetGuid()}/download");
        Assert.Equal(export.GetProperty("contentSha256").GetString(), Hashing.Sha256Hex(file));
        var csvText = Encoding.UTF8.GetString(file);
        Assert.EndsWith("\r\n", csvText, StringComparison.Ordinal); // RFC 4180 CRLF whatever the server OS
        var csvLines = csvText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.All(csvLines, l => Assert.DoesNotContain('\n', l));
        Assert.Equal(1 + 6, csvLines.Length);
        Assert.All(csvLines.Skip(1), l => Assert.StartsWith("invoiceos.posting-neutral/1;", l, StringComparison.Ordinal));
        Assert.Equal("NOTHING_TO_EXPORT", ApiClient.Code(await owner.PostAsync($"{basePath}/postings/exports", null, HttpStatusCode.BadRequest)));

        var exported = (await owner.GetAsync($"{basePath}/postings?mode=ACTIVE")).GetProperty("items").EnumerateArray().ToList();
        Assert.All(exported, p => Assert.Equal("EXPORTED", p.GetProperty("status").GetString()));
        var confirmation = new StringBuilder("proposal_id;proposal_hash;result;erp_reference\n");
        confirmation.Append($"{exported[0].GetProperty("id").GetGuid()};{exported[0].GetProperty("proposalHash").GetString()};POSTED;PK/2026/11/0001\n");
        confirmation.Append($"{exported[1].GetProperty("id").GetGuid()};{new string('c', 64)};POSTED;PK/2026/11/0002\n");
        await owner.UploadAsync($"{basePath}/imports", "POSTING_CONFIRMATION", "potwierdzenie.csv", Encoding.UTF8.GetBytes(confirmation.ToString()));
        await host.DrainJobsAsync();
        var imp = (await owner.GetAsync($"{basePath}/imports")).EnumerateArray().First(i => i.GetProperty("kind").GetString() == "POSTING_CONFIRMATION");
        Assert.Equal("COMPLETED_WITH_REJECTIONS", imp.GetProperty("status").GetString());
        var after = (await owner.GetAsync($"{basePath}/postings?mode=ACTIVE")).GetProperty("items").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());
        Assert.Equal("POSTING_CONFIRMED", after[exported[0].GetProperty("id").GetGuid()].GetProperty("status").GetString());
        Assert.Equal("PK/2026/11/0001", after[exported[0].GetProperty("id").GetGuid()].GetProperty("erpReference").GetString());
        Assert.Equal("EXPORTED", after[exported[1].GetProperty("id").GetGuid()].GetProperty("status").GetString()); // never inferred
        var exportId = export.GetProperty("id").GetGuid();
        async Task<string> ExportStatusAsync() => (await owner.GetAsync($"{basePath}/postings/exports")).EnumerateArray()
            .Single(e => e.GetProperty("id").GetGuid() == exportId).GetProperty("status").GetString()!;
        Assert.Equal("PARTIALLY_CONFIRMED", await ExportStatusAsync()); // one of two proposals has an ERP outcome

        // A file that is not valid UTF-8 fails as a whole before any proposal is touched.
        var p1 = exported[1].GetProperty("id").GetGuid();
        var h1 = exported[1].GetProperty("proposalHash").GetString();
        var badId = await owner.UploadAsync($"{basePath}/imports", "POSTING_CONFIRMATION", "zle.csv",
            [.. Encoding.UTF8.GetBytes($"proposal_id;proposal_hash;result;erp_reference\n{p1};{h1};POSTED;PK/"), 0xB3, .. "\n"u8.ToArray()]);
        await host.DrainJobsAsync();
        var bad = (await owner.GetAsync($"{basePath}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == badId);
        Assert.Equal("FAILED", bad.GetProperty("status").GetString());
        Assert.Equal("CSV_ENCODING_INVALID", bad.GetProperty("errorCode").GetString());
        Assert.Equal("EXPORTED", (await owner.GetAsync($"{basePath}/postings?mode=ACTIVE")).GetProperty("items").EnumerateArray()
            .Single(p => p.GetProperty("id").GetGuid() == p1).GetProperty("status").GetString());

        // Over-long references are rejected (not truncated) and a repeated proposal is reported; the last outcome completes the export.
        var second = new StringBuilder("proposal_id;proposal_hash;result;erp_reference\r\n")
            .Append($"{p1};{h1};REJECTED;\r\n")
            .Append($"{p1};{h1};POSTED;PK/2026/11/0009\r\n")
            .Append($"{exported[0].GetProperty("id").GetGuid()};{exported[0].GetProperty("proposalHash").GetString()};POSTED;{new string('R', 201)}\r\n");
        var secondId = await owner.UploadAsync($"{basePath}/imports", "POSTING_CONFIRMATION", "potwierdzenie2.csv", Encoding.UTF8.GetBytes(second.ToString()));
        await host.DrainJobsAsync();
        var imp2 = (await owner.GetAsync($"{basePath}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == secondId);
        Assert.Equal(1, imp2.GetProperty("rowsAccepted").GetInt64());
        var codes = JsonDocument.Parse(imp2.GetProperty("rejections").GetString()!).RootElement.EnumerateArray().Select(r => r.GetProperty("code").GetString()).ToHashSet();
        Assert.Equal(new HashSet<string?> { "DUPLICATE_PROPOSAL", "ERP_REFERENCE_TOO_LONG" }, codes);
        var final = (await owner.GetAsync($"{basePath}/postings?mode=ACTIVE")).GetProperty("items").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());
        Assert.Equal("POSTING_REJECTED", final[p1].GetProperty("status").GetString());
        Assert.Equal("PK/2026/11/0001", final[exported[0].GetProperty("id").GetGuid()].GetProperty("erpReference").GetString());
        Assert.Equal("CONFIRMATION_IMPORTED", await ExportStatusAsync());
    }

    [Fact]
    public async Task Production_sends_cannot_be_enabled_for_demo_company()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var (o, co, _) = await ApiWorkflowTests.SetupAsync(c, "prodsend@example.test");
        Assert.Equal("DEMO_COMPANY", ApiClient.Code(await c.PostAsync($"/api/o/{o}/c/{co}/production-sends", new { enabled = true, reason = "x" }, HttpStatusCode.BadRequest)));
    }
}
