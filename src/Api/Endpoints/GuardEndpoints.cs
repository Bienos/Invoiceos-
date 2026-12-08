using InvoiceOS.Api.Http;
using InvoiceOS.Infrastructure.Features.Bank;
using InvoiceOS.Infrastructure.Features.Guard;
using Microsoft.AspNetCore.Mvc;

namespace InvoiceOS.Api.Endpoints;

public sealed record CommentRequest(string Comment);

public static class GuardEndpoints
{
    public static void MapGuardEndpoints(this WebApplication app)
    {
        var o = app.MapGroup("/api/o/{officeId:guid}").WithTags("Exceptions");
        o.MapGet("/findings", (Guid officeId, [AsParameters] FindingQuery q, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, q), ct));
        o.MapGet("/findings/counts", async (Guid officeId, RequestScope u, FindingService svc, CancellationToken ct) =>
            (await u.Run(officeId, svc.CountsAsync, ct)).Select(x => new Infrastructure.Features.Platform.FindingCount(x.Severity, x.Status, x.Count)).ToList());
        o.MapPost("/findings/bulk", (Guid officeId, BulkFindingRequest r, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.BulkAsync(s, r), ct));

        var c = app.MapGroup("/api/o/{officeId:guid}/c/{companyId:guid}");
        var f = c.MapGroup("").WithTags("Exceptions");
        f.MapGet("/findings/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        f.MapPost("/findings/{id:guid}/assign", (Guid officeId, Guid companyId, Guid id, FindingAssign r, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.AssignAsync(s, companyId, id, r), ct));
        f.MapPost("/findings/{id:guid}/comments", (Guid officeId, Guid companyId, Guid id, CommentRequest r, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.CommentAsync(s, companyId, id, r.Comment), ct));
        f.MapPost("/findings/{id:guid}/status", (Guid officeId, Guid companyId, Guid id, FindingStatusChange r, RequestScope u, FindingService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.SetStatusAsync(s, companyId, id, r), ct));

        var rc = c.MapGroup("").WithTags("Reconciliation");
        rc.MapPost("/recon-runs", (Guid officeId, Guid companyId, ReconRunRequest r, [FromHeader(Name = "Idempotency-Key")] string? key, RequestScope u, ReconService svc,
            CancellationToken ct) => u.Create(officeId, s => svc.StartRunAsync(s, companyId, r, key), ct));
        rc.MapGet("/recon-runs", (Guid officeId, Guid companyId, RequestScope u, ReconService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.RunsAsync(s, companyId), ct));

        var me = c.MapGroup("").WithTags("MonthEnd");
        me.MapGet("/month-end/{period}", (Guid officeId, Guid companyId, string period, RequestScope u, MonthEndService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ReadinessAsync(s, companyId, period), ct));
        me.MapPost("/month-end/{period}/reports", (Guid officeId, Guid companyId, string period, RequestScope u, MonthEndService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GenerateAsync(s, companyId, period), ct));
        me.MapGet("/month-end-reports", (Guid officeId, Guid companyId, RequestScope u, MonthEndService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ReportsAsync(s, companyId), ct));
        me.MapGet("/month-end-reports/{id:guid}/download", (Guid officeId, Guid companyId, Guid id, RequestScope u, MonthEndService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                await svc.DownloadAsync(s, companyId, id, output);
                return ("text/csv", $"zamkniecie-miesiaca-{id:N}.csv");
            }, ct)).Produces(200, contentType: "text/csv");

        var b = c.MapGroup("/bank").WithTags("Reconciliation");
        b.MapGet("/transactions", (Guid officeId, Guid companyId, string? status, DateOnly? from, DateOnly? to, string? cursor, int? size, RequestScope u, BankService svc,
            CancellationToken ct) => u.Run(officeId, s => svc.ListAsync(s, companyId, status, from, to, cursor, size), ct));
        b.MapGet("/statements", (Guid officeId, Guid companyId, RequestScope u, BankService svc, CancellationToken ct) => u.Run(officeId, s => svc.StatementsAsync(s, companyId), ct));
        b.MapGet("/transactions/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, BankService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        b.MapPost("/transactions/{id:guid}/confirm", (Guid officeId, Guid companyId, Guid id, RequestScope u, BankService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.ConfirmAsync(s, companyId, id), ct));
        b.MapPost("/transactions/{id:guid}/reject", (Guid officeId, Guid companyId, Guid id, RequestScope u, BankService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.RejectAsync(s, companyId, id), ct));
        b.MapPost("/transactions/{id:guid}/links", (Guid officeId, Guid companyId, Guid id, ManualLinkRequest r, RequestScope u, BankService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.ManualLinkAsync(s, companyId, id, r), ct));
        b.MapPost("/rematch", (Guid officeId, Guid companyId, RequestScope u, BankService svc, CancellationToken ct) => u.Run(officeId, s => svc.RematchAsync(s, companyId), ct));
    }
}
