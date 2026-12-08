using System.Text;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using Xunit;

namespace InvoiceOS.UnitTests.Billing;

public class Fa3BuilderTests
{
    internal static readonly string SellerNip = Nip.Synthetic(1);
    internal static readonly string BuyerNip = Nip.Synthetic(2);
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    internal static InvoiceDraft Draft(params InvoiceLineInput[] lines) => new()
    {
        Kind = InvoiceKind.Vat,
        Number = "FV/2026/12/0001",
        IssueDate = new DateOnly(2026, 12, 1),
        SaleDate = new DateOnly(2026, 11, 30),
        Currency = CurrencyCode.Pln,
        Seller = new Party(SellerNip, "DEMO Sprzedawca sp. z o.o.", "PL", "ul. Syntetyczna 1, 00-001 Warszawa", null),
        Buyer = new Party(BuyerNip, "DEMO Nabywca S.A.", "PL", "ul. Testowa 2, 30-001 Kraków", null),
        Lines = lines.Length > 0 ? lines : [new InvoiceLineInput("Usługa księgowa", "szt.", 1m, 1000m, "23")],
        PaymentDueDate = new DateOnly(2026, 12, 15),
        BankAccount = "61109010140000071219812874",
    };

    [Fact]
    public void Basic_invoice_is_valid_against_official_xsd()
    {
        var built = Fa3Builder.Build(Draft(), Created);
        Assert.True(built.SchemaValid, string.Join("\n", built.SchemaIssues.Select(i => i.Message)));
        Assert.Equal(1000m, built.Totals.Net);
        Assert.Equal(230m, built.Totals.Vat);
        Assert.Equal(1230m, built.Totals.Gross);
    }

    [Fact]
    public void Multiple_rates_and_exempt_line_are_valid_and_summed_per_rate()
    {
        var d = Draft(
            new InvoiceLineInput("Pozycja A", "szt.", 3m, 33.33m, "23"),
            new InvoiceLineInput("Pozycja B", "kg", 1.5m, 10.01m, "8"),
            new InvoiceLineInput("Pozycja C", "szt.", 2m, 4.99m, "5"),
            new InvoiceLineInput("Pozycja D", "szt.", 1m, 100m, "0 KR"),
            new InvoiceLineInput("Szkolenie", "h", 2m, 150m, "zw")) with { ExemptionBasis = "art. 43 ust. 1 pkt 29 lit. c ustawy" };
        var built = Fa3Builder.Build(d, Created);
        Assert.True(built.SchemaValid, string.Join("\n", built.SchemaIssues.Select(i => i.Message)));
        // 3*33.33=99.99 -> VAT 23% = 22.9977 -> 23.00 ; 1.5*10.01=15.015 -> 15.02 -> 8% = 1.2016 -> 1.20 ; 9.98*5% = 0.499 -> 0.50
        var r23 = built.Totals.PerRate.Single(r => r.RateCode == "23");
        Assert.Equal(99.99m, r23.Net);
        Assert.Equal(23.00m, r23.Vat);
        var r8 = built.Totals.PerRate.Single(r => r.RateCode == "8");
        Assert.Equal(15.02m, r8.Net);
        Assert.Equal(1.20m, r8.Vat);
        var r5 = built.Totals.PerRate.Single(r => r.RateCode == "5");
        Assert.Equal(9.98m, r5.Net);
        Assert.Equal(0.50m, r5.Vat);
        Assert.Equal(99.99m + 15.02m + 9.98m + 100m + 300m, built.Totals.Net);
        Assert.Equal(built.Totals.Net + 24.70m, built.Totals.Gross);
    }

    [Fact]
    public void Rounding_half_grosz_rounds_away_from_zero()
    {
        // 0.10 * 5% = 0.005 -> 0.01
        var built = Fa3Builder.Build(Draft(new InvoiceLineInput("x", "szt.", 1m, 0.10m, "5")), Created);
        Assert.Equal(0.01m, built.Totals.Vat);
    }

    [Fact]
    public void Generation_is_deterministic_for_approval_hash()
    {
        var a = Fa3Builder.Build(Draft(), Created);
        var b = Fa3Builder.Build(Draft(), Created);
        Assert.Equal(a.Sha256Hex, b.Sha256Hex);
        Assert.Equal(a.Xml, b.Xml);
    }

    [Fact]
    public void Generated_xml_round_trips_through_parser_with_provenance()
    {
        var built = Fa3Builder.Build(Draft(), Created);
        var parsed = Fa3Parser.Parse(built.Xml, SellerNip, SourceSystem.Billing, null);
        Assert.True(parsed.Supported);
        var doc = parsed.Document!;
        Assert.Equal("FV/2026/12/0001", doc.InvoiceNumber.Value);
        Assert.Equal(1230m, doc.GrossTotal.Value);
        Assert.Equal("/Faktura/Fa/P_15", doc.GrossTotal.SourcePath);
        Assert.Equal(1000m, doc.NetTotalDerived.Value);
        Assert.StartsWith("derived:", doc.NetTotalDerived.SourcePath, StringComparison.Ordinal);
        Assert.Equal(DocumentDirection.Outgoing, doc.Direction);
        Assert.Single(doc.Lines);
    }

    [Fact]
    public void Correction_by_difference_is_valid_and_links_original()
    {
        var original = new InvoiceLineInput("Usługa księgowa", "szt.", 1m, 1000m, "23");
        var corrected = new InvoiceLineInput("Usługa księgowa", "szt.", 1m, 800m, "23");
        var ksef = $"{SellerNip}-20261201-0123456789AB-CD";
        var d = Draft(corrected) with
        {
            Kind = InvoiceKind.Correction,
            Number = "KOR/2026/12/0001",
            LinesBeforeCorrection = [original],
            Correction = new CorrectionReference(new DateOnly(2026, 12, 1), "FV/2026/12/0001", ksef, "Rabat posprzedażowy", 2),
        };
        var built = Fa3Builder.Build(d, Created);
        Assert.True(built.SchemaValid, string.Join("\n", built.SchemaIssues.Select(i => i.Message)));
        Assert.Equal(-200m, built.Totals.Net);
        Assert.Equal(-46m, built.Totals.Vat);
        Assert.Equal(-246m, built.Totals.Gross);
        var parsed = Fa3Parser.Parse(built.Xml, SellerNip, SourceSystem.Billing, null).Document!;
        Assert.Equal("KOR", parsed.DocumentType.Value);
        Assert.Equal([ksef], parsed.CorrectedKsefNumbers);
        Assert.Contains(parsed.Lines, l => l.BeforeCorrection);
    }

    [Theory]
    [InlineData("0 WDT", "UNSUPPORTED_SCENARIO_VAT_RATE")]
    [InlineData("oo", "UNSUPPORTED_SCENARIO_VAT_RATE")]
    [InlineData("17", "VAT_RATE_UNKNOWN")]
    public void Unsupported_tax_scenarios_are_blocked(string rate, string code)
    {
        var ex = Assert.Throws<InvoiceValidationException>(() => Fa3Builder.Build(Draft(new InvoiceLineInput("x", "szt.", 1m, 1m, rate)), Created));
        Assert.Contains(ex.Issues, i => i.Code == code);
    }

    [Fact]
    public void Foreign_currency_and_invalid_nip_are_blocked_not_guessed()
    {
        var d = Draft() with { Currency = CurrencyCode.Parse("EUR"), Buyer = new Party("1234567890", "X", "PL", "a", null) };
        var ex = Assert.Throws<InvoiceValidationException>(() => Fa3Builder.Build(d, Created));
        Assert.Contains(ex.Issues, i => i.Code == "UNSUPPORTED_SCENARIO_FOREIGN_CURRENCY");
        Assert.Contains(ex.Issues, i => i.Code == "BUYER_NIP_INVALID");
    }

    [Fact]
    public void Above_15000_requires_explicit_annex15_declaration()
    {
        var d = Draft(new InvoiceLineInput("Maszyna", "szt.", 1m, 20000m, "23"));
        var ex = Assert.Throws<InvoiceValidationException>(() => Fa3Builder.Build(d, Created));
        Assert.Contains(ex.Issues, i => i.Code == "ANNEX15_DECLARATION_REQUIRED");
        var ok = Fa3Builder.Build(d with { Annex15Declared = true }, Created);
        Assert.True(ok.SchemaValid);
        Assert.Contains("<P_18A>1</P_18A>", Encoding.UTF8.GetString(ok.Xml), StringComparison.Ordinal);
    }

    [Fact]
    public void Correction_without_ksef_number_of_original_is_blocked()
    {
        var d = Draft() with
        {
            Kind = InvoiceKind.Correction,
            LinesBeforeCorrection = [new InvoiceLineInput("a", "szt.", 1m, 1m, "23")],
            Correction = new CorrectionReference(new DateOnly(2026, 12, 1), "FV/1", null, "x", 1),
        };
        var ex = Assert.Throws<InvoiceValidationException>(() => Fa3Builder.Build(d, Created));
        Assert.Contains(ex.Issues, i => i.Code == "UNSUPPORTED_SCENARIO_CORRECTION_OUTSIDE_KSEF");
    }

    [Fact]
    public void Official_sdk_sample_invoice_validates_and_parses()
    {
        // Sample from the official SDK repository (synthetic test data published by MF).
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "official", "invoice-template-fa-3.xml");
        var xml = File.ReadAllBytes(path);
        var issues = Fa3SchemaValidator.Validate(xml);
        Assert.DoesNotContain(issues, i => i.Code == "XSD_ERROR");
        var parsed = Fa3Parser.Parse(xml, null, SourceSystem.ManualXml, null);
        Assert.True(parsed.Supported);
        Assert.True(parsed.Document!.GrossTotal.IsPresent);
    }

    [Fact]
    public void Schema_validator_reports_structural_errors()
    {
        var xml = Encoding.UTF8.GetBytes("<Faktura xmlns=\"http://crd.gov.pl/wzor/2025/06/25/13775/\"><Naglowek/></Faktura>");
        var issues = Fa3SchemaValidator.Validate(xml);
        Assert.Contains(issues, i => i.Code == "XSD_ERROR");
    }
}
