using System.Text.Json;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Guard;
using Xunit;

namespace InvoiceOS.UnitTests.Guard;

public class ReconciliationTests
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Company = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    internal static NormalizedDocument Doc(SourceSystem src, string? ksef, string? currency, string? gross, string? number = null, string? issuerNip = null,
        DocumentDirection dir = DocumentDirection.Unknown, ErpPostingState posting = ErpPostingState.Unknown, bool outOfScope = false, DateOnly? issueDate = null) => new()
    {
        Source = src,
        SchemaVersion = "test",
        ParserVersion = "test",
        KsefNumber = ksef is null ? FieldValue<string>.Missing("t") : FieldValue<string>.Present(ksef, "t"),
        InvoiceNumber = number is null ? FieldValue<string>.Missing("t") : FieldValue<string>.Present(number, "t"),
        IssuerNip = issuerNip is null ? FieldValue<string>.Missing("t") : FieldValue<string>.Present(issuerNip, "t"),
        Currency = currency is null ? FieldValue<string>.Missing("t") : FieldValue<string>.Present(currency, "t"),
        GrossTotal = FieldValues.Decimal(gross, "t"),
        Direction = dir,
        PostingState = posting,
        OutOfKsefScope = outOfScope,
        IssueDate = issueDate is null ? FieldValue<DateOnly>.Missing("t") : FieldValue<DateOnly>.Present(issueDate.Value, "t"),
    };

    private static ReconciliationInput Input(IEnumerable<ReconRecord> ksef, IEnumerable<ReconRecord> erp, CoverageStatus ksefCov = CoverageStatus.Complete,
        CoverageStatus erpCov = CoverageStatus.Complete, ReconciliationPolicy? policy = null) =>
        new(Tenant, Company, ksef.ToList(), erp.ToList(), SourceCoverage.Simple(ksefCov), SourceCoverage.Simple(erpCov), policy ?? new ReconciliationPolicy());

    public static TheoryData<string> FixtureCaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var c in LoadCases().RootElement.GetProperty("cases").EnumerateArray()) data.Add(c.GetProperty("id").GetString()!);
        return data;
    }

    private static JsonDocument LoadCases() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "cases.json")));

    [Theory]
    [MemberData(nameof(FixtureCaseIds))]
    public void Neutral_fixture_cases_produce_expected_finding(string id)
    {
        using var cases = LoadCases();
        Assert.True(cases.RootElement.GetProperty("synthetic").GetBoolean());
        var c = cases.RootElement.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
        var i = 0;
        var ksef = c.GetProperty("ksef").EnumerateArray().Select(r => new ReconRecord($"k{i++}", ReconSide.Ksef,
            Doc(SourceSystem.Ksef, r.GetProperty("ref").GetString(), r.GetProperty("currency").GetString(), r.GetProperty("gross").GetString()))).ToList();
        var erp = c.GetProperty("erp").EnumerateArray().Select(r => new ReconRecord($"e{i++}", ReconSide.Erp,
            Doc(SourceSystem.Erp, r.GetProperty("ref").GetString(), r.GetProperty("currency").GetString(), r.GetProperty("gross").GetString()))).ToList();
        var erpCoverage = c.GetProperty("coverage").GetString() == "complete" ? CoverageStatus.Complete : CoverageStatus.Incomplete;
        var result = ReconciliationEngine.Run(Input(ksef, erp, CoverageStatus.Complete, erpCoverage));
        var finding = Assert.Single(result.Findings);
        Assert.Equal(c.GetProperty("expected").GetString(), finding.CodeText);
    }

    [Fact]
    public void Matched_exact_records_separate_statuses_and_does_not_claim_posted()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", "10.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", "10.00", posting: ErpPostingState.Buffer))]));
        var f = Assert.Single(r.Findings);
        Assert.Equal(FindingCode.MatchedExact, f.Code);
        Assert.Equal(MatchStatus.MatchedByKsefNumber, f.Match);
        Assert.Equal(ComparisonStatus.Agree, f.Comparison);
        Assert.Equal(PostingStatus.Buffer, f.Posting);
        Assert.Equal(CoverageStatus.Complete, f.Coverage);
    }

    [Fact]
    public void Posted_only_policy_reports_buffer_record_as_not_posted()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", "10.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", "10.00", posting: ErpPostingState.Buffer))],
            policy: new ReconciliationPolicy(RequirePostedInErp: true)));
        Assert.Equal(FindingCode.NotPostedInErp, Assert.Single(r.Findings).Code);
    }

    [Fact]
    public void Two_erp_candidates_for_one_reference_is_duplicate_never_exact()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", "10.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", "10.00")), new("e2", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", "10.00"))]));
        var f = Assert.Single(r.Findings);
        Assert.Equal(FindingCode.PossibleDuplicate, f.Code);
        Assert.Equal(["e1", "e2"], f.ErpRecordIds);
    }

    [Fact]
    public void Missing_versus_zero_are_distinct()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", null)), new("k2", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-2", "PLN", "0.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", "0.00")), new("e2", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-2", "PLN", "0.00"))]));
        Assert.Contains(r.Findings, f => f.Code == FindingCode.Ambiguous && f.ReasonCode == "GROSS_MISSING");
        Assert.Contains(r.Findings, f => f.Code == FindingCode.MatchedExact && f.KsefRecordIds.Single() == "k2");
    }

    [Fact]
    public void Incomplete_ksef_coverage_suppresses_not_found_claims_and_declared_out_of_scope_is_excluded()
    {
        var r = ReconciliationEngine.Run(Input(
            [],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-9", "PLN", "1.00")), new("e2", ReconSide.Erp, Doc(SourceSystem.Erp, null, "EUR", "5.00", "INV-77", Nip.Synthetic(5), outOfScope: true))],
            ksefCov: CoverageStatus.Incomplete));
        Assert.Contains(r.Findings, f => f.Code == FindingCode.CoverageIncomplete);
        Assert.Contains(r.Findings, f => f.Code == FindingCode.OutOfScope && f.ReasonCode == "DECLARED_OUTSIDE_KSEF");
        Assert.DoesNotContain(r.Findings, f => f.Code == FindingCode.NotFoundInKsef);
    }

    [Fact]
    public void Erp_scope_by_direction_and_period_yields_out_of_scope_not_missing()
    {
        var cov = new SourceCoverage(CoverageStatus.Complete, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), new HashSet<DocumentDirection> { DocumentDirection.Incoming }, null);
        var input = new ReconciliationInput(Tenant, Company,
            [
                new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "OUT-1", "PLN", "1.00", dir: DocumentDirection.Outgoing, issueDate: new DateOnly(2026, 11, 5))),
                new("k2", ReconSide.Ksef, Doc(SourceSystem.Ksef, "IN-1", "PLN", "1.00", dir: DocumentDirection.Incoming, issueDate: new DateOnly(2026, 10, 31))),
                new("k3", ReconSide.Ksef, Doc(SourceSystem.Ksef, "IN-2", "PLN", "1.00", dir: DocumentDirection.Incoming, issueDate: new DateOnly(2026, 11, 2))),
            ],
            [], SourceCoverage.Simple(CoverageStatus.Complete), cov, new ReconciliationPolicy());
        var r = ReconciliationEngine.Run(input);
        Assert.Equal(2, r.Findings.Count(f => f.Code == FindingCode.OutOfScope));
        Assert.Equal("IN-2", Assert.Single(r.Findings, f => f.Code == FindingCode.MissingInErp).Evidence["ksef.ksefNumber"]);
    }

    [Fact]
    public void Composite_fallback_matches_only_unique_candidate()
    {
        var nip = Nip.Synthetic(7);
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "KS-1", "PLN", "10.00", "FV 1/2026", nip))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, null, "PLN", "10.00", "fv  1/2026", nip))]));
        var f = Assert.Single(r.Findings);
        Assert.Equal(FindingCode.MatchedComposite, f.Code);
        Assert.Equal(MatchStatus.MatchedByComposite, f.Match);
    }

    [Fact]
    public void Same_invoice_number_from_different_suppliers_is_not_matched()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "KS-1", "PLN", "10.00", "1/2026", Nip.Synthetic(10)))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, null, "PLN", "10.00", "1/2026", Nip.Synthetic(11)))]));
        Assert.Contains(r.Findings, f => f.Code == FindingCode.MissingInErp);
        Assert.Contains(r.Findings, f => f.Code == FindingCode.NotFoundInKsef);
    }

    [Fact]
    public void Same_snapshot_is_exactly_repeatable_regardless_of_input_order()
    {
        var ksef = Enumerable.Range(0, 50).Select(i => new ReconRecord($"k{i:D3}", ReconSide.Ksef, Doc(SourceSystem.Ksef, $"R-{i % 40}", "PLN", (i * 1.5m).ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToList();
        var erp = Enumerable.Range(0, 45).Select(i => new ReconRecord($"e{i:D3}", ReconSide.Erp, Doc(SourceSystem.Erp, $"R-{i}", i % 7 == 0 ? "EUR" : "PLN", (i * 1.5m).ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToList();
        var a = ReconciliationEngine.Run(Input(ksef, erp));
        var rng = new Random(42);
        var b = ReconciliationEngine.Run(Input(ksef.OrderBy(_ => rng.Next()), erp.OrderBy(_ => rng.Next())));
        Assert.Equal(a.ResultHash, b.ResultHash);
        Assert.Equal(a.Findings.Select(f => f.IssueKey), b.Findings.Select(f => f.IssueKey));
        Assert.Equal(a.Findings.Count, a.Findings.Select(f => f.IssueKey).Distinct().Count());
    }

    [Fact]
    public void Issue_key_is_stable_while_evidence_hash_changes_with_evidence()
    {
        Func<string, ReconciliationResult> run = gross => ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", "10.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "TEST-1", "PLN", gross))]));
        var a = run("10.00").Findings.Single();
        var b = run("11.00").Findings.Single();
        Assert.Equal(a.IssueKey, b.IssueKey);
        Assert.NotEqual(a.EvidenceHash, b.EvidenceHash);
        Assert.Equal(FindingCode.AmountMismatch, b.Code);
    }

    [Fact]
    public void Same_reference_in_two_tenants_never_shares_issue_identity()
    {
        var k = new ReconRecord("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "TEST-1", "PLN", "10.00"));
        var a = ReconciliationEngine.Run(Input([k], []));
        var b = ReconciliationEngine.Run(Input([k], []) with { TenantId = Guid.NewGuid() });
        Assert.NotEqual(a.Findings.Single().IssueKey, b.Findings.Single().IssueKey);
    }

    [Fact]
    public void Correction_referencing_absent_original_is_reported()
    {
        var corr = Doc(SourceSystem.Ksef, "KOR-1", "PLN", "-12.30") with { CorrectedKsefNumbers = ["ORIG-404"], DocumentType = FieldValue<string>.Present("KOR", "t") };
        var r = ReconciliationEngine.Run(Input([new("k1", ReconSide.Ksef, corr)], [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "KOR-1", "PLN", "-12.30"))]));
        Assert.Contains(r.Findings, f => f.Code == FindingCode.CorrectionUnlinked);
        Assert.Contains(r.Findings, f => f.Code == FindingCode.MatchedExact);
    }

    [Fact]
    public void Denominator_reports_counts()
    {
        var r = ReconciliationEngine.Run(Input(
            [new("k1", ReconSide.Ksef, Doc(SourceSystem.Ksef, "A", "PLN", "1.00")), new("k2", ReconSide.Ksef, Doc(SourceSystem.Ksef, "B", "PLN", "1.00"))],
            [new("e1", ReconSide.Erp, Doc(SourceSystem.Erp, "A", "PLN", "1.00"))], erpCov: CoverageStatus.Incomplete));
        Assert.Equal(2, r.Denominator.KsefDocuments);
        Assert.Equal(1, r.Denominator.ErpRecords);
        Assert.Equal(1, r.Denominator.Matched);
        Assert.Equal(1, r.Denominator.CoverageLimited);
    }
}
