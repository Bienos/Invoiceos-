using System.Text;
using System.Xml.Linq;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using Xunit;

namespace InvoiceOS.UnitTests.Imports;

/// <summary>Addresses and payment terms for the document visualization, read from the official MF sample and from variants of it
/// that are themselves validated against the official FA(3) XSD (so the element names and nesting tested here are real).</summary>
public class Fa3DetailsTests
{
    private static readonly XNamespace Ns = Fa3Parser.Fa3Namespace;

    private static XDocument Sample() =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "official", "invoice-template-fa-3.xml"));

    private static XDocument ValidVariant(Action<XElement> edit)
    {
        var doc = Sample();
        edit(doc.Root!.Element(Ns + "Fa")!.Element(Ns + "Platnosc")!);
        var bytes = Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
        Assert.DoesNotContain(Fa3SchemaValidator.Validate(bytes), i => i.Code == "XSD_ERROR");
        return doc;
    }

    [Fact]
    public void Official_sample_addresses_due_date_form_and_masked_account()
    {
        var r = Fa3Details.Extract(Sample())!;
        Assert.Equal(("PL", "ul. Kwiatowa 1 m. 2", "00-001 Warszawa"), (r.Seller!.CountryCode.Value, r.Seller.Line1.Value, r.Seller.Line2.Value));
        Assert.Equal("/Faktura/Podmiot1/Adres/AdresL1", r.Seller.Line1.SourcePath);
        Assert.Equal(("PL", "ul. Polna 1"), (r.Buyer!.CountryCode.Value, r.Buyer.Line1.Value));
        var p = r.Payment!;
        Assert.Equal(new DateOnly(2026, 3, 15), Assert.Single(p.DueDates).Date.Value);
        Assert.Equal(FieldStatus.NotApplicable, p.DueDates[0].Description.Status);
        Assert.Equal(("6", "Przelew"), (p.FormCode.Value, p.FormLabel.Value));
        Assert.Equal(FieldStatus.NotApplicable, p.Paid.Status);
        var acct = Assert.Single(p.BankAccountsMasked);
        Assert.Equal("73" + new string('•', 20) + "1111", acct.Value);
        Assert.DoesNotContain("731111", acct.Value);
    }

    [Fact]
    public void Paid_invoice_with_described_due_date_and_other_payment_form()
    {
        var doc = ValidVariant(p =>
        {
            p.ReplaceNodes(
                new XElement(Ns + "Zaplacono", "1"),
                new XElement(Ns + "DataZaplaty", "2026-03-01"),
                new XElement(Ns + "TerminPlatnosci", new XElement(Ns + "TerminOpis",
                    new XElement(Ns + "Ilosc", "14"), new XElement(Ns + "Jednostka", "dni"), new XElement(Ns + "ZdarzeniePoczatkowe", "od dostawy"))),
                new XElement(Ns + "PlatnoscInna", "1"),
                new XElement(Ns + "OpisPlatnosci", "kompensata"));
        });
        var p = Fa3Details.Extract(doc)!.Payment!;
        Assert.Equal("1", p.Paid.Value);
        Assert.Equal(new DateOnly(2026, 3, 1), p.PaidDate.Value);
        var due = Assert.Single(p.DueDates);
        Assert.Equal(FieldStatus.NotApplicable, due.Date.Status);
        Assert.Equal("14 dni od dostawy", due.Description.Value);
        Assert.Equal(FieldStatus.NotApplicable, p.FormCode.Status);
        Assert.Equal("kompensata", p.OtherFormDescription.Value);
        Assert.Empty(p.BankAccountsMasked);
    }

    [Fact]
    public void Unknown_form_code_and_bad_date_are_invalid_not_guessed_and_absent_sections_are_null()
    {
        var doc = Sample();
        var p = doc.Root!.Element(Ns + "Fa")!.Element(Ns + "Platnosc")!;
        p.Element(Ns + "FormaPlatnosci")!.Value = "9";
        p.Element(Ns + "TerminPlatnosci")!.Element(Ns + "Termin")!.Value = "15.03.2026";
        doc.Root!.Element(Ns + "Podmiot2")!.Element(Ns + "Adres")!.Element(Ns + "AdresL2")!.Remove();
        var r = Fa3Details.Extract(doc)!;
        Assert.Equal(FieldStatus.Invalid, r.Payment!.FormLabel.Status);
        Assert.Null(r.Payment.FormLabel.RawText);
        Assert.Equal(FieldStatus.Invalid, r.Payment.DueDates[0].Date.Status);
        Assert.Equal(FieldStatus.NotApplicable, r.Buyer!.Line2.Status);

        doc.Root!.Element(Ns + "Fa")!.Element(Ns + "Platnosc")!.Remove();
        doc.Root!.Element(Ns + "Podmiot2")!.Element(Ns + "Adres")!.Remove();
        r = Fa3Details.Extract(doc)!;
        Assert.Null(r.Payment);
        Assert.Null(r.Buyer);
        Assert.NotNull(r.Seller);
    }

    [Fact]
    public void Non_fa3_documents_yield_null()
    {
        Assert.Null(Fa3Details.Extract(XDocument.Parse("<Faktura xmlns=\"http://crd.gov.pl/wzor/2023/06/29/12648/\"/>")));
        Assert.Null(Fa3Details.Extract(XDocument.Parse("<x/>")));
    }

    [Theory]
    [InlineData("PL 61 1090 1014 0000 0712 1981 2874", 22, "PL", "2874")]
    [InlineData("12345678", 8, "", "")]
    public void Account_masking_matches_bank_statement_policy(string raw, int dots, string head, string tail) =>
        Assert.Equal(head + new string('•', dots) + tail, Fa3Details.Mask(raw, "/x").Value);
}
