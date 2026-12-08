using System.Globalization;

namespace InvoiceOS.Domain.Common;

/// <summary>ISO 4217 alphabetic currency code. Validated for shape only; amounts in different currencies are never compared
/// or converted without an explicit, verified conversion context.</summary>
public readonly record struct CurrencyCode
{
    public string Value { get; }

    private CurrencyCode(string value) => Value = value;

    public static readonly CurrencyCode Pln = new("PLN");

    public static CurrencyCode Parse(string? value)
    {
        if (!TryParse(value, out var code))
        {
            throw new DomainException("CURRENCY_INVALID", "Currency code must be a 3-letter ISO 4217 code.");
        }
        return code;
    }

    public static bool TryParse(string? value, out CurrencyCode code)
    {
        code = default;
        if (value is null) return false;
        var v = value.Trim();
        if (v.Length != 3 || !v.All(c => c is >= 'A' and <= 'Z')) return false;
        code = new CurrencyCode(v);
        return true;
    }

    public override string ToString() => Value;
}

/// <summary>Exact decimal amount with explicit currency. Arithmetic is only defined within a single currency and is checked.</summary>
public readonly record struct Money(decimal Amount, CurrencyCode Currency)
{
    public static Money Zero(CurrencyCode currency) => new(0m, currency);

    public static Money operator +(Money a, Money b)
    {
        EnsureSameCurrency(a, b);
        return new Money(checked(a.Amount + b.Amount), a.Currency);
    }

    public static Money operator -(Money a, Money b)
    {
        EnsureSameCurrency(a, b);
        return new Money(checked(a.Amount - b.Amount), a.Currency);
    }

    public static Money operator -(Money a) => new(-a.Amount, a.Currency);

    public Money Round(RoundingPolicy policy) => new(policy.Round(Amount), Currency);

    private static void EnsureSameCurrency(Money a, Money b)
    {
        if (a.Currency != b.Currency)
        {
            throw new DomainException("CURRENCY_MISMATCH", "Cannot combine amounts in different currencies without explicit conversion.");
        }
    }

    public string ToInvariantString() => Amount.ToString("0.00###########", CultureInfo.InvariantCulture);

    public override string ToString() => $"{ToInvariantString()} {Currency}";
}

/// <summary>Versioned rounding policy. Every derived amount records the policy id that produced it.</summary>
public sealed record RoundingPolicy(string Id, int Decimals, MidpointRounding Mode)
{
    /// <summary>Rounding to full grosz where half a grosz and more rounds up (away from zero). Applied to VAT amounts per tax rule
    /// version PL-VAT-2026.1; requires accountant/tax-adviser approval before use with real data (see docs/TAX_RULES.md).</summary>
    public static readonly RoundingPolicy PlnGroszHalfAwayFromZero = new("ROUND-PLN-2DP-HALF-AWAY-v1", 2, MidpointRounding.AwayFromZero);

    public decimal Round(decimal value) => Math.Round(value, Decimals, Mode);
}

public static class DecimalText
{
    /// <summary>Parses a decimal using invariant culture with a strict grammar (no thousands separators, no exponent).
    /// Returns false for null/empty; callers must distinguish missing from zero.</summary>
    public static bool TryParseStrict(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Length > 40) return false;
        return decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Accepts Polish-formatted amounts used in neutral CSV exports, e.g. "1 234,56" or "1234,56", when the manifest declares
    /// decimal separator ','.</summary>
    public static bool TryParseWithSeparator(string? text, char decimalSeparator, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim().Replace(" ", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        if (decimalSeparator == ',')
        {
            if (t.Contains('.', StringComparison.Ordinal)) return false; // ambiguous mixed separators are rejected, not guessed
            t = t.Replace(',', '.');
        }
        return TryParseStrict(t, out value);
    }

    public static string Format2(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
