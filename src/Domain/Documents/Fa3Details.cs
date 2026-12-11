using System.Xml.Linq;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Documents;

public sealed record Fa3Address(FieldValue<string> CountryCode, FieldValue<string> Line1, FieldValue<string> Line2);

/// <summary>One <c>TerminPlatnosci</c>: a date, or a description (Ilosc + Jednostka + ZdarzeniePoczatkowe), or neither.</summary>
public sealed record Fa3DueDate(FieldValue<DateOnly> Date, FieldValue<string> Description);

public sealed record Fa3Payment(FieldValue<string> Paid, FieldValue<DateOnly> PaidDate, FieldValue<string> PartialPaymentMarker,
    IReadOnlyList<Fa3DueDate> DueDates, FieldValue<string> FormCode, FieldValue<string> FormLabel, FieldValue<string> OtherFormDescription,
    IReadOnlyList<FieldValue<string>> BankAccountsMasked);

/// <summary>Seller/buyer addresses and payment terms read from an FA(3) original for display only. Element names, nesting and
/// the FormaPlatnosci code list follow the official schema <c>schemat_FA(3)_v1-0E.xsd</c> (TAdres; Fa/Platnosc; TFormaPlatnosci
/// 1–7). Nothing here feeds matching, posting or tax logic. Bank account numbers are masked to the last four characters.</summary>
public static class Fa3Details
{
    private static readonly XNamespace Ns = Fa3Parser.Fa3Namespace;

    /// <summary>TFormaPlatnosci enumeration documentation from the XSD.</summary>
    public static readonly IReadOnlyDictionary<string, string> PaymentForms = new Dictionary<string, string>
    {
        ["1"] = "Gotówka", ["2"] = "Karta", ["3"] = "Bon", ["4"] = "Czek", ["5"] = "Kredyt", ["6"] = "Przelew", ["7"] = "Mobilna",
    };

    public sealed record Result(Fa3Address? Seller, Fa3Address? Buyer, Fa3Payment? Payment);

    /// <summary>Returns null when the document is not an FA(3) invoice in the expected namespace.</summary>
    public static Result? Extract(XDocument doc)
    {
        var root = doc.Root;
        if (root is null || root.Name != Ns + "Faktura") return null;
        return new Result(
            Address(root.Element(Ns + "Podmiot1")?.Element(Ns + "Adres"), "/Faktura/Podmiot1/Adres"),
            Address(root.Element(Ns + "Podmiot2")?.Element(Ns + "Adres"), "/Faktura/Podmiot2/Adres"),
            Payment(root.Element(Ns + "Fa")?.Element(Ns + "Platnosc")));
    }

    private static Fa3Address? Address(XElement? a, string path) => a is null ? null : new Fa3Address(
        FieldValues.Text(a.Element(Ns + "KodKraju")?.Value, path + "/KodKraju"),
        FieldValues.Text(a.Element(Ns + "AdresL1")?.Value, path + "/AdresL1"),
        a.Element(Ns + "AdresL2") is null ? FieldValue<string>.NotApplicable() : FieldValues.Text(a.Element(Ns + "AdresL2")!.Value, path + "/AdresL2"));

    private static Fa3Payment? Payment(XElement? p)
    {
        if (p is null) return null;
        const string path = "/Faktura/Fa/Platnosc";
        var due = p.Elements(Ns + "TerminPlatnosci").Take(100).Select((t, i) =>
        {
            var tp = $"{path}/TerminPlatnosci[{i + 1}]";
            var date = t.Element(Ns + "Termin") is { } d ? FieldValues.Date(d.Value, tp + "/Termin") : FieldValue<DateOnly>.NotApplicable();
            var desc = t.Element(Ns + "TerminOpis") is { } o
                ? FieldValues.Text(string.Join(' ', new[] { "Ilosc", "Jednostka", "ZdarzeniePoczatkowe" }.Select(n => o.Element(Ns + n)?.Value?.Trim()).Where(v => !string.IsNullOrEmpty(v))),
                    tp + "/TerminOpis")
                : FieldValue<string>.NotApplicable();
            return new Fa3DueDate(date, desc);
        }).ToList();
        var form = p.Element(Ns + "FormaPlatnosci");
        var formCode = form is null ? FieldValue<string>.NotApplicable() : FieldValues.Text(form.Value, path + "/FormaPlatnosci");
        var formLabel = formCode.Status == FieldStatus.Present
            ? PaymentForms.TryGetValue(formCode.Value!.Trim(), out var l) ? FieldValue<string>.Present(l, path + "/FormaPlatnosci") : FieldValue<string>.Invalid(path + "/FormaPlatnosci", null)
            : formCode;
        var other = p.Element(Ns + "OpisPlatnosci") is { } op ? FieldValues.Text(op.Value, path + "/OpisPlatnosci") : FieldValue<string>.NotApplicable();
        var accounts = p.Elements(Ns + "RachunekBankowy").Take(100).Select((r, i) =>
            Mask(r.Element(Ns + "NrRB")?.Value, $"{path}/RachunekBankowy[{i + 1}]/NrRB")).ToList();
        return new Fa3Payment(
            p.Element(Ns + "Zaplacono") is { } z ? FieldValues.Text(z.Value, path + "/Zaplacono") : FieldValue<string>.NotApplicable(),
            p.Element(Ns + "DataZaplaty") is { } dz ? FieldValues.Date(dz.Value, path + "/DataZaplaty") : FieldValue<DateOnly>.NotApplicable(),
            p.Element(Ns + "ZnacznikZaplatyCzesciowej") is { } zc ? FieldValues.Text(zc.Value, path + "/ZnacznikZaplatyCzesciowej") : FieldValue<string>.NotApplicable(),
            due, formCode, formLabel, other, accounts);
    }

    /// <summary>Masks an account number like bank statements do (<c>BankService.MaskAccount</c>): first two and last four characters.</summary>
    public static FieldValue<string> Mask(string? raw, string path)
    {
        var a = new string((raw ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (a.Length == 0) return FieldValue<string>.Missing(path);
        return FieldValue<string>.Present(a.Length <= 8 ? new string('•', a.Length) : a[..2] + new string('•', a.Length - 6) + a[^4..], path);
    }
}
