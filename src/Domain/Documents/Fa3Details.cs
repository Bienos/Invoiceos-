using System.Xml.Linq;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Documents;

public sealed record Fa3Address(FieldValue<string> CountryCode, FieldValue<string> Line1, FieldValue<string> Line2);

/// <summary>One <c>TerminPlatnosci</c>: a date, or a description (Ilosc + Jednostka + ZdarzeniePoczatkowe), or neither.</summary>
public sealed record Fa3DueDate(FieldValue<DateOnly> Date, FieldValue<string> Description);

public sealed record Fa3Payment(FieldValue<string> Paid, FieldValue<DateOnly> PaidDate, FieldValue<string> PartialPaymentMarker,
    IReadOnlyList<Fa3DueDate> DueDates, FieldValue<string> FormCode, FieldValue<string> FormLabel, FieldValue<string> OtherFormDescription,
    IReadOnlyList<FieldValue<string>> BankAccountsMasked);

/// <summary>One annotation set on the invoice. <c>Text</c> is the statutory wording quoted from the XSD documentation of the element;
/// Invalid when the marker holds a value other than the schema's 1/2.</summary>
public sealed record Fa3Annotation(string Element, FieldValue<string> Text, IReadOnlyList<FieldValue<string>> Details);

public sealed record Fa3Correction(FieldValue<string> Reason, FieldValue<string> TypeCode, FieldValue<string> TypeLabel);

public sealed record Fa3Amount(FieldValue<decimal> Amount, FieldValue<string> Reason);

public sealed record Fa3Settlement(IReadOnlyList<Fa3Amount> Charges, FieldValue<decimal> ChargesTotal, IReadOnlyList<Fa3Amount> Deductions,
    FieldValue<decimal> DeductionsTotal, FieldValue<decimal> DueAmount, FieldValue<decimal> OverpaidToSettle);

public sealed record Fa3Reference(FieldValue<DateOnly> Date, FieldValue<string> Number);

public sealed record Fa3Terms(IReadOnlyList<Fa3Reference> Contracts, IReadOnlyList<Fa3Reference> Orders, IReadOnlyList<FieldValue<string>> BatchNumbers,
    FieldValue<string> DeliveryTerms, FieldValue<decimal> ContractRate, FieldValue<string> ContractCurrency, int TransportEntries);

public sealed record Fa3KeyValue(FieldValue<string> LineNo, FieldValue<string> Key, FieldValue<string> Value);

public sealed record Fa3Register(FieldValue<string> FullName, FieldValue<string> Krs, FieldValue<string> Regon, FieldValue<string> Bdo);

public sealed record Fa3Footer(IReadOnlyList<FieldValue<string>> Texts, IReadOnlyList<Fa3Register> Registers);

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

    /// <summary>TTypKorekty enumeration documentation from the XSD.</summary>
    public static readonly IReadOnlyDictionary<string, string> CorrectionTypes = new Dictionary<string, string>
    {
        ["1"] = "Korekta skutkująca w dacie ujęcia faktury pierwotnej",
        ["2"] = "Korekta skutkująca w dacie wystawienia faktury korygującej",
        ["3"] = "Korekta skutkująca w dacie innej, w tym gdy dla różnych pozycji faktury korygującej daty te są różne",
    };

    /// <summary>Annotation markers with value 1 (yes) / 2 (no) and the wording the XSD documentation prescribes for value 1.</summary>
    private static readonly (string Element, string Text)[] YesNoAnnotations =
    [
        ("P_16", "metoda kasowa"),
        ("P_17", "samofakturowanie"),
        ("P_18", "odwrotne obciążenie"),
        ("P_18A", "mechanizm podzielonej płatności"),
        ("P_23", "procedura uproszczona – faktura drugiego w kolejności podatnika (art. 135 ust. 1 pkt 4 lit. b i c oraz ust. 2 ustawy)"),
    ];

    /// <summary>PMarzy markers (value 1 only) and the wording quoted in their XSD documentation.</summary>
    private static readonly (string Element, string Text)[] MarginSchemes =
    [
        ("P_PMarzy_2", "procedura marży dla biur podróży"),
        ("P_PMarzy_3_1", "procedura marży - towary używane"),
        ("P_PMarzy_3_2", "procedura marży - dzieła sztuki"),
        ("P_PMarzy_3_3", "procedura marży - przedmioty kolekcjonerskie i antyki"),
    ];

    public sealed record Result(Fa3Address? Seller, Fa3Address? Buyer, Fa3Payment? Payment, IReadOnlyList<Fa3Annotation>? Annotations = null,
        Fa3Correction? Correction = null, Fa3Settlement? Settlement = null, Fa3Terms? Terms = null, IReadOnlyList<Fa3KeyValue>? AdditionalDescriptions = null,
        Fa3Footer? Footer = null);

    /// <summary>Returns null when the document is not an FA(3) invoice in the expected namespace.</summary>
    public static Result? Extract(XDocument doc)
    {
        var root = doc.Root;
        if (root is null || root.Name != Ns + "Faktura") return null;
        var fa = root.Element(Ns + "Fa");
        return new Result(
            Address(root.Element(Ns + "Podmiot1")?.Element(Ns + "Adres"), "/Faktura/Podmiot1/Adres"),
            Address(root.Element(Ns + "Podmiot2")?.Element(Ns + "Adres"), "/Faktura/Podmiot2/Adres"),
            Payment(fa?.Element(Ns + "Platnosc")),
            Annotations(fa?.Element(Ns + "Adnotacje")),
            Correction(fa),
            Settlement(fa?.Element(Ns + "Rozliczenie")),
            Terms(fa?.Element(Ns + "WarunkiTransakcji")),
            fa is null ? null : fa.Elements(Ns + "DodatkowyOpis").Take(100).Select((d, i) =>
            {
                var p = $"/Faktura/Fa/DodatkowyOpis[{i + 1}]";
                return new Fa3KeyValue(Opt(d, "NrWiersza", p), FieldValues.Text(d.Element(Ns + "Klucz")?.Value, p + "/Klucz"), FieldValues.Text(d.Element(Ns + "Wartosc")?.Value, p + "/Wartosc"));
            }).ToList(),
            Footer(root.Element(Ns + "Stopka")));
    }

    private static FieldValue<string> Opt(XElement parent, string name, string path) =>
        parent.Element(Ns + name) is { } e ? FieldValues.Text(e.Value, path + "/" + name) : FieldValue<string>.NotApplicable();

    private static IReadOnlyList<Fa3Annotation>? Annotations(XElement? a)
    {
        if (a is null) return null;
        const string path = "/Faktura/Fa/Adnotacje";
        var list = new List<Fa3Annotation>();
        foreach (var (el, text) in YesNoAnnotations)
        {
            var v = a.Element(Ns + el)?.Value.Trim();
            if (v is null or "2") continue;
            list.Add(new Fa3Annotation(el, v == "1" ? FieldValue<string>.Present(text, $"{path}/{el}") : FieldValue<string>.Invalid($"{path}/{el}", null), []));
        }
        if (a.Element(Ns + "Zwolnienie") is { } z && z.Element(Ns + "P_19") is { } p19)
        {
            var zp = path + "/Zwolnienie";
            list.Add(new Fa3Annotation("P_19", p19.Value.Trim() == "1"
                ? FieldValue<string>.Present("dostawa towarów lub świadczenie usług zwolnione od podatku", zp + "/P_19")
                : FieldValue<string>.Invalid(zp + "/P_19", null),
                new[] { ("P_19A", "przepis ustawy albo aktu wydanego na jej podstawie: "), ("P_19B", "przepis dyrektywy 2006/112/WE: "), ("P_19C", "inna podstawa prawna: ") }
                    .Where(x => z.Element(Ns + x.Item1) is not null)
                    .Select(x => FieldValues.Text(z.Element(Ns + x.Item1)!.Value is { } t && !string.IsNullOrWhiteSpace(t) ? x.Item2 + t.Trim() : null, $"{zp}/{x.Item1}"))
                    .ToList()));
        }
        if (a.Element(Ns + "NoweSrodkiTransportu")?.Element(Ns + "P_22") is { } p22)
            list.Add(new Fa3Annotation("P_22", p22.Value.Trim() == "1"
                ? FieldValue<string>.Present("wewnątrzwspólnotowa dostawa nowych środków transportu (szczegóły pojazdów w oryginale)", path + "/NoweSrodkiTransportu/P_22")
                : FieldValue<string>.Invalid(path + "/NoweSrodkiTransportu/P_22", null), []));
        if (a.Element(Ns + "PMarzy") is { } m && m.Element(Ns + "P_PMarzy") is { } pm)
        {
            var mp = path + "/PMarzy";
            var schemes = MarginSchemes.Where(x => m.Element(Ns + x.Element)?.Value.Trim() == "1").Select(x => x.Text).ToList();
            list.Add(new Fa3Annotation("P_PMarzy", pm.Value.Trim() != "1" ? FieldValue<string>.Invalid(mp + "/P_PMarzy", null)
                : FieldValue<string>.Present(schemes.Count > 0 ? string.Join("; ", schemes) : "procedura marży (art. 119 lub art. 120 ustawy)", mp + "/P_PMarzy"), []));
        }
        return list;
    }

    private static Fa3Correction? Correction(XElement? fa)
    {
        if (fa is null || (fa.Element(Ns + "PrzyczynaKorekty") is null && fa.Element(Ns + "TypKorekty") is null)) return null;
        const string path = "/Faktura/Fa";
        var code = Opt(fa, "TypKorekty", path);
        var label = code.Status == FieldStatus.Present
            ? CorrectionTypes.TryGetValue(code.Value!, out var l) ? FieldValue<string>.Present(l, path + "/TypKorekty") : FieldValue<string>.Invalid(path + "/TypKorekty", null)
            : code;
        return new Fa3Correction(Opt(fa, "PrzyczynaKorekty", path), code, label);
    }

    private static Fa3Settlement? Settlement(XElement? r)
    {
        if (r is null) return null;
        const string path = "/Faktura/Fa/Rozliczenie";
        List<Fa3Amount> Items(string name) => r.Elements(Ns + name).Take(100).Select((e, i) => new Fa3Amount(
            FieldValues.Decimal(e.Element(Ns + "Kwota")?.Value, $"{path}/{name}[{i + 1}]/Kwota"),
            FieldValues.Text(e.Element(Ns + "Powod")?.Value, $"{path}/{name}[{i + 1}]/Powod"))).ToList();
        FieldValue<decimal> Dec(string name) => r.Element(Ns + name) is { } e ? FieldValues.Decimal(e.Value, path + "/" + name) : FieldValue<decimal>.NotApplicable();
        return new Fa3Settlement(Items("Obciazenia"), Dec("SumaObciazen"), Items("Odliczenia"), Dec("SumaOdliczen"), Dec("DoZaplaty"), Dec("DoRozliczenia"));
    }

    private static Fa3Terms? Terms(XElement? w)
    {
        if (w is null) return null;
        const string path = "/Faktura/Fa/WarunkiTransakcji";
        List<Fa3Reference> Refs(string name, string date, string number) => w.Elements(Ns + name).Take(100).Select((e, i) =>
        {
            var p = $"{path}/{name}[{i + 1}]";
            return new Fa3Reference(e.Element(Ns + date) is { } d ? FieldValues.Date(d.Value, $"{p}/{date}") : FieldValue<DateOnly>.NotApplicable(), Opt(e, number, p));
        }).ToList();
        return new Fa3Terms(Refs("Umowy", "DataUmowy", "NrUmowy"), Refs("Zamowienia", "DataZamowienia", "NrZamowienia"),
            w.Elements(Ns + "NrPartiiTowaru").Take(100).Select((e, i) => FieldValues.Text(e.Value, $"{path}/NrPartiiTowaru[{i + 1}]")).ToList(),
            Opt(w, "WarunkiDostawy", path),
            w.Element(Ns + "KursUmowny") is { } k ? FieldValues.Decimal(k.Value, path + "/KursUmowny") : FieldValue<decimal>.NotApplicable(),
            Opt(w, "WalutaUmowna", path),
            w.Elements(Ns + "Transport").Count());
    }

    private static Fa3Footer? Footer(XElement? f)
    {
        if (f is null) return null;
        const string path = "/Faktura/Stopka";
        return new Fa3Footer(
            f.Elements(Ns + "Informacje").Take(3).Select((e, i) => Opt(e, "StopkaFaktury", $"{path}/Informacje[{i + 1}]")).Where(x => x.Status != FieldStatus.NotApplicable).ToList(),
            f.Elements(Ns + "Rejestry").Take(100).Select((e, i) =>
            {
                var p = $"{path}/Rejestry[{i + 1}]";
                return new Fa3Register(Opt(e, "PelnaNazwa", p), Opt(e, "KRS", p), Opt(e, "REGON", p), Opt(e, "BDO", p));
            }).ToList());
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
