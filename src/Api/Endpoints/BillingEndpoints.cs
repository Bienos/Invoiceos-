using InvoiceOS.Api.Http;
using InvoiceOS.Infrastructure.Features.Billing;
using InvoiceOS.Infrastructure.Features.Platform;

namespace InvoiceOS.Api.Endpoints;

public sealed record CustomerUpdate(CustomerInput Customer, int Version, bool Active);
public sealed record CatalogItemUpdate(CatalogItemInput Item, int Version, bool Active);
public sealed record ActiveRequest(bool Active);
public sealed record InvoiceUpdate(InvoiceInput Invoice, int RowVersion);
public sealed record RowVersionRequest(int RowVersion);
public sealed record ApproveInvoiceRequest(string XmlSha256, int RowVersion);
public sealed record CancelInvoiceRequest(int RowVersion, string Reason);
public sealed record VersionResponse(int RowVersion);

public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this WebApplication app)
    {
        var c = app.MapGroup("/api/o/{officeId:guid}/c/{companyId:guid}").WithTags("Billing");

        c.MapGet("/customers", (Guid officeId, Guid companyId, string? search, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.CustomersAsync(s, companyId, search), ct));
        c.MapPost("/customers", (Guid officeId, Guid companyId, CustomerInput r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateCustomerAsync(s, companyId, r), ct));
        c.MapPut("/customers/{id:guid}", (Guid officeId, Guid companyId, Guid id, CustomerUpdate r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.UpdateCustomerAsync(s, companyId, id, r.Customer, r.Version, r.Active), ct));
        c.MapGet("/catalog", (Guid officeId, Guid companyId, RequestScope u, BillingMasterDataService svc, CancellationToken ct) => u.Run(officeId, s => svc.CatalogAsync(s, companyId), ct));
        c.MapPost("/catalog", (Guid officeId, Guid companyId, CatalogItemInput r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateCatalogItemAsync(s, companyId, r), ct));
        c.MapPut("/catalog/{id:guid}", (Guid officeId, Guid companyId, Guid id, CatalogItemUpdate r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.UpdateCatalogItemAsync(s, companyId, id, r.Item, r.Version, r.Active), ct));
        c.MapGet("/series", (Guid officeId, Guid companyId, RequestScope u, BillingMasterDataService svc, CancellationToken ct) => u.Run(officeId, s => svc.SeriesAsync(s, companyId), ct));
        c.MapPost("/series", (Guid officeId, Guid companyId, SeriesInput r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateSeriesAsync(s, companyId, r), ct));
        c.MapPost("/series/{id:guid}/active", (Guid officeId, Guid companyId, Guid id, ActiveRequest r, RequestScope u, BillingMasterDataService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.SetSeriesActiveAsync(s, companyId, id, r.Active), ct));

        c.MapGet("/invoices", (Guid officeId, Guid companyId, string? status, string? search, string? cursor, int? size, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId, status, search, cursor, size), ct));
        c.MapGet("/invoices/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        c.MapPost("/invoices", (Guid officeId, Guid companyId, InvoiceInput r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateDraftAsync(s, companyId, r), ct));
        c.MapPost("/invoices/corrections", (Guid officeId, Guid companyId, CorrectionInput r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateCorrectionAsync(s, companyId, r), ct));
        c.MapPut("/invoices/{id:guid}", async (Guid officeId, Guid companyId, Guid id, InvoiceUpdate r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            new VersionResponse(await u.Run(officeId, s => svc.UpdateDraftAsync(s, companyId, id, r.Invoice, r.RowVersion), ct)));
        c.MapPost("/invoices/{id:guid}/validate", (Guid officeId, Guid companyId, Guid id, RowVersionRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ValidateAsync(s, companyId, id, r.RowVersion), ct));
        c.MapPost("/invoices/{id:guid}/approve", (Guid officeId, Guid companyId, Guid id, ApproveInvoiceRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.ApproveAsync(s, companyId, id, r.XmlSha256, r.RowVersion), ct));
        c.MapPost("/invoices/{id:guid}/submit", (Guid officeId, Guid companyId, Guid id, RowVersionRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.SubmitAsync(s, companyId, id, r.RowVersion), ct));
        c.MapPost("/invoices/{id:guid}/offline", (Guid officeId, Guid companyId, Guid id, RowVersionRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.IssueOfflineAsync(s, companyId, id, r.RowVersion), ct));
        c.MapPost("/invoices/{id:guid}/cancel", (Guid officeId, Guid companyId, Guid id, CancelInvoiceRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.CancelAsync(s, companyId, id, r.RowVersion, r.Reason), ct));
        c.MapPost("/invoices/{id:guid}/resubmit", (Guid officeId, Guid companyId, Guid id, RowVersionRequest r, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.ResubmitAfterProvedAbsentAsync(s, companyId, id, r.RowVersion), ct));
        c.MapGet("/invoices/{id:guid}/xml", (Guid officeId, Guid companyId, Guid id, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                var (_, name) = await svc.DownloadXmlAsync(s, companyId, id, output);
                return ("application/xml", name);
            }, ct)).Produces(200, contentType: "application/xml");
        c.MapGet("/invoices/{id:guid}/upo", (Guid officeId, Guid companyId, Guid id, RequestScope u, InvoiceService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                await svc.DownloadUpoAsync(s, companyId, id, output);
                return ("application/xml", $"UPO-{id:N}.xml");
            }, ct)).Produces(200, contentType: "application/xml");

        c.MapGet("/recurring", (Guid officeId, Guid companyId, RequestScope u, RecurringService svc, CancellationToken ct) => u.Run(officeId, s => svc.ListAsync(s, companyId), ct));
        c.MapPost("/recurring", (Guid officeId, Guid companyId, RecurringInput r, RequestScope u, RecurringService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateAsync(s, companyId, r), ct));
        c.MapPost("/recurring/{id:guid}/active", (Guid officeId, Guid companyId, Guid id, ActiveRequest r, RequestScope u, RecurringService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.SetActiveAsync(s, companyId, id, r.Active), ct));
    }
}

public static class PlatformEndpoints
{
    public static void MapPlatformEndpoints(this WebApplication app)
    {
        var o = app.MapGroup("/api/o/{officeId:guid}").WithTags("Audit");
        o.MapGet("/audit", (Guid officeId, [Microsoft.AspNetCore.Http.AsParameters] AuditQuery q, RequestScope u, AuditService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, q), ct));
        o.MapPost("/audit/verify", (Guid officeId, RequestScope u, AuditService svc, CancellationToken ct) => u.Run(officeId, svc.VerifyAsync, ct));
        o.MapGet("/audit/export", (Guid officeId, DateTimeOffset from, DateTimeOffset to, RequestScope u, AuditService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                await svc.ExportCsvAsync(s, from, to, output);
                return ("text/csv", $"dziennik-audytu-{from:yyyyMMdd}-{to:yyyyMMdd}.csv");
            }, ct)).Produces(200, contentType: "text/csv");

        var c = app.MapGroup("/api/o/{officeId:guid}/c/{companyId:guid}");
        var e = c.MapGroup("/exports").WithTags("Exports");
        e.MapPost("", (Guid officeId, Guid companyId, DataExportRequest r, RequestScope u, DataExportService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestAsync(s, companyId, r), ct));
        e.MapGet("", (Guid officeId, Guid companyId, RequestScope u, DataExportService svc, CancellationToken ct) => u.Run(officeId, s => svc.ListAsync(s, companyId), ct));
        e.MapGet("/{id:guid}/download", (Guid officeId, Guid companyId, Guid id, RequestScope u, DataExportService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                var (meta, name) = await svc.DownloadAsync(s, companyId, id, output);
                return (RequestScope.SafeContentType(meta), name);
            }, ct)).Produces(200, contentType: "application/octet-stream");

        var ai = c.MapGroup("/ai").WithTags("AI");
        ai.MapPost("/suggestions", (Guid officeId, Guid companyId, AiSuggestRequest r, RequestScope u, AiSuggestionService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.RequestAsync(s, companyId, r), ct));
        ai.MapGet("/suggestions", (Guid officeId, Guid companyId, string? reviewStatus, RequestScope u, AiSuggestionService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId, reviewStatus), ct));
        ai.MapPost("/suggestions/{id:guid}/review", (Guid officeId, Guid companyId, Guid id, AiReview r, RequestScope u, AiSuggestionService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.ReviewAsync(s, companyId, id, r), ct));
    }
}
