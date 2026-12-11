using InvoiceOS.Api.Http;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Automate;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Guard;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Features.Platform;
using InvoiceOS.Infrastructure.Gateways;

namespace InvoiceOS.Api.Endpoints;

public sealed record CreateOfficeRequest(string Name, string? Nip, bool Demo, string PlanCode);
public sealed record AcceptInvitationRequest(string Token);
public sealed record InviteRequest(string Email, string Role, IReadOnlyList<GrantRequest>? Grants);
public sealed record KillSwitchRequest(bool On, string? Reason);
public sealed record CreateCompanyRequest(string Name, string Nip, bool Demo);
public sealed record CheckoutRequest(string PlanCode);
public sealed record CheckoutResponse(string Url, string Provider, string Mode);
public sealed record WebhookResponse(string Result, string? Reason);
public sealed record PlanDto(string Code, string Name, decimal MonthlyNetPln, int MaxActiveCompanies, int IncludedDocumentsPerMonth, int MaxUsers, bool BillingModule,
    bool AutomationModule, string CatalogVersion);
public sealed record TodayDto(IReadOnlyList<CompanyDto> Companies, IReadOnlyList<FindingCount> FindingCounts, IReadOnlyList<ApprovalDto> PendingApprovals,
    IReadOnlyList<AttentionItem> Attention, IReadOnlyList<OnboardingStep> Onboarding, SubscriptionDto Subscription);

public static class OfficeEndpoints
{
    public static void MapOfficeEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/me", (RequestScope u, IdentityService id, CancellationToken ct) => id.MeAsync(u.UserId, ct)).WithTags("Office");

        api.MapGet("/system/capabilities", (GatewayOptions gw, IServiceProvider sp, AiSuggestionService ai) =>
        {
            var payments = sp.GetService<IPaymentProvider>();
            return new List<CapabilityStatus>
            {
                new("ksef.read", "GATEWAY", !string.IsNullOrWhiteSpace(gw.ReadBaseUrl), string.IsNullOrWhiteSpace(gw.ReadBaseUrl) ? "Bramka odczytu KSeF nie jest skonfigurowana." : null),
                new("ksef.write", "GATEWAY", !string.IsNullOrWhiteSpace(gw.WriteBaseUrl), string.IsNullOrWhiteSpace(gw.WriteBaseUrl) ? "Bramka zapisu KSeF nie jest skonfigurowana." : null),
                new("ksef.live_credentials", "LIVE", false, "Brak poświadczeń KSeF TEST/PROD w tym środowisku — dostępny symulator DEMO."),
                new("payments", payments?.Mode.ToString().ToUpperInvariant() ?? "DISABLED", payments is not null,
                    payments is null ? "Dostawca płatności nie jest skonfigurowany." : payments.Mode == AdapterMode.Demo ? "Tylko płatności DEMO (syntetyczne) dla biur DEMO." : null),
                new("ai.private", "PRIVATE", ai.PrivateAvailable, ai.PrivateAvailable ? null : "Prywatny model AI nie jest skonfigurowany."),
                new("ai.demo", "MOCK_DEMO", true, "Model DEMO tylko dla firm DEMO."),
                new("erp.vendor_formats", "DISABLED", false, "Formaty producentów ERP wymagają licencjonowanej specyfikacji — obsługiwany jest format neutralny invoiceos.erp-neutral/1."),
                new("bank.formats", "LIVE", true, "camt.053 (zaksięgowane wpisy) i neutralny CSV; bez inicjowania płatności."),
                new("ksef.offline_qr_code_ii", "DISABLED", false, "KOD II wymaga certyfikatu offline — niedostępny."),
            };
        }).WithTags("Office");

        api.MapGet("/plans", () => PlanCatalog.All.Select(p => new PlanDto(p.Code, p.Name, p.MonthlyNetPln, p.MaxActiveCompanies, p.IncludedDocumentsPerMonth, p.MaxUsers,
            p.BillingModule, p.AutomationModule, PlanCatalog.Version)).ToList()).AllowAnonymous().WithTags("Office");

        api.MapPost("/offices", async (CreateOfficeRequest r, RequestScope u, OfficeService offices, CancellationToken ct) =>
            new IdResponse(await offices.CreateOfficeAsync(u.UserId, r.Name, r.Nip, r.Demo, r.PlanCode, ct))).WithTags("Office");

        api.MapPost("/invitations/accept", async (AcceptInvitationRequest r, RequestScope u, OfficeService offices, CancellationToken ct) =>
            new IdResponse(await offices.AcceptInvitationAsync(u.UserId, r.Token, ct))).WithTags("Office").RequireRateLimiting("auth");

        // Signed payment webhooks: no cookie, no CSRF; signature over the exact raw body.
        app.MapPost("/api/webhooks/payments/demo", async (HttpRequest req, IServiceProvider sp, WebhookService hooks, TimeProvider time, CancellationToken ct) =>
        {
            var provider = sp.GetService<IPaymentProvider>();
            if (provider is null || provider.Mode != AdapterMode.Demo) return Results.NotFound();
            if (req.ContentLength is > 65536) return Results.StatusCode(413);
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ct);
            if (ms.Length > 65536) return Results.StatusCode(413);
            var headers = req.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            var outcome = await hooks.ProcessAsync(provider, ms.ToArray(), headers, time.GetUtcNow(), ct);
            // IN_PROGRESS: another delivery of the same event is being processed; 409 makes the provider retry later instead of dropping it.
            return outcome.Result switch
            {
                "REJECTED" => Results.BadRequest(new WebhookResponse(outcome.Result, outcome.Reason)),
                "IN_PROGRESS" => Results.Conflict(new WebhookResponse(outcome.Result, outcome.Reason)),
                _ => Results.Ok(new WebhookResponse(outcome.Result, outcome.Reason)),
            };
        }).AllowAnonymous().RequireRateLimiting("webhook").WithTags("Webhooks").Produces<WebhookResponse>();

        var o = api.MapGroup("/o/{officeId:guid}").WithTags("Office");

        o.MapGet("/today", async (Guid officeId, RequestScope u, CompanyService companies, FindingService findings, ApprovalService approvals, TodayService today,
            OfficeService offices, SubscriptionService subs, CancellationToken ct) => await u.Run(officeId, async s => new TodayDto(
                await companies.ListAsync(s),
                (await findings.CountsAsync(s)).Select(x => new FindingCount(x.Severity, x.Status, x.Count)).ToList(),
                await approvals.ListAsync(s, null, "PENDING"),
                await today.AttentionAsync(s),
                await offices.OnboardingAsync(s),
                await subs.GetAsync(s)), ct));

        o.MapGet("/onboarding", (Guid officeId, RequestScope u, OfficeService offices, CancellationToken ct) => u.Run(officeId, offices.OnboardingAsync, ct));
        o.MapGet("/members", (Guid officeId, RequestScope u, OfficeService offices, CancellationToken ct) => u.Run(officeId, offices.MembersAsync, ct));
        o.MapGet("/invitations", (Guid officeId, RequestScope u, OfficeService offices, CancellationToken ct) => u.Run(officeId, offices.InvitationsAsync, ct));
        o.MapPost("/invitations", (Guid officeId, InviteRequest r, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Run(officeId, s => offices.InviteAsync(s, r.Email, ParseRole(r.Role), r.Grants ?? []), ct));
        o.MapDelete("/invitations/{id:guid}", (Guid officeId, Guid id, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Do(officeId, s => offices.RevokeInvitationAsync(s, id), ct));
        o.MapDelete("/members/{userId:guid}", (Guid officeId, Guid userId, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Do(officeId, s => offices.RevokeMemberAsync(s, userId), ct));
        o.MapPut("/members/{userId:guid}/grants", (Guid officeId, Guid userId, GrantRequest r, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Do(officeId, s => offices.SetGrantAsync(s, userId, r), ct));
        o.MapPost("/kill-switch", (Guid officeId, KillSwitchRequest r, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Do(officeId, s => offices.SetOfficeKillSwitchAsync(s, r.On, r.Reason), ct)).WithTags("Security");
        o.MapPost("/security/data-key/rotate", (Guid officeId, RequestScope u, OfficeService offices, CancellationToken ct) =>
            u.Run(officeId, offices.RotateDataKeyAsync, ct)).WithTags("Security");

        o.MapGet("/support-requests", (Guid officeId, RequestScope u, SupportService support, CancellationToken ct) => u.Run(officeId, support.ListAsync, ct))
            .WithTags("Support");
        o.MapPost("/support-requests", async (Guid officeId, SupportRequestCreate r, RequestScope u, SupportService support, CancellationToken ct) =>
            new IdResponse(await u.Run(officeId, s => support.CreateAsync(s, r), ct))).WithTags("Support");

        o.MapGet("/subscription", (Guid officeId, RequestScope u, SubscriptionService subs, CancellationToken ct) => u.Run(officeId, subs.GetAsync, ct));
        o.MapGet("/usage", (Guid officeId, RequestScope u, SubscriptionService subs, CancellationToken ct) => u.Run(officeId, subs.UsageAsync, ct));
        o.MapPost("/subscription/checkout", async (Guid officeId, CheckoutRequest r, RequestScope u, IServiceProvider sp, CancellationToken ct) =>
        {
            var ctx = await u.ContextAsync(officeId, ct);
            ctx.RequireOffice(Permission.OfficeBillingManage);
            _ = PlanCatalog.Get(r.PlanCode);
            var provider = sp.GetService<IPaymentProvider>() ?? throw new AppException(AppErrorKind.Unavailable, "PAYMENTS_UNAVAILABLE", "Płatności nie są skonfigurowane.");
            if (provider.Mode == AdapterMode.Demo)
            {
                var demo = await u.Run(officeId, s => s.ExecuteScalarAsync<bool>("SELECT is_demo FROM app.offices WHERE id = app.tenant_id()"), ct);
                if (!demo) throw new AppException(AppErrorKind.Unavailable, "PAYMENTS_UNAVAILABLE", "Dla tego biura nie skonfigurowano dostawcy płatności.");
            }
            return new CheckoutResponse(await provider.CreateCheckoutAsync(officeId, r.PlanCode, "/plans", ct), provider.Name, provider.Mode.ToString().ToUpperInvariant());
        }).WithTags("Plans");

        // DEMO hosted checkout completion: builds a synthetic signed event and sends it through the same webhook path.
        o.MapPost("/subscription/demo-complete", async (Guid officeId, CheckoutRequest r, RequestScope u, IServiceProvider sp, WebhookService hooks, TimeProvider time,
            CancellationToken ct) =>
        {
            var ctx = await u.ContextAsync(officeId, ct);
            ctx.RequireOffice(Permission.OfficeBillingManage);
            if (sp.GetService<IPaymentProvider>() is not DemoPaymentProvider demo) throw new AppException(AppErrorKind.Unavailable, "PAYMENTS_UNAVAILABLE", "Płatności DEMO nie są skonfigurowane.");
            _ = PlanCatalog.Get(r.PlanCode);
            var now = time.GetUtcNow();
            var body = demo.BuildEvent(officeId, "customer.subscription.updated", "active", r.PlanCode, now.AddMonths(1), now, out var sig);
            var res = await hooks.ProcessAsync(demo, body, new Dictionary<string, string> { ["Demo-Signature"] = sig }, now, ct);
            return new WebhookResponse(res.Result, res.Reason);
        }).WithTags("Plans");

        o.MapGet("/companies", (Guid officeId, RequestScope u, CompanyService companies, CancellationToken ct) => u.Run(officeId, companies.ListAsync, ct)).WithTags("Companies");
        o.MapPost("/companies", (Guid officeId, CreateCompanyRequest r, RequestScope u, CompanyService companies, CancellationToken ct) =>
            u.Create(officeId, s => companies.CreateAsync(s, r.Name, r.Nip, r.Demo), ct)).WithTags("Companies");

        var c = o.MapGroup("/c/{companyId:guid}").WithTags("Companies");
        c.MapPost("/archive", (Guid officeId, Guid companyId, RequestScope u, CompanyService companies, CancellationToken ct) => u.Do(officeId, s => companies.ArchiveAsync(s, companyId), ct));
        c.MapGet("/settings", (Guid officeId, Guid companyId, RequestScope u, CompanyService companies, CancellationToken ct) => u.Run(officeId, s => companies.SettingsAsync(s, companyId), ct));
        c.MapPut("/settings", (Guid officeId, Guid companyId, CompanyService.SettingsUpdate r, RequestScope u, CompanyService companies, AiSuggestionService ai, CancellationToken ct) =>
            u.Do(officeId, s => companies.UpdateSettingsAsync(s, companyId, r, demoAiAvailable: true, privateAiAvailable: ai.PrivateAvailable), ct));
        c.MapPut("/seller", (Guid officeId, Guid companyId, SellerProfileUpdate r, RequestScope u, CompanyService companies, CancellationToken ct) =>
            u.Do(officeId, s => companies.UpdateSellerAsync(s, companyId, r), ct));
        c.MapPost("/kill-switch", (Guid officeId, Guid companyId, KillSwitchRequest r, RequestScope u, CompanyService companies, CancellationToken ct) =>
            u.Do(officeId, s => companies.SetKillSwitchAsync(s, companyId, r.On, r.Reason), ct)).WithTags("Security");
    }

    private static OfficeRole ParseRole(string role) => Enum.TryParse<OfficeRole>(role, ignoreCase: false, out var r) && Enum.IsDefined(r)
        ? r : throw AppException.Invalid("ROLE_INVALID", "Nieznana rola.");
}
