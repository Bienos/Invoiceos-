using System.Text.Json;
using Dapper;
using InvoiceOS.Domain.Common;
using InvoiceOS.KsefContracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace InvoiceOS.KsefGateway;

public sealed record GatewayIdentity(GatewayKind Kind)
{
    public string Purpose => Kind == GatewayKind.Read ? "KSEF_READ" : "KSEF_WRITE";
}

/// <summary>HTTP surface of a gateway: HMAC-authenticated internal routes, JSON errors as <see cref="GatewayError"/>, and handlers that
/// re-validate every connection before touching credentials or KSeF.</summary>
public static class GatewayEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void UseGatewayPipeline(this WebApplication app, GatewayKind kind)
    {
        var options = app.Services.GetRequiredService<GatewayHostOptions>();
        var time = app.Services.GetRequiredService<TimeProvider>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("InvoiceOS.KsefGateway");
        long maxBody = kind == GatewayKind.Write ? options.MaxInvoiceBytes / 3L * 4 + 64 * 1024 : 1024 * 1024;

        // Error mapping (outermost): faults become GatewayError JSON; nothing else leaks.
        app.Use(async (ctx, next) =>
        {
            try
            {
                await next();
            }
            catch (GatewayFault f)
            {
                await WriteErrorAsync(ctx, f.Status, new GatewayError(f.Code, f.Message, f.Retryable, f.RetryAfterSeconds));
            }
            catch (BadHttpRequestException)
            {
                await WriteErrorAsync(ctx, 400, new GatewayError("REQUEST_INVALID", "Request body is invalid.", false, null));
            }
            catch (Exception e) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                log.LogError("Unhandled gateway error {Type} on {Path}", e.GetType().Name, ctx.Request.Path.Value);
                await WriteErrorAsync(ctx, 500, new GatewayError("GATEWAY_INTERNAL", "Internal gateway error.", true, 30));
            }
        });

        // Service-to-service authentication for every internal route.
        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/internal", StringComparison.Ordinal)) { await next(); return; }
            if (!HttpMethods.IsPost(ctx.Request.Method)) throw new GatewayFault(405, "METHOD_NOT_ALLOWED", "Only POST is accepted.");
            if (ctx.Request.ContentLength is { } len && len > maxBody) throw new GatewayFault(413, "REQUEST_TOO_LARGE", "Request body exceeds the limit.");
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(chunk, ctx.RequestAborted)) > 0)
            {
                if (buffer.Length + n > maxBody) throw new GatewayFault(413, "REQUEST_TOO_LARGE", "Request body exceeds the limit.");
                buffer.Write(chunk, 0, n);
            }
            var body = buffer.ToArray();
            var header = ctx.Request.Headers[GatewayRoutes.AuthHeader].ToString();
            if (!GatewayAuth.Verify(options.HmacSecret!, header, time.GetUtcNow(), "POST", ctx.Request.Path.Value ?? "", body))
            {
                log.LogWarning("Rejected unauthenticated gateway request on {Path}", ctx.Request.Path.Value);
                throw new GatewayFault(401, "GATEWAY_AUTH_FAILED", "Request authentication failed.");
            }
            ctx.Request.Body = new MemoryStream(body, writable: false);
            await next();
        });

        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet(GatewayRoutes.Health, async (GatewayDb db, IServiceProvider sp, CancellationToken ct) =>
        {
            var ok = await db.PingAsync(ct);
            if (ok && sp.GetService<DemoKsefSimulator>() is { } sim) ok = await sim.PingAsync(ct);
            return ok
                ? Results.Ok(new { status = "ready", kind = kind.ToString(), environments = options.AllowedEnvironments, productionSends = options.ReleaseAllowsProductionSends })
                : Results.Json(new { status = "not-ready" }, statusCode: 503);
        });

        app.MapPost(GatewayRoutes.Credentials, (StoreCredentialRequest r, CredentialVault vault, GatewayIdentity id, CancellationToken ct) =>
            vault.StoreAsync(r, id.Purpose, ct));

        if (kind == GatewayKind.Read) MapRead(app);
        else MapWrite(app);
    }

    private static async Task WriteErrorAsync(HttpContext ctx, int status, GatewayError error)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        if (error.RetryAfterSeconds is { } s && status is 429 or 503) ctx.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(error, Json));
    }

    private static async Task<(GatewayCall Call, IKsefAdapter Adapter)> AuthorizeAsync(ConnectionRef? c, string purpose, GatewayDb db, AdapterRouter router, CredentialVault vault,
        CancellationToken ct)
    {
        if (c is null || c.TenantId == Guid.Empty || c.CompanyId == Guid.Empty || c.ConnectionId == Guid.Empty) throw GatewayFault.Invalid("CONNECTION_REF_INVALID", "Connection reference is required.");
        var ctx = await db.RequireConnectionAsync(c, purpose, ct);
        var adapter = router.For(ctx);
        return (new GatewayCall(c, ctx, token => vault.LoadAsync(c, purpose, token)), adapter);
    }

    private static readonly string[] SubjectTypes = ["Subject1", "Subject2", "Subject3", "SubjectAuthorized"];

    private static void MapRead(IEndpointRouteBuilder app)
    {
        app.MapPost(GatewayRoutes.Exports, async (StartExportRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, CancellationToken ct) =>
        {
            if (!SubjectTypes.Contains(r.SubjectType)) throw GatewayFault.Invalid("SUBJECT_TYPE_INVALID", "Unknown subject type.");
            if (r.To is { } to && to <= r.From) throw GatewayFault.Invalid("DATE_RANGE_INVALID", "Date range is empty.");
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_READ", db, router, vault, ct);
            return await adapter.StartExportAsync(call, r, ct);
        });
        app.MapPost(GatewayRoutes.ExportStatus, async (ExportStatusRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.ReferenceNumber) || r.ReferenceNumber.Length > 100) throw GatewayFault.Invalid("REFERENCE_INVALID", "Reference is invalid.");
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_READ", db, router, vault, ct);
            return await adapter.ExportStatusAsync(call, r.ReferenceNumber, ct);
        });
        app.MapPost(GatewayRoutes.ExportPart, async (ExportPartRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.ReferenceNumber) || r.ReferenceNumber.Length > 100 || r.PartIndex < 0) throw GatewayFault.Invalid("REFERENCE_INVALID", "Reference or part is invalid.");
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_READ", db, router, vault, ct);
            return await adapter.ExportPartAsync(call, r.ReferenceNumber, r.PartIndex, ct);
        });
    }

    private sealed record LedgerRow(string Status, string? SessionReference, string? ElementReference, int? StatusCode, string? StatusDescription, string XmlSha256);

    private static void MapWrite(IEndpointRouteBuilder app)
    {
        app.MapPost(GatewayRoutes.Submit, async (SubmitInvoiceRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, GatewayHostOptions options,
            ILoggerFactory lf, CancellationToken ct) =>
        {
            // 1. Payload integrity (before anything else).
            byte[] xml;
            try { xml = Convert.FromBase64String(r.XmlBase64 ?? ""); } catch (FormatException) { throw GatewayFault.Invalid("XML_INVALID", "Invoice XML is not base64."); }
            if (xml.Length == 0 || xml.Length > options.MaxInvoiceBytes) throw GatewayFault.Invalid("XML_SIZE_INVALID", "Invoice XML size is out of range.");
            var sha = (r.XmlSha256Hex ?? "").ToLowerInvariant();
            if (!string.Equals(Hashing.Sha256Hex(xml), sha, StringComparison.Ordinal)) throw GatewayFault.Invalid("XML_HASH_MISMATCH", "Invoice XML does not match its hash.");
            if (r.AttemptId == Guid.Empty || r.InvoiceId == Guid.Empty || string.IsNullOrWhiteSpace(r.IdempotencyKey) || r.IdempotencyKey.Length > 300)
                throw GatewayFault.Invalid("REQUEST_INVALID", "Attempt, invoice and idempotency key are required.");

            // 2. Connection, adapter, and the independent approval/attempt/production check.
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_WRITE", db, router, vault, ct);
            await db.CheckSubmissionAsync(r with { XmlSha256Hex = sha }, options.ReleaseAllowsProductionSends, ct);

            // 3. Ledger claim: at most one transmission per attempt, ever.
            var c = r.Connection;
            var prior = await db.Scoped.InScopeAsync(c.TenantId, c.CompanyId, async (conn, tx) =>
            {
                var inserted = await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO gw.write_sends (tenant_id, company_id, attempt_id, invoice_id, connection_id, idempotency_key, xml_sha256)
                    VALUES (@t, @c, @attempt, @invoice, @conn, @key, @sha) ON CONFLICT DO NOTHING
                    """, new { t = c.TenantId, c = c.CompanyId, attempt = r.AttemptId, invoice = r.InvoiceId, conn = c.ConnectionId, key = r.IdempotencyKey, sha }, tx, cancellationToken: ct));
                if (inserted == 1) return null;
                var row = await conn.QuerySingleAsync<LedgerRow>(new CommandDefinition("""
                    SELECT status, session_reference, element_reference, status_code, status_description, xml_sha256 FROM gw.write_sends WHERE attempt_id = @attempt FOR UPDATE
                    """, new { attempt = r.AttemptId }, tx, cancellationToken: ct));
                if (row.Status == "NOT_SENT" && row.XmlSha256 == sha)
                {
                    // The previous request for this attempt provably never left the gateway: it may be retried.
                    await conn.ExecuteAsync(new CommandDefinition("UPDATE gw.write_sends SET status = 'SENDING', finished_at = NULL WHERE attempt_id = @attempt",
                        new { attempt = r.AttemptId }, tx, cancellationToken: ct));
                    return null;
                }
                return row;
            }, ct);
            if (prior is not null)
            {
                if (prior.XmlSha256 != sha) throw GatewayFault.Refused("ATTEMPT_PAYLOAD_CHANGED");
                return prior.Status switch
                {
                    "SENT" => new SubmitInvoiceResponse("SENT", prior.SessionReference, prior.ElementReference, prior.StatusCode, prior.StatusDescription),
                    "REJECTED" => new SubmitInvoiceResponse("REJECTED", prior.SessionReference, prior.ElementReference, prior.StatusCode, prior.StatusDescription),
                    _ => throw GatewayFault.OutcomeUnknown("an earlier request for this attempt has not resolved"),
                };
            }

            // 4. Send, then record the outcome (the record survives the caller disconnecting).
            SubmitInvoiceResponse res;
            try
            {
                res = await adapter.SubmitAsync(call, r with { XmlSha256Hex = sha }, xml, ct);
            }
            catch (GatewayFault f) when (f.Code == "KSEF_OUTCOME_UNKNOWN")
            {
                await RecordAsync(db, r, "UNKNOWN", null, null, null, f.Code);
                throw;
            }
            catch (GatewayFault f)
            {
                await RecordAsync(db, r, "NOT_SENT", null, null, null, f.Code);
                throw;
            }
            catch (Exception e)
            {
                lf.CreateLogger("InvoiceOS.KsefGateway").LogWarning("Unexpected {Type} during send of attempt {Attempt}", e.GetType().Name, r.AttemptId);
                await RecordAsync(db, r, "UNKNOWN", null, null, null, e.GetType().Name);
                throw GatewayFault.OutcomeUnknown("unexpected failure during send");
            }
            await RecordAsync(db, r, res.Outcome == "SENT" ? "SENT" : res.Outcome == "REJECTED" ? "REJECTED" : "UNKNOWN", res.SessionReference, res.ElementReference,
                res.StatusCode, res.StatusDescription);
            if (res.Outcome is not ("SENT" or "REJECTED")) throw GatewayFault.OutcomeUnknown("adapter reported unknown outcome");
            return res;
        });

        app.MapPost(GatewayRoutes.SubmissionStatus, async (SubmissionStatusRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, CancellationToken ct) =>
        {
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_WRITE", db, router, vault, ct);
            return await adapter.StatusAsync(call, r, ct);
        });

        app.MapPost(GatewayRoutes.LookupByHash, async (LookupByHashRequest r, GatewayDb db, AdapterRouter router, CredentialVault vault, CancellationToken ct) =>
        {
            if (r.IssuedTo <= r.IssuedFrom || r.IssuedTo - r.IssuedFrom > TimeSpan.FromDays(92)) throw GatewayFault.Invalid("DATE_RANGE_INVALID", "Issue date window is invalid.");
            var (call, adapter) = await AuthorizeAsync(r.Connection, "KSEF_WRITE", db, router, vault, ct);
            if (!string.Equals(Nip.Normalize(r.SellerNip), call.Context.ContextNip, StringComparison.Ordinal)) throw GatewayFault.Refused("SELLER_NOT_CONNECTION_CONTEXT");
            // A send of this content that is still in flight makes any "not found" meaningless.
            var c = r.Connection;
            var inFlight = await db.Scoped.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM gw.write_sends WHERE xml_sha256 = @sha AND status = 'SENDING' AND created_at > now() - interval '15 minutes')",
                new { sha = (r.XmlSha256Hex ?? "").ToLowerInvariant() }, tx, cancellationToken: ct)), ct);
            if (inFlight) return new LookupByHashResponse(false, false, null, "SEND_IN_FLIGHT");
            return await adapter.LookupByHashAsync(call, r, ct);
        });
    }

    private static Task RecordAsync(GatewayDb db, SubmitInvoiceRequest r, string status, string? session, string? element, int? code, string? description) =>
        db.Scoped.InScopeAsync(r.Connection.TenantId, r.Connection.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
            UPDATE gw.write_sends SET status = @status, session_reference = @session, element_reference = @element, status_code = @code,
              status_description = left(@description, 500), finished_at = now()
            WHERE attempt_id = @attempt
            """, new { attempt = r.AttemptId, status, session, element, code, description }, tx)), CancellationToken.None);
}
