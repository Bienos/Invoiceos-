using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;

namespace InvoiceOS.Domain.Billing;

public sealed record BuiltInvoice(byte[] Xml, string Sha256Hex, string Sha256Base64, InvoiceTotals Totals, IReadOnlyList<ValidationIssue> SchemaIssues)
{
    public bool SchemaValid => SchemaIssues.All(i => i.Code != "XSD_ERROR" && i.Code != "XML_REJECTED");
}

/// <summary>
/// Generates FA(3) XML for the supported scenario subset (domestic PLN invoices, rates 23/8/5/0 KR/zw, basic VAT and
/// correction-by-difference KOR) and validates it against the embedded official XSD. Generation is deterministic for a given draft
/// and creation timestamp so the approval hash is reproducible. Output is canonical UTF-8 without BOM.
/// </summary>
public static class Fa3Builder
{
    public const string BuilderVersion = "FA3-BUILDER-1.0";
    private static readonly XNamespace Ns = Fa3Parser.Fa3Namespace;

    public static BuiltInvoice Build(InvoiceDraft d, DateTimeOffset createdAtUtc, TaxRuleSet? rules = null)
    {
        rules ??= TaxRuleSet.Current;
        var issues = InvoiceCalculator.Validate(d, rules);
        if (issues.Count > 0) throw new InvoiceValidationException(issues);
        var totals = InvoiceCalculator.Compute(d, rules);

        var fa = new XElement(Ns + "Fa",
            new XElement(Ns + "KodWaluty", d.Currency.Value),
            new XElement(Ns + "P_1", Date(d.IssueDate)),
            string.IsNullOrWhiteSpace(d.IssuePlace) ? null : new XElement(Ns + "P_1M", d.IssuePlace),
            new XElement(Ns + "P_2", d.Number),
            new XElement(Ns + "P_6", Date(d.SaleDate)));

        // Rate sums in XSD order.
        string[] order = ["P_13_1", "P_13_2", "P_13_3", "P_13_4", "P_13_5", "P_13_6_1", "P_13_6_2", "P_13_6_3", "P_13_7", "P_13_8", "P_13_9", "P_13_10", "P_13_11"];
        foreach (var netField in order)
        {
            var rows = totals.PerRate.Where(r => rules.Rates[r.RateCode].NetField == netField).ToList();
            if (rows.Count == 0) continue;
            fa.Add(new XElement(Ns + netField, InvoiceCalculator.Amount(rows.Sum(r => r.Net))));
            var vatField = rules.Rates[rows[0].RateCode].VatField;
            if (vatField is not null) fa.Add(new XElement(Ns + vatField, InvoiceCalculator.Amount(rows.Sum(r => r.Vat))));
        }
        fa.Add(new XElement(Ns + "P_15", InvoiceCalculator.Amount(totals.Gross)));

        var exempt = totals.Lines.Any(l => l.Input.VatRateCode == "zw");
        fa.Add(new XElement(Ns + "Adnotacje",
            new XElement(Ns + "P_16", "2"),
            new XElement(Ns + "P_17", "2"),
            new XElement(Ns + "P_18", "2"),
            new XElement(Ns + "P_18A", d.Annex15Declared == true && Math.Abs(totals.Gross) > TaxRuleSet.SplitPaymentThresholdPln ? "1" : "2"),
            exempt
                ? new XElement(Ns + "Zwolnienie", new XElement(Ns + "P_19", "1"), new XElement(Ns + "P_19A", d.ExemptionBasis))
                : new XElement(Ns + "Zwolnienie", new XElement(Ns + "P_19N", "1")),
            new XElement(Ns + "NoweSrodkiTransportu", new XElement(Ns + "P_22N", "1")),
            new XElement(Ns + "P_23", "2"),
            new XElement(Ns + "PMarzy", new XElement(Ns + "P_PMarzyN", "1"))));

        if (d.Kind == InvoiceKind.Correction)
        {
            var c = d.Correction!;
            fa.Add(new XElement(Ns + "RodzajFaktury", "KOR"),
                new XElement(Ns + "PrzyczynaKorekty", c.Reason),
                new XElement(Ns + "TypKorekty", c.CorrectionType.ToString(CultureInfo.InvariantCulture)),
                new XElement(Ns + "DaneFaKorygowanej",
                    new XElement(Ns + "DataWystFaKorygowanej", Date(c.OriginalIssueDate)),
                    new XElement(Ns + "NrFaKorygowanej", c.OriginalNumber),
                    new XElement(Ns + "NrKSeF", "1"),
                    new XElement(Ns + "NrKSeFFaKorygowanej", c.OriginalKsefNumber)));
        }
        else
        {
            fa.Add(new XElement(Ns + "RodzajFaktury", "VAT"));
        }

        foreach (var l in totals.Lines)
        {
            fa.Add(new XElement(Ns + "FaWiersz",
                new XElement(Ns + "NrWierszaFa", l.LineNo.ToString(CultureInfo.InvariantCulture)),
                new XElement(Ns + "P_7", l.Input.Description),
                new XElement(Ns + "P_8A", l.Input.Unit),
                new XElement(Ns + "P_8B", Qty(l.Input.Quantity)),
                new XElement(Ns + "P_9A", Price(l.Input.UnitNetPrice)),
                new XElement(Ns + "P_11", InvoiceCalculator.Amount(l.Net)),
                new XElement(Ns + "P_12", l.Input.VatRateCode),
                l.BeforeCorrection ? new XElement(Ns + "StanPrzed", "1") : null));
        }

        if (d.PaymentDueDate is not null || !string.IsNullOrWhiteSpace(d.BankAccount))
        {
            fa.Add(new XElement(Ns + "Platnosc",
                d.PaymentDueDate is { } due ? new XElement(Ns + "TerminPlatnosci", new XElement(Ns + "Termin", Date(due))) : null,
                new XElement(Ns + "FormaPlatnosci", "6"),
                string.IsNullOrWhiteSpace(d.BankAccount) ? null : new XElement(Ns + "RachunekBankowy", new XElement(Ns + "NrRB", d.BankAccount.Replace(" ", "", StringComparison.Ordinal)))));
        }

        var root = new XElement(Ns + "Faktura",
            new XAttribute(XNamespace.Xmlns + "etd", "http://crd.gov.pl/xml/schematy/dziedzinowe/mf/2022/01/05/eD/DefinicjeTypy/"),
            new XElement(Ns + "Naglowek",
                new XElement(Ns + "KodFormularza", new XAttribute("kodSystemowy", Fa3Parser.Fa3SystemCode), new XAttribute("wersjaSchemy", Fa3Parser.Fa3SchemaVersion), "FA"),
                new XElement(Ns + "WariantFormularza", "3"),
                new XElement(Ns + "DataWytworzeniaFa", createdAtUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                new XElement(Ns + "SystemInfo", "InvoiceOS")),
            new XElement(Ns + "Podmiot1",
                new XElement(Ns + "DaneIdentyfikacyjne", new XElement(Ns + "NIP", Nip.Normalize(d.Seller.Nip)), new XElement(Ns + "Nazwa", d.Seller.Name)),
                Address(d.Seller)),
            new XElement(Ns + "Podmiot2",
                new XElement(Ns + "DaneIdentyfikacyjne",
                    d.Buyer.Nip is null ? new XElement(Ns + "BrakID", "1") : new XElement(Ns + "NIP", Nip.Normalize(d.Buyer.Nip)),
                    new XElement(Ns + "Nazwa", d.Buyer.Name)),
                Address(d.Buyer),
                new XElement(Ns + "JST", "2"),
                new XElement(Ns + "GV", "2")),
            fa);

        var xml = Serialize(new XDocument(new XDeclaration("1.0", "UTF-8", null), root));
        var schemaIssues = Fa3SchemaValidator.Validate(xml);
        return new BuiltInvoice(xml, Hashing.Sha256Hex(xml), Hashing.Sha256Base64(xml), totals, schemaIssues);
    }

    private static XElement Address(Party p) => new(Ns + "Adres",
        new XElement(Ns + "KodKraju", p.CountryCode),
        new XElement(Ns + "AdresL1", p.AddressLine1),
        string.IsNullOrWhiteSpace(p.AddressLine2) ? null : new XElement(Ns + "AdresL2", p.AddressLine2));

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Qty(decimal q) => q.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Price(decimal p) => p.ToString("0.00######", CultureInfo.InvariantCulture);

    public static byte[] Serialize(XDocument doc)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, OmitXmlDeclaration = false, NewLineHandling = NewLineHandling.None };
        using (var w = XmlWriter.Create(ms, settings)) doc.Save(w);
        return ms.ToArray();
    }
}

public sealed class InvoiceValidationException : DomainException
{
    public IReadOnlyList<ValidationIssue> Issues { get; }

    public InvoiceValidationException(IReadOnlyList<ValidationIssue> issues) : base("INVOICE_INVALID", "Invoice draft failed validation.") => Issues = issues;

    public InvoiceValidationException() : this([]) { }

    public InvoiceValidationException(string message) : this([]) { }

    public InvoiceValidationException(string message, Exception inner) : this([]) { }
}
