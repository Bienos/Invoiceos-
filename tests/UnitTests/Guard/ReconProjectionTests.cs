using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Guard;
using Xunit;

namespace InvoiceOS.UnitTests.Guard;

/// <summary>The worker reconciles slim documents (<see cref="ReconProjection"/>) to bound memory. These tests prove the result is
/// byte-for-byte the same as with full documents, on a seeded mix that reaches every finding code.</summary>
public class ReconProjectionTests
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Company = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    private static FieldValue<string> S(Random r, string? v, string path) => r.Next(12) switch
    {
        0 => FieldValue<string>.Missing(path),
        1 => FieldValue<string>.Invalid(path, "raw-" + v),
        _ => v is null ? FieldValue<string>.Missing(path) : FieldValue<string>.Present(v, path, " " + v + " "),
    };

    private static NormalizedDocument Full(Random r, SourceSystem src, int n)
    {
        // Small pools so numbers, composites and duplicates collide on purpose.
        var ksef = r.Next(5) == 0 ? null : $"99000000{r.Next(10):D2}-20261{r.Next(1, 3)}01-ABCDEF-{r.Next(60):X2}";
        var number = $"FV/{r.Next(40)}";
        var nip = Nip.Synthetic(1 + r.Next(3));
        var gross = r.Next(10) switch { 0 => null, 1 => "abc", 2 => "0.00", _ => (r.Next(1, 500) + r.Next(0, 2) * 0.01m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) };
        var day = new DateOnly(2026, 11, 1).AddDays(r.Next(-5, 35));
        return new NormalizedDocument
        {
            Source = src,
            SchemaVersion = "FA (3)/1-0E",
            ParserVersion = "P-" + (n % 3),
            KsefNumber = S(r, ksef, "/k"),
            InvoiceNumber = S(r, number, "/n"),
            DocumentType = S(r, r.Next(3) == 0 ? "KOR" : "VAT", "/t"),
            IssuerNip = S(r, nip, "/nip"),
            IssuerName = FieldValue<string>.Present("Sprzedawca " + n, "/name"),
            BuyerNip = FieldValue<string>.Present(Nip.Synthetic(9), "/bnip"),
            BuyerName = FieldValue<string>.Present("Nabywca " + n, "/bname"),
            IssueDate = r.Next(15) == 0 ? FieldValue<DateOnly>.Missing("/d") : FieldValue<DateOnly>.Present(day, "/d"),
            SaleDate = FieldValue<DateOnly>.Present(day, "/sd"),
            Currency = S(r, r.Next(8) == 0 ? "EUR" : "PLN", "/c"),
            NetTotalDerived = FieldValue<decimal>.Present(1m, "D"),
            VatTotalDerived = FieldValue<decimal>.Present(0.23m, "D"),
            GrossTotal = FieldValues.Decimal(gross, "/g"),
            CorrectedKsefNumbers = r.Next(6) == 0 ? [$"99000000{r.Next(10):D2}-20261101-ABCDEF-{r.Next(90):X2}"] : [],
            CorrectedInvoiceNumbers = ["FV/X"],
            Lines = [new DocumentLine(1, FieldValue<string>.Present("Pozycja", "/l"), FieldValue<decimal>.Present(1m, "/l"), FieldValue<decimal>.Present(1m, "/l"),
                FieldValue<decimal>.Present(1m, "/l"), FieldValue<string>.Present("23", "/l"), false)],
            Direction = (DocumentDirection)r.Next(4),
            PostingState = (ErpPostingState)r.Next(3),
            OutOfKsefScope = src == SourceSystem.Erp && r.Next(10) == 0,
            Issues = [new ValidationIssue("X", "/x", "uwaga")],
        };
    }

    private static ReconciliationInput Input(List<ReconRecord> k, List<ReconRecord> e, SourceCoverage kc, SourceCoverage ec, ReconciliationPolicy p) =>
        new(Tenant, Company, k, e, kc, ec, p);

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(2, 0.01, true)]
    [InlineData(3, 0, false)]
    public void Slim_documents_give_the_same_findings_hashes_and_denominator(int seed, double tolerance, bool posted)
    {
        var r = new Random(seed);
        var ksef = Enumerable.Range(0, 1500).Select(i => new ReconRecord($"k{i:D5}", ReconSide.Ksef, Full(r, SourceSystem.Ksef, i))).ToList();
        var erp = Enumerable.Range(0, 1500).Select(i => new ReconRecord($"e{i:D5}", ReconSide.Erp, Full(r, SourceSystem.Erp, i))).ToList();
        var dirs = new HashSet<DocumentDirection> { DocumentDirection.Incoming, DocumentDirection.Unknown };
        var policy = new ReconciliationPolicy(AmountTolerance: (decimal)tolerance, RequirePostedInErp: posted);
        foreach (var (kc, ec) in new[]
        {
            (SourceCoverage.Simple(CoverageStatus.Complete), new SourceCoverage(CoverageStatus.Complete, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), dirs, null)),
            (SourceCoverage.Simple(CoverageStatus.Incomplete), SourceCoverage.Simple(CoverageStatus.Unknown)),
        })
        {
            var full = ReconciliationEngine.Run(Input(ksef, erp, kc, ec, policy));
            var slim = ReconciliationEngine.Run(Input(
                ksef.Select(x => x with { Doc = ReconProjection.Slim(x.Doc) }).ToList(),
                erp.Select(x => x with { Doc = ReconProjection.Slim(x.Doc) }).ToList(), kc, ec, policy));

            Assert.Equal(full.ResultHash, slim.ResultHash);
            Assert.Equal(full.Denominator, slim.Denominator);
            Assert.Equal(full.Findings.Count, slim.Findings.Count);
            for (var i = 0; i < full.Findings.Count; i++)
            {
                var (a, b) = (full.Findings[i], slim.Findings[i]);
                Assert.Equal((a.IssueKey, a.Code, a.EvidenceHash, a.ReasonCode, a.Severity, a.Match, a.Comparison, a.Posting, a.Coverage),
                    (b.IssueKey, b.Code, b.EvidenceHash, b.ReasonCode, b.Severity, b.Match, b.Comparison, b.Posting, b.Coverage));
                Assert.Equal(a.KsefRecordIds, b.KsefRecordIds);
                Assert.Equal(a.ErpRecordIds, b.ErpRecordIds);
                Assert.Equal(a.Evidence.OrderBy(x => x.Key), b.Evidence.OrderBy(x => x.Key));
            }
            // The mix must actually exercise the engine, not pass vacuously.
            var codes = full.Findings.Select(f => f.Code).ToHashSet();
            Assert.True(codes.Count >= 7, string.Join(",", codes));
        }
    }

    [Fact]
    public void Slim_keeps_statuses_and_drops_everything_the_engine_does_not_read()
    {
        var full = Full(new Random(7), SourceSystem.Erp, 1) with { GrossTotal = FieldValue<decimal>.Invalid("/g", "SECRET") };
        var slim = ReconProjection.Slim(full);
        Assert.Empty(slim.Lines);
        Assert.Empty(slim.Issues);
        Assert.Empty(slim.CorrectedInvoiceNumbers);
        Assert.False(slim.IssuerName.IsPresent);
        Assert.False(slim.BuyerName.IsPresent);
        Assert.Empty(slim.Lines);
        Assert.Equal(FieldStatus.Invalid, slim.GrossTotal.Status);
        Assert.Null(slim.GrossTotal.RawText);
        Assert.Null(slim.KsefNumber.SourcePath);
        Assert.Equal(full.KsefNumber.Status, slim.KsefNumber.Status);
        Assert.Equal(full.KsefNumber.Value, slim.KsefNumber.Value);
        Assert.Equal((full.Direction, full.PostingState, full.OutOfKsefScope), (slim.Direction, slim.PostingState, slim.OutOfKsefScope));
    }
}
