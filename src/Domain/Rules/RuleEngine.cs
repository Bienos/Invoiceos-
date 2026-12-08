using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;

namespace InvoiceOS.Domain.Rules;

public sealed record ChartAccount(string Code, string Name, bool Active);

/// <summary>Per-company approved chart of accounts version. Rules may only reference active accounts of the approved chart.</summary>
public sealed record ChartOfAccounts(Guid VersionId, IReadOnlyDictionary<string, ChartAccount> Accounts)
{
    public bool IsActive(string code) => Accounts.TryGetValue(code, out var a) && a.Active;
}

public sealed record RuleCondition(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("values")] IReadOnlyList<string> Values);

public sealed record PostingTemplateLine(
    [property: JsonPropertyName("account")] string Account,
    [property: JsonPropertyName("side")] string Side,      // "Dr" | "Cr"
    [property: JsonPropertyName("amount")] string Amount);  // "net" | "vat" | "gross"

public sealed record RuleDefinition(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("conditions")] IReadOnlyList<RuleCondition> Conditions,
    [property: JsonPropertyName("posting")] IReadOnlyList<PostingTemplateLine> Posting,
    [property: JsonPropertyName("lowRisk")] bool LowRisk);

/// <summary>Facts available to rules. Only allowlisted, typed fields; untrusted free text is matched literally, never interpreted.</summary>
public sealed record RuleFacts(
    DocumentDirection Direction,
    string? CounterpartyNip,
    string? DocumentType,
    string? Currency,
    decimal? Net,
    decimal? Vat,
    decimal? Gross,
    IReadOnlyList<string> LineDescriptions);

public sealed record PostingLine(string Account, string Side, decimal Amount);

public enum RuleOutcomeKind { NoMatch = 0, Proposal = 1, Conflict = 2, ValidationFailed = 3 }

public sealed record RuleOutcome(RuleOutcomeKind Kind, string? RuleKey, IReadOnlyList<PostingLine> Lines, string ReasonCode, IReadOnlyList<string> MatchedRuleKeys);

public static class RuleSetSerializer
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false, MaxDepth = 16 };

    public static string Serialize(IReadOnlyList<RuleDefinition> rules) => JsonSerializer.Serialize(rules.OrderBy(r => r.Key, StringComparer.Ordinal).ToList(), Options);

    public static IReadOnlyList<RuleDefinition> Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<List<RuleDefinition>>(json, Options) ?? []; }
        catch (JsonException) { throw new DomainException("RULES_INVALID_JSON", "Rule set is not valid JSON."); }
    }

    public static string ContentHash(IReadOnlyList<RuleDefinition> rules) => Hashing.Sha256Hex(Serialize(rules));
}

/// <summary>
/// Constrained, typed rule evaluation: no user code, no eval, no IO, bounded size. Conflicts (several rules at the top priority with
/// different postings) are never resolved automatically. Tax treatment and accounts are never inferred; rules only reproduce
/// postings that a qualified person explicitly configured and approved.
/// </summary>
public static class RuleEngine
{
    public const string Version = "RULES-DSL-1.0";
    public const int MaxRules = 500;
    public const int MaxConditionsPerRule = 20;
    public const int MaxValuesPerCondition = 200;

    private static readonly Dictionary<string, string[]> FieldOps = new(StringComparer.Ordinal)
    {
        ["direction"] = ["eq", "in"],
        ["counterpartyNip"] = ["eq", "in"],
        ["documentType"] = ["eq", "in"],
        ["currency"] = ["eq", "in"],
        ["gross"] = ["gte", "lte", "between"],
        ["net"] = ["gte", "lte", "between"],
        ["lineDescription"] = ["contains", "startsWith"],
    };

    public static IReadOnlyList<ValidationIssue> Validate(IReadOnlyList<RuleDefinition> rules, ChartOfAccounts chart)
    {
        var issues = new List<ValidationIssue>();
        if (rules.Count > MaxRules) issues.Add(new ValidationIssue("RULES_TOO_MANY", null, $"At most {MaxRules} rules per set."));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rules)
        {
            var p = $"rules[{r.Key}]";
            if (string.IsNullOrWhiteSpace(r.Key) || r.Key.Length > 64 || !keys.Add(r.Key)) issues.Add(new ValidationIssue("RULE_KEY_INVALID", p, "Rule keys must be unique, non-empty, ≤64 chars."));
            if (r.Conditions.Count == 0) issues.Add(new ValidationIssue("RULE_NO_CONDITIONS", p, "A rule needs at least one condition."));
            if (r.Conditions.Count > MaxConditionsPerRule) issues.Add(new ValidationIssue("RULE_TOO_MANY_CONDITIONS", p, "Too many conditions."));
            foreach (var c in r.Conditions)
            {
                if (!FieldOps.TryGetValue(c.Field, out var ops)) { issues.Add(new ValidationIssue("RULE_FIELD_UNKNOWN", p + "." + c.Field, "Field is not allowlisted.")); continue; }
                if (!ops.Contains(c.Op)) issues.Add(new ValidationIssue("RULE_OP_INVALID", p + "." + c.Field, $"Operator '{c.Op}' not allowed for field."));
                if (c.Values.Count == 0 || c.Values.Count > MaxValuesPerCondition) issues.Add(new ValidationIssue("RULE_VALUES_INVALID", p + "." + c.Field, "Condition values count out of range."));
                if (c.Op == "between" && c.Values.Count != 2) issues.Add(new ValidationIssue("RULE_VALUES_INVALID", p + "." + c.Field, "between needs exactly two values."));
                if (c.Field is "gross" or "net" && c.Values.Any(v => !DecimalText.TryParseStrict(v, out _))) issues.Add(new ValidationIssue("RULE_VALUES_INVALID", p + "." + c.Field, "Numeric values required."));
                if (c.Field == "direction" && c.Values.Any(v => v is not ("incoming" or "outgoing"))) issues.Add(new ValidationIssue("RULE_VALUES_INVALID", p + ".direction", "Direction must be incoming or outgoing."));
            }
            if (r.Posting.Count < 2) issues.Add(new ValidationIssue("RULE_POSTING_INVALID", p, "Posting needs at least one debit and one credit line."));
            foreach (var l in r.Posting)
            {
                if (!chart.IsActive(l.Account)) issues.Add(new ValidationIssue("RULE_ACCOUNT_NOT_IN_CHART", p, "Account is not an active account in the approved chart."));
                if (l.Side is not ("Dr" or "Cr")) issues.Add(new ValidationIssue("RULE_POSTING_INVALID", p, "Side must be Dr or Cr."));
                if (l.Amount is not ("net" or "vat" or "gross")) issues.Add(new ValidationIssue("RULE_POSTING_INVALID", p, "Amount must be net, vat or gross."));
            }
            if (r.Posting.Count >= 2 && !StructurallyBalanced(r.Posting)) issues.Add(new ValidationIssue("RULE_POSTING_UNBALANCED", p, "Debits and credits are not balanced by construction (net+vat=gross)."));
        }
        return issues;
    }

    /// <summary>Checks balance symbolically: Σ Dr − Σ Cr must be zero given gross = net + vat.</summary>
    private static bool StructurallyBalanced(IReadOnlyList<PostingTemplateLine> lines)
    {
        int net = 0, vat = 0;
        foreach (var l in lines)
        {
            var s = l.Side == "Dr" ? 1 : -1;
            switch (l.Amount)
            {
                case "net": net += s; break;
                case "vat": vat += s; break;
                case "gross": net += s; vat += s; break;
            }
        }
        return net == 0 && vat == 0;
    }

    public static RuleOutcome Evaluate(IReadOnlyList<RuleDefinition> rules, RuleFacts facts)
    {
        var matched = rules.Where(r => r.Conditions.All(c => ConditionHolds(c, facts))).OrderByDescending(r => r.Priority).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
        if (matched.Count == 0) return new RuleOutcome(RuleOutcomeKind.NoMatch, null, [], "NO_RULE_MATCHED", []);
        var top = matched.Where(r => r.Priority == matched[0].Priority).ToList();
        var keys = matched.Select(m => m.Key).ToList();
        if (top.Count > 1 && top.Select(t => PostingSignature(t.Posting)).Distinct().Count() > 1)
            return new RuleOutcome(RuleOutcomeKind.Conflict, null, [], "CONFLICTING_RULES_SAME_PRIORITY", keys);
        var rule = top[0];
        if (facts.Net is null || facts.Vat is null || facts.Gross is null)
            return new RuleOutcome(RuleOutcomeKind.ValidationFailed, rule.Key, [], "AMOUNTS_MISSING", keys);
        if (facts.Net.Value + facts.Vat.Value != facts.Gross.Value)
            return new RuleOutcome(RuleOutcomeKind.ValidationFailed, rule.Key, [], "SOURCE_TOTALS_INCONSISTENT", keys);
        var lines = rule.Posting.Select(l => new PostingLine(l.Account, l.Side, l.Amount switch
        {
            "net" => facts.Net.Value,
            "vat" => facts.Vat.Value,
            _ => facts.Gross.Value,
        })).Where(l => l.Amount != 0).ToList();
        var dr = lines.Where(l => l.Side == "Dr").Sum(l => l.Amount);
        var cr = lines.Where(l => l.Side == "Cr").Sum(l => l.Amount);
        if (dr != cr) return new RuleOutcome(RuleOutcomeKind.ValidationFailed, rule.Key, [], "POSTING_UNBALANCED", keys);
        return new RuleOutcome(RuleOutcomeKind.Proposal, rule.Key, lines, "RULE_MATCHED", keys);
    }

    private static string PostingSignature(IReadOnlyList<PostingTemplateLine> p) => string.Join(";", p.OrderBy(l => l.Account, StringComparer.Ordinal).ThenBy(l => l.Side, StringComparer.Ordinal).Select(l => $"{l.Account}:{l.Side}:{l.Amount}"));

    private static bool ConditionHolds(RuleCondition c, RuleFacts f)
    {
        switch (c.Field)
        {
            case "direction":
                var d = f.Direction switch { DocumentDirection.Incoming => "incoming", DocumentDirection.Outgoing => "outgoing", _ => null };
                return d is not null && c.Values.Contains(d);
            case "counterpartyNip":
                var nip = Nip.Normalize(f.CounterpartyNip);
                return nip is not null && c.Values.Select(Nip.Normalize).Contains(nip);
            case "documentType":
                return f.DocumentType is not null && c.Values.Contains(f.DocumentType, StringComparer.Ordinal);
            case "currency":
                return f.Currency is not null && c.Values.Contains(f.Currency, StringComparer.Ordinal);
            case "gross":
            case "net":
                var v = c.Field == "gross" ? f.Gross : f.Net;
                if (v is null) return false; // unknown never satisfies a numeric condition
                var vals = c.Values.Select(x => decimal.Parse(x, CultureInfo.InvariantCulture)).ToList();
                return c.Op switch
                {
                    "gte" => v.Value >= vals[0],
                    "lte" => v.Value <= vals[0],
                    "between" => v.Value >= vals[0] && v.Value <= vals[1],
                    _ => false,
                };
            case "lineDescription":
                return f.LineDescriptions.Any(ld => c.Values.Any(val => c.Op == "contains"
                    ? ld.Contains(val, StringComparison.OrdinalIgnoreCase)
                    : ld.StartsWith(val, StringComparison.OrdinalIgnoreCase)));
            default:
                return false;
        }
    }
}

public sealed record GoldLabel(IReadOnlyList<PostingLine> Lines);

public sealed record SimulationItem(string DocumentId, RuleFacts Facts, GoldLabel? Gold);

public sealed record SimulationRow(string DocumentId, RuleOutcome Candidate, RuleOutcome? Baseline, bool Changed, string? GoldVerdict);

public sealed record SimulationReport(
    int Total,
    int Proposals,
    int Abstentions,
    int Conflicts,
    int Changed,
    int GoldEvaluated,
    int GoldCorrect,
    int GoldIncorrect,
    decimal? Precision,
    decimal Coverage,
    IReadOnlyList<SimulationRow> Rows,
    string ReportHash);

/// <summary>Historical replay of a candidate rule set against a snapshot, compared with the active baseline and reviewed gold labels.
/// Historical postings are only treated as gold when explicitly marked reviewed by an accountant.</summary>
public static class RuleSimulator
{
    public static SimulationReport Simulate(IReadOnlyList<RuleDefinition> candidate, IReadOnlyList<RuleDefinition>? baseline, IEnumerable<SimulationItem> items)
    {
        var rows = new List<SimulationRow>();
        foreach (var item in items.OrderBy(i => i.DocumentId, StringComparer.Ordinal))
        {
            var c = RuleEngine.Evaluate(candidate, item.Facts);
            var b = baseline is null ? null : RuleEngine.Evaluate(baseline, item.Facts);
            var changed = b is not null && Signature(c) != Signature(b);
            string? verdict = null;
            if (item.Gold is not null)
            {
                verdict = c.Kind != RuleOutcomeKind.Proposal ? "ABSTAINED" : SameLines(c.Lines, item.Gold.Lines) ? "CORRECT" : "INCORRECT";
            }
            rows.Add(new SimulationRow(item.DocumentId, c, b, changed, verdict));
        }
        var proposals = rows.Count(r => r.Candidate.Kind == RuleOutcomeKind.Proposal);
        var goldEval = rows.Count(r => r.GoldVerdict is "CORRECT" or "INCORRECT");
        var correct = rows.Count(r => r.GoldVerdict == "CORRECT");
        var report = new SimulationReport(
            rows.Count,
            proposals,
            rows.Count(r => r.Candidate.Kind is RuleOutcomeKind.NoMatch or RuleOutcomeKind.ValidationFailed),
            rows.Count(r => r.Candidate.Kind == RuleOutcomeKind.Conflict),
            rows.Count(r => r.Changed),
            goldEval,
            correct,
            goldEval - correct,
            goldEval == 0 ? null : Math.Round((decimal)correct / goldEval, 4),
            rows.Count == 0 ? 0 : Math.Round((decimal)proposals / rows.Count, 4),
            rows,
            Hashing.StableKey(rows.Select(r => r.DocumentId + "=" + Signature(r.Candidate)).ToArray()));
        return report;
    }

    private static string Signature(RuleOutcome o) =>
        o.Kind + "|" + o.RuleKey + "|" + string.Join(";", o.Lines.OrderBy(l => l.Account, StringComparer.Ordinal).ThenBy(l => l.Side, StringComparer.Ordinal)
            .Select(l => $"{l.Account}:{l.Side}:{l.Amount.ToString(CultureInfo.InvariantCulture)}"));

    private static bool SameLines(IReadOnlyList<PostingLine> a, IReadOnlyList<PostingLine> b) =>
        Signature(new RuleOutcome(RuleOutcomeKind.Proposal, null, a, "", [])) == Signature(new RuleOutcome(RuleOutcomeKind.Proposal, null, b, "", []));
}

/// <summary>Explicit per-company automation policy. Default is disabled. Auto-approval is only possible for low-risk rules, within the
/// configured amount cap, with complete coverage and no open Guard findings on the document. Everything else routes to review.</summary>
public sealed record AutomationPolicy(bool Enabled, decimal MaxGrossForAutoApproval, bool RequireCompleteCoverage = true, bool RequireNoOpenFindings = true)
{
    public static readonly AutomationPolicy Disabled = new(false, 0m);

    public (bool AutoApprove, string Reason) Decide(RuleOutcome outcome, RuleDefinition? rule, decimal? gross, bool coverageComplete, bool hasOpenFindings)
    {
        if (!Enabled) return (false, "POLICY_DISABLED");
        if (outcome.Kind != RuleOutcomeKind.Proposal || rule is null) return (false, "NOT_A_PROPOSAL");
        if (!rule.LowRisk) return (false, "RULE_NOT_LOW_RISK");
        if (gross is null || Math.Abs(gross.Value) > MaxGrossForAutoApproval) return (false, "AMOUNT_ABOVE_CAP");
        if (RequireCompleteCoverage && !coverageComplete) return (false, "COVERAGE_INCOMPLETE");
        if (RequireNoOpenFindings && hasOpenFindings) return (false, "OPEN_FINDINGS");
        return (true, "WITHIN_POLICY");
    }
}
