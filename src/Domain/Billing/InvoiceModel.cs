using System.Globalization;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Billing;

public sealed record Party(string? Nip, string Name, string CountryCode, string AddressLine1, string? AddressLine2);

public sealed record InvoiceLineInput(string Description, string Unit, decimal Quantity, decimal UnitNetPrice, string VatRateCode);

public enum InvoiceKind { Vat = 1, Correction = 2 }

public sealed record CorrectionReference(DateOnly OriginalIssueDate, string OriginalNumber, string? OriginalKsefNumber, string Reason, int CorrectionType);

public sealed record InvoiceDraft
{
    public required InvoiceKind Kind { get; init; }
    public required string Number { get; init; }
    public required DateOnly IssueDate { get; init; }
    public required DateOnly SaleDate { get; init; }
    public required CurrencyCode Currency { get; init; }
    public required Party Seller { get; init; }
    public required Party Buyer { get; init; }
    public required IReadOnlyList<InvoiceLineInput> Lines { get; init; }
    /// <summary>For corrections: the original lines (emitted with StanPrzed=1).</summary>
    public IReadOnlyList<InvoiceLineInput> LinesBeforeCorrection { get; init; } = [];
    public CorrectionReference? Correction { get; init; }
    public DateOnly? PaymentDueDate { get; init; }
    public string? BankAccount { get; init; }
    public string? ExemptionBasis { get; init; }
    /// <summary>Explicit declaration whether goods/services listed in Annex 15 of the VAT Act are included. Required when gross
    /// exceeds 15 000 PLN; never guessed.</summary>
    public bool? Annex15Declared { get; init; }
    public string? IssuePlace { get; init; }
}

public sealed record TaxRate(string Code, decimal? Percent, string NetField, string? VatField, bool SupportedForIssuance, string? Note);

/// <summary>
/// Versioned tax rule set PL-VAT-2026.1 for FA(3) issuance: rate code → P_13_x/P_14_x mapping as documented in the official XSD
/// (schemat_FA(3)_v1-0E.xsd), rounding to grosz half-away-from-zero, VAT computed from the per-rate sum of net values.
/// Status: REQUIRES ACCOUNTANT/TAX-ADVISER APPROVAL before use with real data (docs/TAX_RULES.md). Unsupported scenarios are blocked.
/// </summary>
public sealed class TaxRuleSet
{
    public const string VersionId = "PL-VAT-2026.1";

    public static TaxRuleSet Current { get; } = new();

    public RoundingPolicy Rounding { get; } = RoundingPolicy.PlnGroszHalfAwayFromZero;

    public IReadOnlyDictionary<string, TaxRate> Rates { get; } = new Dictionary<string, TaxRate>(StringComparer.Ordinal)
    {
        ["23"] = new("23", 23m, "P_13_1", "P_14_1", true, null),
        ["8"] = new("8", 8m, "P_13_2", "P_14_2", true, null),
        ["5"] = new("5", 5m, "P_13_3", "P_14_3", true, null),
        ["0 KR"] = new("0 KR", 0m, "P_13_6_1", null, true, null),
        ["zw"] = new("zw", null, "P_13_7", null, true, "Requires exemption legal basis (P_19A)."),
        ["22"] = new("22", 22m, "P_13_1", "P_14_1", false, "Historical/temporary rate: blocked pending legal review."),
        ["7"] = new("7", 7m, "P_13_2", "P_14_2", false, "Historical/temporary rate: blocked pending legal review."),
        ["4"] = new("4", 4m, "P_13_4", "P_14_4", false, "Taxi lump sum: unsupported scenario."),
        ["3"] = new("3", 3m, "P_13_4", "P_14_4", false, "Taxi lump sum: unsupported scenario."),
        ["0 WDT"] = new("0 WDT", 0m, "P_13_6_2", null, false, "Intra-EU supply: unsupported scenario."),
        ["0 EX"] = new("0 EX", 0m, "P_13_6_3", null, false, "Export: unsupported scenario."),
        ["oo"] = new("oo", null, "P_13_10", null, false, "Reverse charge: unsupported scenario."),
        ["np I"] = new("np I", null, "P_13_8", null, false, "Outside territory: unsupported scenario."),
        ["np II"] = new("np II", null, "P_13_9", null, false, "Art. 100 services: unsupported scenario."),
    };

    public const decimal SplitPaymentThresholdPln = 15000m;
}

public sealed record RateTotal(string RateCode, decimal Net, decimal Vat);

public sealed record ComputedLine(int LineNo, InvoiceLineInput Input, decimal Net, bool BeforeCorrection);

public sealed record InvoiceTotals(IReadOnlyList<ComputedLine> Lines, IReadOnlyList<RateTotal> PerRate, decimal Net, decimal Vat, decimal Gross, string TaxRuleVersion, string RoundingPolicyId);

public static class InvoiceCalculator
{
    /// <summary>Validates the draft against supported scenarios. Unsupported legal scenarios fail closed with explicit codes.</summary>
    public static IReadOnlyList<ValidationIssue> Validate(InvoiceDraft d, TaxRuleSet rules)
    {
        var issues = new List<ValidationIssue>();
        if (d.Currency != CurrencyCode.Pln) issues.Add(new("UNSUPPORTED_SCENARIO_FOREIGN_CURRENCY", "currency", "Foreign-currency issuance (P_14_xW, exchange rate rules) is not supported."));
        if (string.IsNullOrWhiteSpace(d.Number) || d.Number.Length > 256) issues.Add(new("NUMBER_INVALID", "number", "Invoice number required (≤256)."));
        if (!Nip.IsValid(d.Seller.Nip)) issues.Add(new("SELLER_NIP_INVALID", "seller.nip", "Seller NIP fails format/checksum validation."));
        if (d.Buyer.Nip is not null && !Nip.IsValid(d.Buyer.Nip)) issues.Add(new("BUYER_NIP_INVALID", "buyer.nip", "Buyer NIP fails format/checksum validation."));
        if (d.Seller.CountryCode != "PL") issues.Add(new("UNSUPPORTED_SCENARIO_SELLER_COUNTRY", "seller.countryCode", "Only Polish sellers are supported."));
        if (d.Buyer.CountryCode != "PL") issues.Add(new("UNSUPPORTED_SCENARIO_BUYER_COUNTRY", "buyer.countryCode", "Foreign buyers are not supported."));
        if (string.IsNullOrWhiteSpace(d.Seller.Name) || string.IsNullOrWhiteSpace(d.Buyer.Name)) issues.Add(new("PARTY_NAME_REQUIRED", "parties", "Seller and buyer names are required."));
        if (d.Lines.Count == 0) issues.Add(new("LINES_REQUIRED", "lines", "At least one line is required."));
        if (d.Lines.Count > 1000) issues.Add(new("LINES_TOO_MANY", "lines", "At most 1000 lines."));
        if (d.SaleDate > d.IssueDate.AddDays(366) || d.IssueDate.Year < 2026) issues.Add(new("DATES_INVALID", "dates", "Dates out of supported range."));
        var i = 0;
        foreach (var l in d.Lines.Concat(d.LinesBeforeCorrection))
        {
            i++;
            if (!rules.Rates.TryGetValue(l.VatRateCode, out var rate)) issues.Add(new("VAT_RATE_UNKNOWN", $"lines[{i}].vatRate", "Unknown VAT rate code."));
            else if (!rate.SupportedForIssuance) issues.Add(new("UNSUPPORTED_SCENARIO_VAT_RATE", $"lines[{i}].vatRate", rate.Note ?? "Unsupported rate."));
            if (l.Quantity == 0 && d.Kind == InvoiceKind.Vat) issues.Add(new("QUANTITY_INVALID", $"lines[{i}].quantity", "Quantity must be non-zero."));
            if (d.Kind == InvoiceKind.Vat && (l.Quantity < 0 || l.UnitNetPrice < 0)) issues.Add(new("NEGATIVE_ON_VAT_INVOICE", $"lines[{i}]", "Negative values on a basic invoice are not supported; use a correction."));
            if (string.IsNullOrWhiteSpace(l.Description) || l.Description.Length > 512) issues.Add(new("DESCRIPTION_INVALID", $"lines[{i}].description", "Description required (≤512)."));
            if (decimal.Round(l.Quantity, 6) != l.Quantity) issues.Add(new("QUANTITY_PRECISION", $"lines[{i}].quantity", "Quantity supports up to 6 decimals."));
            if (decimal.Round(l.UnitNetPrice, 8) != l.UnitNetPrice) issues.Add(new("PRICE_PRECISION", $"lines[{i}].unitNetPrice", "Unit price supports up to 8 decimals."));
        }
        if (d.Lines.Concat(d.LinesBeforeCorrection).Any(l => l.VatRateCode == "zw") && string.IsNullOrWhiteSpace(d.ExemptionBasis))
            issues.Add(new("EXEMPTION_BASIS_REQUIRED", "exemptionBasis", "Exempt lines require the legal basis of the exemption."));
        if (d.Kind == InvoiceKind.Correction)
        {
            if (d.Correction is null) issues.Add(new("CORRECTION_REFERENCE_REQUIRED", "correction", "Correction requires a reference to the original invoice."));
            else
            {
                if (d.Correction.CorrectionType is < 1 or > 3) issues.Add(new("CORRECTION_TYPE_INVALID", "correction.type", "TypKorekty must be 1, 2 or 3."));
                if (string.IsNullOrWhiteSpace(d.Correction.OriginalKsefNumber))
                    issues.Add(new("UNSUPPORTED_SCENARIO_CORRECTION_OUTSIDE_KSEF", "correction.originalKsefNumber", "Corrections are only supported for originals with an assigned KSeF number (MF: correction is sent after the original receives a KSeF number)."));
            }
            if (d.LinesBeforeCorrection.Count == 0) issues.Add(new("CORRECTION_BEFORE_LINES_REQUIRED", "linesBefore", "Correction requires the original lines (StanPrzed)."));
        }
        if (issues.Count == 0)
        {
            var totals = Compute(d, rules);
            if (Math.Abs(totals.Gross) > TaxRuleSet.SplitPaymentThresholdPln && d.Annex15Declared is null)
                issues.Add(new("ANNEX15_DECLARATION_REQUIRED", "annex15Declared", "Above 15 000 PLN an explicit declaration about Annex 15 goods/services (split payment) is required."));
        }
        return issues;
    }

    /// <summary>Per-line net = round(qty × unit net, 2); per-rate VAT = round(Σnet × rate, 2). For corrections totals are the
    /// difference after − before (per FA(3) correction-by-difference convention). Deterministic and versioned.</summary>
    public static InvoiceTotals Compute(InvoiceDraft d, TaxRuleSet rules)
    {
        var lines = new List<ComputedLine>();
        var n = 0;
        foreach (var l in d.LinesBeforeCorrection) lines.Add(new ComputedLine(++n, l, rules.Rounding.Round(checked(l.Quantity * l.UnitNetPrice)), true));
        foreach (var l in d.Lines) lines.Add(new ComputedLine(++n, l, rules.Rounding.Round(checked(l.Quantity * l.UnitNetPrice)), false));

        RateTotal ForRate(string code, IEnumerable<ComputedLine> ls)
        {
            var net = ls.Where(x => x.Input.VatRateCode == code).Sum(x => x.Net);
            var pct = rules.Rates[code].Percent;
            var vat = pct is null ? 0m : rules.Rounding.Round(checked(net * pct.Value / 100m));
            return new RateTotal(code, net, vat);
        }

        var codes = lines.Select(l => l.Input.VatRateCode).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();
        var perRate = new List<RateTotal>();
        foreach (var code in codes)
        {
            var after = ForRate(code, lines.Where(l => !l.BeforeCorrection));
            if (d.Kind == InvoiceKind.Correction)
            {
                var before = ForRate(code, lines.Where(l => l.BeforeCorrection));
                perRate.Add(new RateTotal(code, after.Net - before.Net, after.Vat - before.Vat));
            }
            else perRate.Add(after);
        }
        var net = perRate.Sum(r => r.Net);
        var vatSum = perRate.Sum(r => r.Vat);
        return new InvoiceTotals(lines, perRate, net, vatSum, net + vatSum, TaxRuleSet.VersionId, rules.Rounding.Id);
    }

    public static string Amount(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
}
