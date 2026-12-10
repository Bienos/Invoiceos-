using InvoiceOS.Api.Http;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Features.Connect;
using Microsoft.AspNetCore.Mvc;

namespace InvoiceOS.Api.Endpoints;

public sealed record RevokeRequest(string Reason);
public sealed record JobIdsResponse(IReadOnlyList<Guid> JobIds);

public static class ConnectEndpoints
{
    public static void MapConnectEndpoints(this WebApplication app)
    {
        var c = app.MapGroup("/api/o/{officeId:guid}/c/{companyId:guid}");

        var docs = c.MapGroup("").WithTags("Documents");
        docs.MapGet("/documents", (Guid officeId, Guid companyId, [AsParameters] DocumentQuery q, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId, q), ct));
        docs.MapGet("/documents/{id:guid}", (Guid officeId, Guid companyId, Guid id, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.GetAsync(s, companyId, id), ct));
        docs.MapGet("/documents/{id:guid}/visualization", (Guid officeId, Guid companyId, Guid id, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.VisualizationAsync(s, companyId, id), ct));
        docs.MapGet("/documents/{id:guid}/original", (Guid officeId, Guid companyId, Guid id, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Download(officeId, async (s, output) =>
            {
                var (meta, name) = await svc.DownloadOriginalAsync(s, companyId, id, output);
                return (RequestScope.SafeContentType(meta), name);
            }, ct)).Produces(200, contentType: "application/xml");
        docs.MapGet("/snapshots", (Guid officeId, Guid companyId, string? source, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.SnapshotsAsync(s, companyId, source), ct));
        docs.MapGet("/imports", (Guid officeId, Guid companyId, RequestScope u, DocumentService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ImportsAsync(s, companyId), ct));

        // Multipart upload: kind + file (+ manifest for ERP_NEUTRAL). Streams to encrypted storage; parsing happens in the worker.
        docs.MapPost("/imports", async (Guid officeId, Guid companyId, [FromForm] string kind, IFormFile file, IFormFile? manifest, RequestScope u, ImportService svc,
            CancellationToken ct) =>
        {
            if (file.Length is 0 or > ImportService.MaxUploadBytes) throw AppException.Invalid("FILE_SIZE_INVALID", "Plik jest pusty lub za duży (maks. 200 MB).");
            if (manifest is { Length: > 5 * 1024 * 1024 }) throw AppException.Invalid("MANIFEST_TOO_LARGE", "Manifest jest za duży.");
            await using var fs = file.OpenReadStream();
            await using var ms = manifest?.OpenReadStream();
            var contentType = kind switch
            {
                "MANUAL_XML" => file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "application/zip" : "application/xml",
                "BANK_CAMT053" => "application/xml",
                _ => "text/csv",
            };
            return await u.Create(officeId, s => svc.CreateAsync(s, companyId, kind, fs, contentType, ms), ct);
        }).DisableAntiforgery() // validated by the global CSRF middleware (header token) before model binding
          .WithMetadata(new RequestSizeLimitAttribute(ImportService.MaxUploadBytes + 6 * 1024 * 1024)).RequireRateLimiting("upload");

        var conn = c.MapGroup("").WithTags("Integrations");
        conn.MapGet("/connections", (Guid officeId, Guid companyId, RequestScope u, ConnectionService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.ListAsync(s, companyId), ct));
        conn.MapPost("/connections", (Guid officeId, Guid companyId, CreateConnectionRequest r, RequestScope u, ConnectionService svc, CancellationToken ct) =>
            u.Create(officeId, s => svc.CreateAsync(s, companyId, r), ct));
        conn.MapPost("/connections/{id:guid}/credential", async (Guid officeId, Guid companyId, Guid id, CredentialUpload r, RequestScope u, ConnectionService svc,
            CancellationToken ct) =>
        {
            var ctx = await u.ContextAsync(officeId, ct);
            await svc.UploadCredentialAsync(u.Db, ctx, companyId, id, r, ct);
            return new Ack();
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024)).RequireRateLimiting("auth");
        conn.MapPost("/connections/{id:guid}/revoke", (Guid officeId, Guid companyId, Guid id, RevokeRequest r, RequestScope u, ConnectionService svc, CancellationToken ct) =>
            u.Do(officeId, s => svc.RevokeAsync(s, companyId, id, r.Reason), ct));
        conn.MapPost("/connections/{id:guid}/sync", async (Guid officeId, Guid companyId, Guid id, RequestScope u, ConnectionService svc, CancellationToken ct) =>
            new JobIdsResponse(await u.Run(officeId, s => svc.RequestSyncAsync(s, companyId, id), ct)));
        conn.MapGet("/sync-status", (Guid officeId, Guid companyId, RequestScope u, ConnectionService svc, CancellationToken ct) =>
            u.Run(officeId, s => svc.SyncStatusAsync(s, companyId), ct));
    }
}
