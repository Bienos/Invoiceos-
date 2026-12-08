using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Rules;
using Xunit;

namespace InvoiceOS.UnitTests.Rules;

public class RuleEngineTests
{
    internal static readonly ChartOfAccounts Chart = new(Guid.NewGuid(), new Dictionary<string, ChartAccount>
    {
        ["402-01"] = new("402-01", "Usługi obce", true),
        ["221-01"] = new("221-01", "VAT naliczony", true),
        ["202-01"] = new("202-01", "Rozrachunki z dostawcami", true),
        ["401-01"] = new("401-01", "Materiały", true),
        ["999-00"] = new("999-00", "Zamknięte", false),
    });

    internal static RuleDefinition Rule(string key, int priority = 10, bool lowRisk = true, string costAccount = "402-01", string nip = "9900000000") => new(
        key, key, priority,
        [new RuleCondition("direction", "eq", ["incoming"]), new RuleCondition("counterpartyNip", "eq", [nip])],
        [new PostingTemplateLine(costAccount, "Dr", "net"), new PostingTemplateLine("221-01", "Dr", "vat"), new PostingTemplateLine("202-01", "Cr", "gross")],
        lowRisk);

    private static RuleFacts Facts(decimal? net = 100m, decimal? vat = 23m, decimal? gross = 123m, string nip = "9900000000") =>
        new(DocumentDirection.Incoming, nip, "VAT", "PLN", net, vat, gross, ["Usługa sprzątania"]);

    [Fact]
    public void Valid_rule_produces_balanced_posting()
    {
        Assert.Empty(RuleEngine.Validate([Rule("r1")], Chart));
        var o = RuleEngine.Evaluate([Rule("r1")], Facts());
        Assert.Equal(RuleOutcomeKind.Proposal, o.Kind);
        Assert.Equal(123m, o.Lines.Where(l => l.Side == "Dr").Sum(l => l.Amount));
        Assert.Equal(123m, o.Lines.Where(l => l.Side == "Cr").Sum(l => l.Amount));
    }

    [Fact]
    public void Unknown_or_inactive_accounts_unbalanced_and_unknown_fields_are_rejected()
    {
        var bad = Rule("r1", costAccount: "999-00");
        Assert.Contains(RuleEngine.Validate([bad], Chart), i => i.Code == "RULE_ACCOUNT_NOT_IN_CHART");
        var unbalanced = bad with { Posting = [new PostingTemplateLine("402-01", "Dr", "gross"), new PostingTemplateLine("202-01", "Cr", "net")] };
        Assert.Contains(RuleEngine.Validate([unbalanced], Chart), i => i.Code == "RULE_POSTING_UNBALANCED");
        var field = Rule("r2") with { Conditions = [new RuleCondition("eval", "eq", ["1"])] };
        Assert.Contains(RuleEngine.Validate([field], Chart), i => i.Code == "RULE_FIELD_UNKNOWN");
    }

    [Fact]
    public void Conflict_at_same_priority_is_never_auto_resolved()
    {
        var o = RuleEngine.Evaluate([Rule("a"), Rule("b", costAccount: "401-01")], Facts());
        Assert.Equal(RuleOutcomeKind.Conflict, o.Kind);
        var higher = RuleEngine.Evaluate([Rule("a", priority: 20), Rule("b", costAccount: "401-01")], Facts());
        Assert.Equal("a", higher.RuleKey);
    }

    [Fact]
    public void Missing_or_inconsistent_source_totals_abstain()
    {
        Assert.Equal("AMOUNTS_MISSING", RuleEngine.Evaluate([Rule("a")], Facts(vat: null)).ReasonCode);
        Assert.Equal("SOURCE_TOTALS_INCONSISTENT", RuleEngine.Evaluate([Rule("a")], Facts(gross: 124m)).ReasonCode);
    }

    [Fact]
    public void Simulation_reports_regression_diff_and_gold_precision()
    {
        var baseline = new[] { Rule("a") };
        var candidate = new[] { Rule("a", costAccount: "401-01") };
        var gold = new GoldLabel([new PostingLine("402-01", "Dr", 100m), new PostingLine("221-01", "Dr", 23m), new PostingLine("202-01", "Cr", 123m)]);
        var items = new[]
        {
            new SimulationItem("d1", Facts(), gold),
            new SimulationItem("d2", Facts(nip: "1111111111"), null),
        };
        var rep = RuleSimulator.Simulate(candidate, baseline, items);
        Assert.Equal(1, rep.Changed);
        Assert.Equal(1, rep.GoldIncorrect);
        Assert.Equal(0m, rep.Precision);
        Assert.Equal(0.5m, rep.Coverage);
        var same = RuleSimulator.Simulate(baseline, baseline, items);
        Assert.Equal(0, same.Changed);
        Assert.Equal(1m, same.Precision);
        Assert.Equal(same.ReportHash, RuleSimulator.Simulate(baseline, baseline, items.Reverse()).ReportHash);
    }

    [Fact]
    public void Automation_policy_defaults_to_review()
    {
        var o = RuleEngine.Evaluate([Rule("a")], Facts());
        Assert.False(AutomationPolicy.Disabled.Decide(o, Rule("a"), 123m, true, false).AutoApprove);
        var p = new AutomationPolicy(true, 500m);
        Assert.True(p.Decide(o, Rule("a"), 123m, true, false).AutoApprove);
        Assert.Equal("AMOUNT_ABOVE_CAP", p.Decide(o, Rule("a"), 900m, true, false).Reason);
        Assert.Equal("COVERAGE_INCOMPLETE", p.Decide(o, Rule("a"), 123m, false, false).Reason);
        Assert.Equal("OPEN_FINDINGS", p.Decide(o, Rule("a"), 123m, true, true).Reason);
        Assert.Equal("RULE_NOT_LOW_RISK", p.Decide(o, Rule("a", lowRisk: false), 123m, true, false).Reason);
    }

    [Fact]
    public void Rule_set_hash_is_order_independent()
    {
        Assert.Equal(RuleSetSerializer.ContentHash([Rule("a"), Rule("b")]), RuleSetSerializer.ContentHash([Rule("b"), Rule("a")]));
        var json = RuleSetSerializer.Serialize([Rule("a")]);
        Assert.Equal("a", RuleSetSerializer.Deserialize(json).Single().Key);
    }
}
