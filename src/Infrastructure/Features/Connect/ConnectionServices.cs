using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Security;
using InvoiceOS.Domain.Sync;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Gateways;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.KsefContracts;

namespace InvoiceOS.Infrastructure.Features.Connect;

public sealed record ConnectionDto(Guid Id, string Kind, string Environment, string Status, string? StatusReason, string DisplayName, string? ContextNip,
    string? AuthMethod, string? CredentialFingerprint, DateTimeOffset? ExpiresAt, DateTimeOffset? GrantedAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastSuccessAt,
    string? LastErrorCode, int RevocationEpoch, DateTimeOffset CreatedAt);

public sealed record CreateConnectionRequest(string Kind, string Environment, string DisplayName, DateOnly? SyncFrom);

public sealed record CredentialUpload(string Type, string SecretBase64, string? Password);

public sealed record SyncCursorDto(Guid ConnectionId, string SubjectType, DateTimeOffset ContinuationPoint, DateTimeOffset? LastHwm, DateTimeOffset? CompleteUpTo,
    DateTimeOffset? LastRunAt, DateTimeOffset? NextAllowedAt);
public sealed record ExportRunDto(Guid Id, Guid ConnectionId, string SubjectType, DateTimeOffset WindowFrom, string Status, bool? IsTruncated, int? InvoiceCount,
    string? ErrorCode, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
public sealed record SyncStatusDto(IReadOnlyList<SyncCursorDto> Cursors, IReadOnlyList<ExportRunDto> Runs);

public sealed record SyncPayload(Guid ConnectionId, string SubjectType);

/// <summary>KSeF connections. Credentials never touch the application database in plaintext: they are forwarded once to the owning gateway,
/// which encrypts them with its own key. Revocation bumps the epoch, destroys stored ciphertext and cancels queued work atomically.</summary>
public sealed class ConnectionService(GatewayCredentialRouter gateways, TimeProvider time)
{
    public const string SyncJobKind = "ksef.sync";
    public static readonly string[] SubjectTypes = ["Subject1", "Subject2"];

    private const string Columns = """
        id, kind, environment, status, status_reason, display_name, context_nip, auth_method, credential_fingerprint, expires_at, granted_at, revoked_at,
        last_success_at, last_error_code, revocation_epoch, created_at
        """;

    public async Task<IReadOnlyList<ConnectionDto>> ListAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<ConnectionDto>($"SELECT {Columns} FROM app.connections WHERE company_id = @companyId ORDER BY created_at DESC", new { companyId })).ToList();
    }

    public async Task<Guid> CreateAsync(DbSession s, Guid companyId, CreateConnectionRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.ConnectionsManage);
        if (r.Kind is not ("KSEF_READ" or "KSEF_WRITE")) throw AppException.Invalid("KIND_INVALID", "Rodzaj połączenia: KSEF_READ lub KSEF_WRITE.");
        if (r.Environment is not ("DEMO" or "TEST" or "PROD")) throw AppException.Invalid("ENV_INVALID", "Środowisko: DEMO, TEST lub PROD.");
        if (string.IsNullOrWhiteSpace(r.DisplayName) || r.DisplayName.Length > 200) throw AppException.Invalid("NAME_INVALID", "Nazwa: 1–200 znaków.");
        var company = await s.QuerySingleAsync<(string Nip, bool IsDemo)>("SELECT nip, is_demo FROM app.companies WHERE id = @companyId", new { companyId });
        // DEMO adapters are synthetic and exist only for demo companies; real companies never silently get a simulator.
        if (company.IsDemo != (r.Environment == "DEMO"))
            throw AppException.Invalid("ENV_NOT_ALLOWED", company.IsDemo ? "Firma demonstracyjna łączy się wyłącznie z symulatorem DEMO." : "Środowisko DEMO jest dostępne tylko dla firm demonstracyjnych.");
        var id = Guid.CreateVersion7();
        try
        {
            await s.ExecuteAsync("""
                INSERT INTO app.connections (tenant_id, company_id, id, kind, environment, status, display_name, context_nip, auth_method, granted_by, granted_at, created_by)
                VALUES (app.tenant_id(), @companyId, @id, @kind, @env, @status, @name, @nip, @auth, @grantedBy, @grantedAt, app.user_id())
                """, new
            {
                companyId, id, kind = r.Kind, env = r.Environment, name = r.DisplayName.Trim(), nip = company.Nip,
                status = r.Environment == "DEMO" ? "ACTIVE" : "PENDING", auth = r.Environment == "DEMO" ? "DEMO" : null,
                grantedBy = r.Environment == "DEMO" ? s.Context.UserId : null, grantedAt = r.Environment == "DEMO" ? time.GetUtcNow() : (DateTimeOffset?)null,
            });
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
        {
            throw AppException.Conflict("CONNECTION_EXISTS", "Aktywne połączenie tego rodzaju w tym środowisku już istnieje — najpierw je odwołaj.");
        }
        if (r.Kind == "KSEF_READ")
        {
            var from = r.SyncFrom ?? DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime).AddMonths(-1);
            var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var st in SubjectTypes)
                await s.ExecuteAsync("""
                    INSERT INTO app.ksef_sync_cursors (tenant_id, company_id, connection_id, subject_type, continuation_point) VALUES (app.tenant_id(), @companyId, @id, @st, @start)
                    """, new { companyId, id, st, start });
        }
        await s.AuditAsync("connection.created", "connection", id.ToString(), companyId, new { kind = r.Kind, env = r.Environment });
        await OfficeService.MarkStepAsync(s, "connection");
        return id;
    }

    /// <summary>Forwards the credential to the owning gateway (encrypted there), then activates the connection. Fails closed when the gateway
    /// is not deployed/configured.</summary>
    public async Task UploadCredentialAsync(Db db, AccessContext ctx, Guid companyId, Guid id, CredentialUpload c, CancellationToken ct)
    {
        var conn = await db.RunAsync(ctx, async s =>
        {
            s.Context.RequireWritable(companyId, Permission.ConnectionsManage);
            return await s.QuerySingleOrDefaultAsync<(string Kind, string Environment, string Status, int Epoch)?>(
                "SELECT kind, environment, status, revocation_epoch FROM app.connections WHERE company_id = @companyId AND id = @id", new { companyId, id })
                ?? throw AppException.NotFound("Połączenie");
        }, ct);
        if (conn.Environment == "DEMO") throw AppException.Invalid("DEMO_NO_CREDENTIAL", "Połączenie DEMO nie używa poświadczeń.");
        if (conn.Status is not ("PENDING" or "ACTIVE" or "EXPIRED")) throw AppException.Conflict("CONNECTION_NOT_WRITABLE", "Połączenie zostało odwołane — utwórz nowe.");
        var type = c.Type switch
        {
            "KSEF_TOKEN" => CredentialType.KsefToken,
            "CERTIFICATE_PKCS12" => CredentialType.CertificatePkcs12,
            _ => throw AppException.Invalid("CREDENTIAL_TYPE_INVALID", "Typ poświadczenia: KSEF_TOKEN lub CERTIFICATE_PKCS12."),
        };
        if (string.IsNullOrWhiteSpace(c.SecretBase64) || c.SecretBase64.Length > 64 * 1024) throw AppException.Invalid("CREDENTIAL_INVALID", "Nieprawidłowe poświadczenie.");
        var gw = gateways.For(conn.Kind);
        if (!gw.Configured) throw new AppException(AppErrorKind.Unavailable, "GATEWAY_NOT_CONFIGURED", "Bramka KSeF nie jest skonfigurowana w tym wdrożeniu.");
        StoreCredentialResponse stored;
        try
        {
            stored = await gw.StoreAsync(new StoreCredentialRequest(new ConnectionRef(ctx.TenantId, companyId, id, conn.Epoch), conn.Kind, type, c.SecretBase64, c.Password), ct);
        }
        catch (GatewayException ex)
        {
            throw new AppException(AppErrorKind.Unavailable, ex.Code, "Bramka KSeF odrzuciła lub nie przyjęła poświadczenia (" + ex.Code + ").");
        }
        await db.RunAsync(ctx, async s =>
        {
            await s.ExecuteAsync("""
                UPDATE app.connections SET status = 'ACTIVE', status_reason = NULL, auth_method = @auth, credential_fingerprint = @fp, expires_at = @exp,
                  granted_by = app.user_id(), granted_at = now()
                WHERE company_id = @companyId AND id = @id AND revocation_epoch = @epoch AND status IN ('PENDING','ACTIVE','EXPIRED')
                """, new { companyId, id, epoch = conn.Epoch, auth = type == CredentialType.KsefToken ? "KSEF_TOKEN" : "CERTIFICATE", fp = stored.Fingerprint, exp = stored.ExpiresAt });
            await s.AuditAsync("connection.credential_stored", "connection", id.ToString(), companyId, new { type = c.Type });
            return 0;
        }, ct);
    }

    public async Task RevokeAsync(DbSession s, Guid companyId, Guid id, string reason)
    {
        s.Context.RequireWritable(companyId, Permission.ConnectionsManage);
        try
        {
            await s.ExecuteScalarAsync<int>("SELECT app.revoke_connection(@companyId, @id, @reason)", new { companyId, id, reason = string.IsNullOrWhiteSpace(reason) ? "USER_REVOKED" : reason });
        }
        catch (Npgsql.PostgresException ex) when (ex.MessageText == "CONNECTION_NOT_FOUND")
        {
            throw AppException.NotFound("Połączenie");
        }
        await s.AuditAsync("connection.revoked", "connection", id.ToString(), companyId);
    }

    public async Task<IReadOnlyList<Guid>> RequestSyncAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.RequireWritable(companyId, Permission.DocumentsImport);
        var conn = await s.QuerySingleOrDefaultAsync<(string Kind, string Status, int Epoch)?>(
            "SELECT kind, status, revocation_epoch FROM app.connections WHERE company_id = @companyId AND id = @id", new { companyId, id })
            ?? throw AppException.NotFound("Połączenie");
        if (conn.Kind != "KSEF_READ" || conn.Status != "ACTIVE") throw AppException.Conflict("CONNECTION_NOT_ACTIVE", "Połączenie do odczytu nie jest aktywne.");
        var jobs = new List<Guid>();
        foreach (var st in SubjectTypes)
        {
            var bucket = time.GetUtcNow().ToUnixTimeSeconds() / 900; // at most one manual request per subject per 15 minutes
            var job = await s.EnqueueAsync(new JobRequest(SyncJobKind, $"sync:{id:N}:{st}:{bucket}", companyId, new SyncPayload(id, st), RequestedBy: s.Context.UserId,
                ConnectionId: id, ConnectionEpoch: conn.Epoch, MaxAttempts: 10));
            jobs.Add(job.JobId);
        }
        await s.AuditAsync("ksef.sync_requested", "connection", id.ToString(), companyId);
        return jobs;
    }

    public async Task<SyncStatusDto> SyncStatusAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var cursors = (await s.QueryAsync<SyncCursorDto>("""
            SELECT connection_id, subject_type, continuation_point, last_hwm, complete_up_to, last_run_at, next_allowed_at FROM app.ksef_sync_cursors
            WHERE company_id = @companyId ORDER BY connection_id, subject_type
            """, new { companyId })).ToList();
        var runs = (await s.QueryAsync<ExportRunDto>("""
            SELECT id, connection_id, subject_type, window_from, status, is_truncated, invoice_count, error_code, created_at, completed_at FROM app.ksef_export_runs
            WHERE company_id = @companyId ORDER BY created_at DESC LIMIT 50
            """, new { companyId })).ToList();
        return new SyncStatusDto(cursors, runs);
    }
}

/// <summary>
/// Worker side of incremental KSeF export (HWM). One job = one window for one subject type. The export reference is persisted before polling,
/// so a retried job resumes the same export instead of starting a new one. The cursor advances only in the transaction that persists the last
/// part, guarded by the job fence (stale workers cannot move it).
/// </summary>
public sealed class KsefSyncProcessor(Db worker, IKsefReadGatewayClient gateway, ObjectStorage storage, TimeProvider time)
{
    public sealed record Outcome(string Result, int Documents, bool Continue, TimeSpan? RetryAfter);

    public async Task<Outcome> RunAsync(AccessContext ctx, ClaimedJob job, CancellationToken ct)
    {
        var companyId = job.CompanyId!.Value;
        var p = job.PayloadAs<SyncPayload>();
        var connRef = new ConnectionRef(job.TenantId, companyId, p.ConnectionId, job.ConnectionEpoch ?? 0);

        // 1. Resume an open run or start a new one (respecting the minimum interval between exports).
        var run = await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            var open = await s.QuerySingleOrDefaultAsync<(Guid Id, string? Ref, DateTimeOffset From, Guid? Snapshot)?>("""
                SELECT id, reference_number, window_from, snapshot_id FROM app.ksef_export_runs
                WHERE company_id = @companyId AND connection_id = @conn AND subject_type = @st AND status IN ('REQUESTED','PROCESSING','DOWNLOADED')
                ORDER BY created_at DESC LIMIT 1
                """, new { companyId, conn = p.ConnectionId, st = p.SubjectType });
            if (open is not null) return (Run: open, Wait: (TimeSpan?)null);
            var cur = await s.QuerySingleAsync<(DateTimeOffset Cp, DateTimeOffset? Next)>("""
                SELECT continuation_point, next_allowed_at FROM app.ksef_sync_cursors WHERE company_id = @companyId AND connection_id = @conn AND subject_type = @st
                """, new { companyId, conn = p.ConnectionId, st = p.SubjectType });
            if (cur.Next is { } next && next > time.GetUtcNow()) return (Run: ((Guid, string?, DateTimeOffset, Guid?)?)null, Wait: next - time.GetUtcNow());
            var id = Guid.CreateVersion7();
            await s.ExecuteAsync("""
                INSERT INTO app.ksef_export_runs (tenant_id, company_id, id, connection_id, connection_epoch, subject_type, window_from, job_id)
                VALUES (app.tenant_id(), @companyId, @id, @conn, @epoch, @st, @from, @job)
                """, new { companyId, id, conn = p.ConnectionId, epoch = connRef.Epoch, st = p.SubjectType, from = cur.Cp, job = job.Id });
            return (Run: ((Guid, string?, DateTimeOffset, Guid?)?)(id, null, cur.Cp, null), Wait: (TimeSpan?)null);
        }, ct);
        if (run.Run is null) return new Outcome("DEFERRED_MIN_INTERVAL", 0, false, run.Wait);
        var (runId, reference, windowFrom, resumedSnapshot) = run.Run.Value;

        // 2. Start export at the gateway if not yet started.
        if (reference is null)
        {
            var started = await gateway.StartExportAsync(new StartExportRequest(connRef, p.SubjectType, windowFrom, null, true), ct);
            reference = started.ReferenceNumber;
            await worker.RunAsync(ctx, async s =>
            {
                await s.AssertFenceAsync(job);
                await s.ExecuteAsync("UPDATE app.ksef_export_runs SET reference_number = @reference, status = 'PROCESSING' WHERE company_id = @companyId AND id = @runId",
                    new { companyId, runId, reference });
                await s.ExecuteAsync("""
                    UPDATE app.ksef_sync_cursors SET last_run_at = now(), next_allowed_at = now() + make_interval(mins => 15), updated_at = now()
                    WHERE company_id = @companyId AND connection_id = @conn AND subject_type = @st
                    """, new { companyId, conn = p.ConnectionId, st = p.SubjectType });
                return 0;
            }, ct);
        }

        // 3. Poll status (bounded); not ready → retry the job later, resuming this run.
        var status = await gateway.ExportStatusAsync(new ExportStatusRequest(connRef, reference), ct);
        if (status.Status == "PROCESSING") return new Outcome("PROCESSING", 0, false, TimeSpan.FromSeconds(20));
        if (status.Status == "FAILED")
        {
            await worker.RunAsync(ctx, async s =>
            {
                await s.AssertFenceAsync(job);
                await s.ExecuteAsync("UPDATE app.ksef_export_runs SET status = 'FAILED', error_code = @code, completed_at = now() WHERE company_id = @companyId AND id = @runId",
                    new { companyId, runId, code = "KSEF_EXPORT_" + (status.StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "FAILED") });
                await s.ExecuteAsync("UPDATE app.connections SET last_error_code = 'EXPORT_FAILED' WHERE company_id = @companyId AND id = @conn", new { companyId, conn = p.ConnectionId });
                return 0;
            }, ct);
            return new Outcome("FAILED", 0, false, null);
        }

        // 4. Download and persist parts; the cursor advances with the last part.
        var company = await worker.RunAsync(ctx, s => s.QuerySingleAsync<(bool IsDemo, string Nip)>("SELECT is_demo, nip FROM app.companies WHERE id = @companyId", new { companyId }), ct);
        var isDemo = company.IsDemo;
        var companyNip = company.Nip;
        var unsupported = 0;
        var integrityIssues = 0;
        var direction = p.SubjectType == "Subject1" ? DocumentDirection.Outgoing : p.SubjectType == "Subject2" ? DocumentDirection.Incoming : DocumentDirection.ThirdParty;
        // A retry after a partially persisted run continues the same snapshot (recorded on the run with part 0), so earlier parts'
        // documents are not left attached to an abandoned in-progress snapshot.
        var snapshotId = resumedSnapshot ?? Guid.CreateVersion7();
        var total = 0;
        for (var part = 0; part < Math.Max(1, status.PartCount); part++)
        {
            var data = status.PartCount == 0 ? new ExportPartResponse(0, [], [], []) : await gateway.ExportPartAsync(new ExportPartRequest(connRef, reference, part), ct);
            var last = part == Math.Max(1, status.PartCount) - 1;
            integrityIssues += data.Issues.Count;
            if (data.Invoices.Any(i => string.IsNullOrWhiteSpace(i.KsefNumber))) throw new InvalidOperationException("KSEF_NUMBER_MISSING_IN_PACKAGE");
            total += await worker.RunAsync(ctx, async s =>
            {
                await s.AssertFenceAsync(job);
                if (part == 0)
                    await s.ExecuteAsync("""
                        INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, connection_id, directions, coverage_status, coverage_reason, created_by)
                        VALUES (app.tenant_id(), @companyId, @snapshotId, 'KSEF', @conn, @dirs, 'UNKNOWN', 'EXPORT_IN_PROGRESS', @by)
                        ON CONFLICT DO NOTHING
                        """, new { companyId, snapshotId, conn = p.ConnectionId, dirs = new[] { DocumentWriter.DirectionText(direction) }, by = job.RequestedBy });
                if (part == 0)
                    await s.ExecuteAsync("UPDATE app.ksef_export_runs SET snapshot_id = @snapshotId WHERE company_id = @companyId AND id = @runId AND snapshot_id IS NULL",
                        new { companyId, runId, snapshotId });
                // Invoices already stored (an earlier attempt of this run, or an overlapping window) are skipped before their XML is written
                // again; the insert below would ignore them anyway (unique KSeF number), so only duplicate blobs are avoided.
                var known = (await s.QueryAsync<string>(
                    "SELECT ksef_number FROM app.documents WHERE company_id = @companyId AND source = 'KSEF' AND ksef_number = ANY(@nums)",
                    new { companyId, nums = data.Invoices.Select(i => i.KsefNumber).ToArray() })).ToHashSet(StringComparer.Ordinal);
                var docs = new List<DocumentToInsert>();
                foreach (var inv in data.Invoices)
                {
                    var xml = Convert.FromBase64String(inv.XmlBase64);
                    if (!string.Equals(Hashing.Sha256Hex(xml), inv.Sha256Hex, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("KSEF_XML_HASH_MISMATCH");
                    if (known.Contains(inv.KsefNumber)) continue;
                    var obj = await storage.PutBytesAsync(s, companyId, "KSEF_XML", "application/xml", xml);
                    var parsed = Fa3Parser.Parse(xml, companyNip, SourceSystem.Ksef, inv.KsefNumber);
                    if (!parsed.Supported || parsed.Document is null) { unsupported++; continue; }
                    docs.Add(new DocumentToInsert(Guid.CreateVersion7(), "KSEF", obj.Id, obj.Sha256, inv.KsefNumber, parsed.Document, inv.PermanentStorageDate));
                }
                var inserted = await DocumentWriter.InsertBatchAsync(s, companyId, snapshotId, docs, isDemo);
                if (last)
                {
                    var cursor = await s.QuerySingleAsync<(DateTimeOffset Cp, DateTimeOffset? Hwm, long Version)>("""
                        SELECT continuation_point, last_hwm, version FROM app.ksef_sync_cursors WHERE company_id = @companyId AND connection_id = @conn AND subject_type = @st FOR UPDATE
                        """, new { companyId, conn = p.ConnectionId, st = p.SubjectType });
                    var advanced = new HwmCursor(Enum.Parse<KsefSubjectType>(p.SubjectType), cursor.Cp, cursor.Hwm, cursor.Version)
                        .Advance(new ExportPackageOutcome(status.IsTruncated ?? false, status.LastPermanentStorageDate, status.PermanentStorageHwmDate, status.InvoiceCount ?? 0));
                    await s.ExecuteAsync("""
                        UPDATE app.ksef_sync_cursors SET continuation_point = @cp, last_hwm = @hwm, complete_up_to = @hwm, version = @v, updated_at = now()
                        WHERE company_id = @companyId AND connection_id = @conn AND subject_type = @st AND version = @old
                        """, new { companyId, conn = p.ConnectionId, st = p.SubjectType, cp = advanced.ContinuationPoint, hwm = advanced.LastHwm, v = advanced.Version, old = cursor.Version });
                    await s.ExecuteAsync("""
                        UPDATE app.source_snapshots SET period_from = @from, period_to = @to, coverage_status = @cov, coverage_reason = @reason, record_count = @count, completed_at = now()
                        WHERE company_id = @companyId AND id = @snapshotId
                        """, new
                    {
                        companyId, snapshotId, from = DateOnly.FromDateTime(windowFrom.UtcDateTime),
                        to = advanced.LastHwm is { } h ? DateOnly.FromDateTime(h.UtcDateTime) : (DateOnly?)null,
                        cov = status.IsTruncated == true || unsupported > 0 || integrityIssues > 0 ? "INCOMPLETE" : advanced.LastHwm is null ? "UNKNOWN" : "COMPLETE",
                        reason = integrityIssues > 0 ? "PACKAGE_INTEGRITY_ISSUES" : unsupported > 0 ? "UNSUPPORTED_DOCUMENT_SCHEMA_IN_PACKAGE"
                            : status.IsTruncated == true ? "PACKAGE_TRUNCATED_CONTINUING" : advanced.LastHwm is null ? "NO_HWM_RETURNED" : null,
                        count = status.InvoiceCount,
                    });
                    await s.ExecuteAsync("""
                        UPDATE app.ksef_export_runs SET status = 'PERSISTED', is_truncated = @trunc, invoice_count = @count, package_parts = @parts, snapshot_id = @snapshotId,
                          window_to = @hwm, completed_at = now()
                        WHERE company_id = @companyId AND id = @runId
                        """, new { companyId, runId, trunc = status.IsTruncated, count = status.InvoiceCount, parts = status.PartCount, snapshotId, hwm = advanced.LastHwm });
                    await s.ExecuteAsync("UPDATE app.connections SET last_success_at = now(), last_error_code = NULL WHERE company_id = @companyId AND id = @conn",
                        new { companyId, conn = p.ConnectionId });
                    await SubscriptionService.RecordUsageAsync(s, time.GetUtcNow(), documents: inserted.Count);
                    await OfficeService.MarkStepAsync(s, "first_sync");
                }
                return inserted.Count;
            }, ct);
        }
        return new Outcome("PERSISTED", total, status.IsTruncated == true, null);
    }
}
