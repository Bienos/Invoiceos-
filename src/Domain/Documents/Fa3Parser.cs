using System.Xml.Linq;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Documents;

/// <summary>
/// Extracts a normalized view from FA(3) XML (schema "FA (3)" version "1-0E", namespace http://crd.gov.pl/wzor/2025/06/25/13775/).
/// Only fields with verified meaning in the official XSD are extracted; everything else stays in the immutable original.
/// Structural validity is checked separately with <see cref="Billing.Fa3SchemaValidator"/>; neither proves tax correctness.
/// </summary>
public static class Fa3Parser
{
    public const string ParserVersion = "FA3-PARSER-1.0";
    public const string Fa3Namespace = "http://crd.gov.pl/wzor/2025/06/25/13775/";
    public const string Fa3SystemCode = "FA (3)";
    public const string Fa3SchemaVersion = "1-0E";

    private static readonly XNamespace Ns = Fa3Namespace;

    private static readonly string[] NetFields =
        ["P_13_1", "P_13_2", "P_13_3", "P_13_4", "P_13_5", "P_13_6_1", "P_13_6_2", "P_13_6_3", "P_13_7", "P_13_8", "P_13_9", "P_13_10", "P_13_11"];

    private static readonly string[] VatFields = ["P_14_1", "P_14_2", "P_14_3", "P_14_4", "P_14_5"];

    public sealed record ParseResult(bool Supported, NormalizedDocument? Document, string? UnsupportedReason);

    public static ParseResult Parse(byte[] xml, string? companyNip, SourceSystem source, string? ksefNumber)
    {
        var doc = SafeXml.Load(xml);
        return Parse(doc, companyNip, source, ksefNumber);
    }

    public static ParseResult Parse(XDocument doc, string? companyNip, SourceSystem source, string? ksefNumber)
    {
        var root = doc.Root;
        if (root is null || root.Name != Ns + "Faktura")
        {
            return new ParseResult(false, null, "UNSUPPORTED_ROOT_OR_NAMESPACE");
        }
        var kod = root.Element(Ns + "Naglowek")?.Element(Ns + "KodFormularza");
        var systemCode = kod?.Attribute("kodSystemowy")?.Value;
        var schemaVersion = kod?.Attribute("wersjaSchemy")?.Value;
        if (systemCode != Fa3SystemCode || schemaVersion != Fa3SchemaVersion)
        {
            return new ParseResult(false, null, "UNSUPPORTED_SCHEMA_VERSION");
        }

        var issues = new List<ValidationIssue>();
        var p1 = root.Element(Ns + "Podmiot1")?.Element(Ns + "DaneIdentyfikacyjne");
        var p2 = root.Element(Ns + "Podmiot2")?.Element(Ns + "DaneIdentyfikacyjne");
        var fa = root.Element(Ns + "Fa");
        if (fa is null)
        {
            return new ParseResult(false, null, "MISSING_FA_ELEMENT");
        }

        var issuerNip = FieldValues.Text(p1?.Element(Ns + "NIP")?.Value, "/Faktura/Podmiot1/DaneIdentyfikacyjne/NIP");
        var buyerNip = FieldValues.Text(p2?.Element(Ns + "NIP")?.Value, "/Faktura/Podmiot2/DaneIdentyfikacyjne/NIP");
        if (buyerNip.Status == FieldStatus.Missing && p2 is not null && p2.Element(Ns + "NIP") is null)
        {
            // Buyer identified by EU VAT number / other ID / no ID: NIP is not applicable rather than missing.
            buyerNip = FieldValue<string>.NotApplicable();
        }

        var netTotal = SumFields(fa, NetFields, "/Faktura/Fa/", "DERIVE-NET-SUM-v1", issues);
        var vatTotal = SumFields(fa, VatFields, "/Faktura/Fa/", "DERIVE-VAT-SUM-v1", issues);
        var gross = FieldValues.Decimal(fa.Element(Ns + "P_15")?.Value, "/Faktura/Fa/P_15");
        if (gross.Status == FieldStatus.Invalid) issues.Add(new ValidationIssue("FIELD_INVALID", "/Faktura/Fa/P_15", "Gross amount is not a valid decimal."));

        var saleDate = FieldValues.Date(fa.Element(Ns + "P_6")?.Value, "/Faktura/Fa/P_6");
        if (saleDate.Status == FieldStatus.Missing && fa.Element(Ns + "OkresFa") is not null)
        {
            saleDate = FieldValues.Date(fa.Element(Ns + "OkresFa")?.Element(Ns + "P_6_Do")?.Value, "/Faktura/Fa/OkresFa/P_6_Do");
        }

        var correctedKsef = fa.Elements(Ns + "DaneFaKorygowanej")
            .Select(e => e.Element(Ns + "NrKSeFFaKorygowanej")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();
        var correctedNumbers = fa.Elements(Ns + "DaneFaKorygowanej")
            .Select(e => e.Element(Ns + "NrFaKorygowanej")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();

        var lines = new List<DocumentLine>();
        var lineIndex = 0;
        foreach (var w in fa.Elements(Ns + "FaWiersz"))
        {
            lineIndex++;
            var basePath = $"/Faktura/Fa/FaWiersz[{lineIndex}]/";
            var lineNoText = w.Element(Ns + "NrWierszaFa")?.Value;
            var lineNo = int.TryParse(lineNoText, out var ln) ? ln : lineIndex;
            lines.Add(new DocumentLine(
                lineNo,
                FieldValues.Text(w.Element(Ns + "P_7")?.Value, basePath + "P_7"),
                FieldValues.Decimal(w.Element(Ns + "P_8B")?.Value, basePath + "P_8B"),
                FieldValues.Decimal(w.Element(Ns + "P_9A")?.Value, basePath + "P_9A"),
                FieldValues.Decimal(w.Element(Ns + "P_11")?.Value, basePath + "P_11"),
                FieldValues.Text(w.Element(Ns + "P_12")?.Value, basePath + "P_12"),
                w.Element(Ns + "StanPrzed")?.Value == "1"));
        }

        var normalizedCompanyNip = Nip.Normalize(companyNip);
        var direction = DocumentDirection.Unknown;
        if (normalizedCompanyNip is not null)
        {
            if (issuerNip.IsPresent && Nip.Normalize(issuerNip.Value) == normalizedCompanyNip) direction = DocumentDirection.Outgoing;
            else if (buyerNip.IsPresent && Nip.Normalize(buyerNip.Value) == normalizedCompanyNip) direction = DocumentDirection.Incoming;
            else if (root.Elements(Ns + "Podmiot3").Any(p3 => Nip.Normalize(p3.Element(Ns + "DaneIdentyfikacyjne")?.Element(Ns + "NIP")?.Value) == normalizedCompanyNip))
                direction = DocumentDirection.ThirdParty;
        }

        var normalized = new NormalizedDocument
        {
            Source = source,
            SchemaVersion = $"{Fa3SystemCode}/{Fa3SchemaVersion}",
            ParserVersion = ParserVersion,
            KsefNumber = string.IsNullOrWhiteSpace(ksefNumber) ? FieldValue<string>.Missing("metadata:ksefNumber") : FieldValue<string>.Present(ksefNumber.Trim(), "metadata:ksefNumber"),
            InvoiceNumber = FieldValues.Text(fa.Element(Ns + "P_2")?.Value, "/Faktura/Fa/P_2"),
            DocumentType = FieldValues.Text(fa.Element(Ns + "RodzajFaktury")?.Value, "/Faktura/Fa/RodzajFaktury"),
            IssuerNip = issuerNip,
            IssuerName = FieldValues.Text(p1?.Element(Ns + "Nazwa")?.Value, "/Faktura/Podmiot1/DaneIdentyfikacyjne/Nazwa"),
            BuyerNip = buyerNip,
            BuyerName = FieldValues.Text(p2?.Element(Ns + "Nazwa")?.Value, "/Faktura/Podmiot2/DaneIdentyfikacyjne/Nazwa"),
            IssueDate = FieldValues.Date(fa.Element(Ns + "P_1")?.Value, "/Faktura/Fa/P_1"),
            SaleDate = saleDate,
            Currency = FieldValues.Text(fa.Element(Ns + "KodWaluty")?.Value, "/Faktura/Fa/KodWaluty"),
            NetTotalDerived = netTotal,
            VatTotalDerived = vatTotal,
            GrossTotal = gross,
            CorrectedKsefNumbers = correctedKsef,
            CorrectedInvoiceNumbers = correctedNumbers,
            Lines = lines,
            Direction = direction,
            PostingState = ErpPostingState.Unknown,
            Issues = issues,
        };
        return new ParseResult(true, normalized, null);
    }

    private static FieldValue<decimal> SumFields(XElement fa, string[] names, string pathPrefix, string derivation, List<ValidationIssue> issues)
    {
        decimal sum = 0;
        var any = false;
        foreach (var n in names)
        {
            var el = fa.Element(Ns + n);
            if (el is null) continue;
            if (!DecimalText.TryParseStrict(el.Value, out var v))
            {
                issues.Add(new ValidationIssue("FIELD_INVALID", pathPrefix + n, "Amount field is not a valid decimal."));
                return FieldValue<decimal>.Invalid(pathPrefix + n, el.Value);
            }
            sum = checked(sum + v);
            any = true;
        }
        return any ? FieldValue<decimal>.Present(sum, "derived:" + derivation) : FieldValue<decimal>.Missing("derived:" + derivation);
    }
}
