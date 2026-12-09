using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Commercial;

/// <summary>Price points are hypotheses for validation (docs/perf/cost-model.md, docs/TAX_RULES.md), not validated demand. Net PLN monthly.</summary>
public sealed record Plan(string Code, string Name, decimal MonthlyNetPln, int MaxActiveCompanies, int IncludedDocumentsPerMonth, int MaxUsers, bool BillingModule, bool AutomationModule);

public static class PlanCatalog
{
    public const string Version = "PLANS-HYPOTHESIS-2026.1";
    /// <summary>Documented volume model: 300 processed documents per included company per month, pooled across the office.</summary>
    public const int DocumentsPerCompanyAllowance = 300;

    public static readonly IReadOnlyList<Plan> All =
    [
        new("START", "Start", 299m, 30, 30 * DocumentsPerCompanyAllowance, 5, true, false),
        new("BIURO", "Biuro", 599m, 100, 100 * DocumentsPerCompanyAllowance, 15, true, true),
        new("PRO", "Pro", 1199m, 300, 300 * DocumentsPerCompanyAllowance, 50, true, true),
    ];

    public static Plan Get(string code) => All.FirstOrDefault(p => p.Code == code) ?? throw new DomainException("PLAN_UNKNOWN", "Unknown plan.");

    public const int TrialDays = 14;
}

public enum SubscriptionStatus { Trialing = 1, Active = 2, PastDue = 3, Canceled = 4, Expired = 5 }

public sealed record SubscriptionState(SubscriptionStatus Status, string PlanCode, DateTimeOffset? TrialEndsAt, DateTimeOffset? CurrentPeriodEnd);

public enum Capability { Read = 1, Export = 2, Write = 3, BillingIssue = 4, Automation = 5 }

public sealed record EntitlementDecision(bool Allowed, string Reason);

/// <summary>Entitlements: read and export are always allowed (customers must be able to retrieve their data, also after
/// cancellation); writes require an active or trialing subscription within plan limits. Volume over allowance is reported, never
/// silently blocked mid-month for reads, and never billed automatically.</summary>
public static class Entitlements
{
    /// <param name="usersAfterAction">Seats in use after the action: active members plus open invitations (an invitation reserves a seat).</param>
    public static EntitlementDecision Check(SubscriptionState s, Capability cap, DateTimeOffset now, int activeCompanies, int companiesAfterAction = -1, int usersAfterAction = -1)
    {
        if (cap is Capability.Read or Capability.Export) return new(true, "ALWAYS_ALLOWED");
        var plan = PlanCatalog.Get(s.PlanCode);
        var live = s.Status switch
        {
            SubscriptionStatus.Active => true,
            SubscriptionStatus.Trialing => s.TrialEndsAt is { } t && t > now,
            SubscriptionStatus.PastDue => s.CurrentPeriodEnd is { } e && e.AddDays(7) > now, // grace period
            _ => false,
        };
        if (!live) return new(false, "SUBSCRIPTION_NOT_ACTIVE");
        if (cap == Capability.Automation && !plan.AutomationModule) return new(false, "PLAN_EXCLUDES_AUTOMATION");
        if (cap == Capability.BillingIssue && !plan.BillingModule) return new(false, "PLAN_EXCLUDES_BILLING");
        if (companiesAfterAction > plan.MaxActiveCompanies) return new(false, "PLAN_COMPANY_LIMIT");
        if (usersAfterAction > plan.MaxUsers) return new(false, "PLAN_USER_LIMIT");
        return new(true, "OK");
    }
}
