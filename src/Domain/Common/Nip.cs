namespace InvoiceOS.Domain.Common;

/// <summary>Polish tax identifier (NIP) shape and checksum validation. NIP is a business identifier and personal/commercial data:
/// it is never an authorization credential and must never be logged or placed in URLs, metrics or KMS context.</summary>
public static class Nip
{
    private static readonly int[] Weights = [6, 5, 7, 2, 3, 4, 5, 6, 7];

    /// <summary>Normalizes by removing spaces and dashes (common in user input). Returns null if the remainder is not 10 digits.</summary>
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var digits = new string(input.Where(c => c != ' ' && c != '-').ToArray());
        if (digits.StartsWith("PL", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        return digits.Length == 10 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    /// <summary>Checks the official FA(3)/etd TNrNIP pattern and the published modulo-11 checksum.</summary>
    public static bool IsValid(string? input)
    {
        var n = Normalize(input);
        if (n is null) return false;
        if (n[0] == '0') return false;
        var sum = 0;
        for (var i = 0; i < 9; i++) sum += (n[i] - '0') * Weights[i];
        var check = sum % 11;
        return check != 10 && check == n[9] - '0';
    }

    /// <summary>Masks for display in non-privileged contexts: 123*****89.</summary>
    public static string Mask(string? nip)
    {
        var n = Normalize(nip);
        return n is null ? "—" : $"{n[..3]}*****{n[8..]}";
    }

    /// <summary>Generates a checksum-valid synthetic NIP from a seed. For DEMO/test fixtures only. Synthetic values may coincide with
    /// real identifiers by chance; they are only used in DEMO-labelled environments and never sent to a live system.</summary>
    public static string Synthetic(int seed)
    {
        var rng = new Random(seed);
        while (true)
        {
            var digits = new int[10];
            digits[0] = 9; // tax-office prefix 99x chosen for synthetic data
            digits[1] = 9;
            digits[2] = rng.Next(1, 10);
            for (var i = 3; i < 9; i++) digits[i] = rng.Next(0, 10);
            var sum = 0;
            for (var i = 0; i < 9; i++) sum += digits[i] * Weights[i];
            var check = sum % 11;
            if (check == 10) continue;
            digits[9] = check;
            return string.Concat(digits);
        }
    }
}
