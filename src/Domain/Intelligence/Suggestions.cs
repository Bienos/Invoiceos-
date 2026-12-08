using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Rules;

namespace InvoiceOS.Domain.Intelligence;

/// <summary>Minimized, redacted input for optional classification. Never contains raw XML, NIP, bank data, amounts or names.</summary>
public sealed record ClassificationInput(string DocumentId, string RedactedText, string Direction, string? DocumentType);

/// <summary>Typed model output. Abstention is first-class. The output is only a suggestion; it is independently validated and never
/// written anywhere without human review.</summary>
public sealed record ClassificationSuggestion(
    [property: JsonPropertyName("accountCode")] string? AccountCode,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("confidence")] decimal Confidence,
    [property: JsonPropertyName("abstain")] bool Abstain);

public enum SuggestionVerdict { Valid = 1, Abstained = 2, Rejected = 3 }

public sealed record ValidatedSuggestion(SuggestionVerdict Verdict, string ReasonCode, ClassificationSuggestion? Suggestion, string ModelId, string ModelMode);

public static partial class SuggestionGuard
{
    public const decimal MinConfidence = 0.6m;
    private static readonly JsonSerializerOptions StrictJson = new() { MaxDepth = 4, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public const int MaxModelOutputChars = 2000;

    [GeneratedRegex(@"\b\d{10}\b|\b[A-Z]{2}\d{2}(?:\s?\d{4}){5,7}\b|\b\d{26}\b|[\w.+-]+@[\w-]+\.[\w.]+|\b\d+[.,]\d{2}\b", RegexOptions.CultureInvariant, 200)]
    private static partial Regex SensitivePattern();

    /// <summary>Removes identifiers (NIP-like numbers, IBAN/NRB, e-mails, amounts) and truncates. Applied before any model call.</summary>
    public static string Redact(string? text, int maxChars = 500)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var t = SensitivePattern().Replace(text, "[x]");
        t = new string(t.Where(c => !char.IsControl(c)).ToArray());
        return t.Length > maxChars ? t[..maxChars] : t;
    }

    /// <summary>Parses and validates raw model output: strict JSON, schema, confidence threshold, account must exist and be active in
    /// the approved chart. Anything else (including injected instructions) is rejected, not repaired.</summary>
    public static ValidatedSuggestion Validate(string? rawModelOutput, ChartOfAccounts chart, IReadOnlySet<string> allowedCategories, string modelId, string mode)
    {
        if (string.IsNullOrWhiteSpace(rawModelOutput) || rawModelOutput.Length > MaxModelOutputChars)
            return new(SuggestionVerdict.Rejected, "OUTPUT_EMPTY_OR_TOO_LONG", null, modelId, mode);
        ClassificationSuggestion? s;
        try
        {
            s = JsonSerializer.Deserialize<ClassificationSuggestion>(rawModelOutput.Trim(), StrictJson);
        }
        catch (JsonException) { return new(SuggestionVerdict.Rejected, "OUTPUT_NOT_STRICT_JSON", null, modelId, mode); }
        if (s is null) return new(SuggestionVerdict.Rejected, "OUTPUT_NULL", null, modelId, mode);
        if (s.Abstain) return new(SuggestionVerdict.Abstained, "MODEL_ABSTAINED", s, modelId, mode);
        if (s.Confidence is < 0 or > 1) return new(SuggestionVerdict.Rejected, "CONFIDENCE_OUT_OF_RANGE", null, modelId, mode);
        if (s.Confidence < MinConfidence) return new(SuggestionVerdict.Abstained, "BELOW_CONFIDENCE_THRESHOLD", s, modelId, mode);
        if (s.AccountCode is not null && !chart.IsActive(s.AccountCode)) return new(SuggestionVerdict.Rejected, "ACCOUNT_NOT_IN_APPROVED_CHART", null, modelId, mode);
        if (s.Category is not null && !allowedCategories.Contains(s.Category)) return new(SuggestionVerdict.Rejected, "CATEGORY_NOT_ALLOWED", null, modelId, mode);
        if (s.AccountCode is null && s.Category is null) return new(SuggestionVerdict.Abstained, "NO_LABEL", s, modelId, mode);
        return new(SuggestionVerdict.Valid, "VALID", s, modelId, mode);
    }
}

public sealed record EvaluationRow(string DocumentId, string? Gold, string? Predicted, bool Abstained);

public sealed record EvaluationReport(int Total, int Answered, int Correct, decimal? Precision, decimal Coverage, int BaselineCorrect, decimal? BaselinePrecision, decimal BaselineCoverage, bool BeatsBaseline);

/// <summary>Evaluates suggestions against an accountant-reviewed holdout and compares with the rule-only baseline. The feature stays
/// disabled unless it measurably beats the baseline on precision without losing coverage.</summary>
public static class SuggestionEvaluator
{
    public static EvaluationReport Evaluate(IReadOnlyList<EvaluationRow> model, IReadOnlyList<EvaluationRow> baseline)
    {
        static (int answered, int correct) Score(IReadOnlyList<EvaluationRow> rows) =>
            (rows.Count(r => !r.Abstained && r.Predicted is not null), rows.Count(r => !r.Abstained && r.Predicted is not null && r.Predicted == r.Gold));
        var (ma, mc) = Score(model);
        var (ba, bc) = Score(baseline);
        decimal? mp = ma == 0 ? null : Math.Round((decimal)mc / ma, 4);
        decimal? bp = ba == 0 ? null : Math.Round((decimal)bc / ba, 4);
        var mcov = model.Count == 0 ? 0 : Math.Round((decimal)ma / model.Count, 4);
        var bcov = baseline.Count == 0 ? 0 : Math.Round((decimal)ba / baseline.Count, 4);
        var beats = mp is not null && (bp is null || mp > bp) && mcov >= bcov;
        return new EvaluationReport(model.Count, ma, mc, mp, mcov, bc, bp, bcov, beats);
    }
}
