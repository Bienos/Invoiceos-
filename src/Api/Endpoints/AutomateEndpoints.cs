using InvoiceOS.Api.Http;
using Microsoft.AspNetCore.Mvc;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Features.Automate;

namespace InvoiceOS.Api.Endpoints;

public sealed record ChartDraftRequest(IReadOnlyList<ChartAccountInput> Accounts);
public sealed record ReasonRequest(string? Reason);
public sealed record ProposalOutcome(Guid Id, string Outcome);

public static class AutomateEndpoints
{
    public static void MapAutomateEndpoints(this WebApplication app)
    {
        var o = app.MapGroup("/api/o/{officeId:guid}").WithTags("Automations");
        o.MapGet("/approvals", (Guid officeId, Guid? companyId, string? status, RequestScope u, ApprovalService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId, status), ct));

        var c = app.MapGroup("/api/o/{officeId:guid}/c/{companyId:guid}");
        var a = c.MapGroup("").WithTags("Accounting");
        a.MapGet("/charts", (Guid officeId, Guid companyId, RequestScope u, ChartService svc, CancellationToken ct) => u.Run(officeId, s => svc.ListAsync(s, companyId), ct));
        a.MapGet("/charts/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, ChartService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        a.MapPost("/charts", (Guid officeId, Guid companyId, ChartDraftRequest r, RequestScope u, ChartService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateDraftAsync(s, companyId, r.Accounts ?? [], "MANUAL"), ct));
        a.MapPost("/charts/csv", async (Guid officeId, Guid companyId, IFormFile file, RequestScope u, ChartService svc, CancellationToken ct) =>
        {
            if (file.Length is 0 or > ChartService.MaxCsvBytes) throw AppException.Invalid("FILE_SIZE_INVALID", "Plik planu kont jest pusty lub za duży (maks. 5 MB).");
            await using var fs = file.OpenReadStream();
            var accounts = ChartService.ParseCsv(fs);
            return await u.Create(officeId, s => svc.CreateDraftAsync(s, companyId, accounts, "IMPORT_CSV"), ct);
        }).DisableAntiforgery() // validated by the global CSRF middleware (header token) before model binding
          .WithMetadata(new RequestSizeLimitAttribute(ChartService.MaxCsvBytes + 64 * 1024)).RequireRateLimiting("upload");
        a.MapPost("/charts/{id:guid}/submit", (Guid officeId, Guid companyId, Guid id, ReasonRequest r, RequestScope u, ChartService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestApprovalAsync(s, companyId, id, r.Reason), ct));

        var r = c.MapGroup("").WithTags("Automations");
        r.MapGet("/rule-sets", (Guid officeId, Guid companyId, RequestScope u, RuleSetService svc, CancellationToken ct) => u.Run(officeId, s => svc.ListAsync(s, companyId), ct));
        r.MapGet("/rule-sets/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        r.MapPost("/rule-sets", (Guid officeId, Guid companyId, RuleSetDraft d, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateDraftAsync(s, companyId, d), ct));
        r.MapPut("/rule-sets/{id:guid}", (Guid officeId, Guid companyId, Guid id, RuleSetDraft d, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.UpdateDraftAsync(s, companyId, id, d), ct));
        r.MapPost("/rule-sets/{id:guid}/simulate", (Guid officeId, Guid companyId, Guid id, SimulationRequest q, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.SimulateAsync(s, companyId, id, q), ct));
        r.MapGet("/rule-sets/{id:guid}/simulations", (Guid officeId, Guid companyId, Guid id, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.SimulationsAsync(s, companyId, id), ct));
        r.MapPost("/rule-sets/{id:guid}/submit", (Guid officeId, Guid companyId, Guid id, SubmitRuleSetRequest q, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.SubmitAsync(s, companyId, id, q), ct));
        r.MapPost("/rule-sets/{id:guid}/rollback", (Guid officeId, Guid companyId, Guid id, ReasonRequest q, RequestScope u, RuleSetService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestRollbackAsync(s, companyId, id, q.Reason), ct));

        r.MapPost("/approvals/{id:guid}/decide", (Guid officeId, Guid companyId, Guid id, ApprovalDecision d, RequestScope u, ApprovalWorkflow svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.DecideAsync(s, companyId, id, d), ct));
        r.MapPost("/automation-policy", (Guid officeId, Guid companyId, AutomationPolicyRequest q, RequestScope u, ApprovalWorkflow svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestAutomationPolicyAsync(s, companyId, q), ct));
        r.MapPost("/production-sends", (Guid officeId, Guid companyId, ProductionSendsRequest q, RequestScope u, ApprovalWorkflow svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestProductionSendsAsync(s, companyId, q), ct)).WithTags("Billing");

        var p = c.MapGroup("/postings").WithTags("Accounting");
        p.MapPost("/apply", (Guid officeId, Guid companyId, ApplyRulesRequest q, RequestScope u, PostingService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestApplyAsync(s, companyId, q), ct));
        p.MapGet("", (Guid officeId, Guid companyId, string? status, string? mode, string? cursor, int? size, RequestScope u, PostingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId, status, mode ?? "ACTIVE", cursor, size), ct));
        p.MapPost("/decide", async (Guid officeId, Guid companyId, BulkProposalRequest q, RequestScope u, PostingService svc, CancellationToken ct) =>
            (await u.Run(officeId, s => svc.DecideAsync(s, companyId, q), ct)).Select(x => new ProposalOutcome(x.Id, x.Outcome)).ToList());
        p.MapPost("/exports", (Guid officeId, Guid companyId, RequestScope u, PostingService svc, CancellationToken ct) => u.Run(officeId, s => svc.ExportAsync(s, companyId), ct));
        p.MapGet("/exports", (Guid officeId, Guid companyId, RequestScope u, PostingService svc, CancellationToken ct) => u.Run(officeId, s => svc.ExportsAsync(s, companyId), ct));
        p.MapGet("/exports/{id:guid}/download", (Guid officeId, Guid companyId, Guid id, RequestScope u, PostingService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                await svc.DownloadExportAsync(s, companyId, id, output);
                return ("text/csv", $"dekrety-{id:N}.csv");
            }, ct)).Produces(200, contentType: "text/csv");
    }
}
