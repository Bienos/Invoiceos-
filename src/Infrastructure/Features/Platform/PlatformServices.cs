using System.Globalization;
using System.IO.Compression;
using System.Text;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Intelligence;
using InvoiceOS.Domain.Rules;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Automate;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Platform;

// ------------------------------------------------------------------------------------------------------------------------------
// Audit
// ------------------------------------------------------------------------------------------------------------------------------

public sealed record AuditEntryDto(long Seq, DateTimeOffset At, Guid? ActorUserId, string? ActorName, string ActorKind, Guid? CompanyId, string Action,
    string ObjectType, string? ObjectId, string Details);

public sealed record AuditQuery(Guid? CompanyId = null, string? ActionPrefix = null, DateTimeOffset? From = null, DateTimeOffset? To = null, string? Cursor = null, int? Size = null);

/// <summary>Result of verifying the office's whole audit chain (independent of the caller's row visibility). LastAnchorSeq/LastAnchoredAt
/// name the latest head copied to the external anchor store, if any; entries after it are not yet externally anchored.</summary>
public sealed record AuditVerification(bool Intact, long? FirstBrokenSeq, long Entries, DateTimeOffset VerifiedAt, long? LastAnchorSeq, DateTimeOffset? LastAnchoredAt);

/// <summary>Read side of the tamper-evident audit log. Office auditors see the whole office; company users see their company's entries.</summary>
public sealed class AuditService(TimeProvider time)
{
    public async Task<Page<AuditEntryDto>> ListAsync(DbSession s, AuditQuery q)
    {
        var office = s.Context.HasOffice(Permission.OfficeAuditRead);
        if (!office)
        {
            if (q.CompanyId is null) throw new AppException(AppErrorKind.Forbidden, "AUDIT_SCOPE_REQUIRED", "Wybierz firmę — brak uprawnień do dziennika całego biura.");
            s.Context.Require(q.CompanyId.Value, Permission.DocumentsRead);
        }
        var size = Paging.Size(q.Size);
        var c = Paging.Decode(q.Cursor);
        long? before = c is { Length: 1 } ? long.Parse(c[0], CultureInfo.InvariantCulture) : null;
        var prefix = string.IsNullOrWhiteSpace(q.ActionPrefix) ? null : q.ActionPrefix.Trim().ToLowerInvariant();
        if (prefix is { Length: > 80 }) throw AppException.Invalid("FILTER_INVALID", "Filtr akcji jest za długi.");
        var rows = (await s.QueryAsync<AuditEntryDto>("""
            SELECT a.seq, a.at, a.actor_user_id, u.display_name AS actor_name, a.actor_kind, a.company_id, a.action, a.object_type, a.object_id, a.details::text AS details
            FROM app.audit_log a LEFT JOIN app.memberships m ON m.tenant_id = a.tenant_id AND m.user_id = a.actor_user_id
            LEFT JOIN app.users u ON u.id = m.user_id
            WHERE a.tenant_id = app.tenant_id()
              AND (@company::uuid IS NULL OR a.company_id = @company)
              AND (@prefix::text IS NULL OR a.action LIKE @prefix || '%')
              AND (@from::timestamptz IS NULL OR a.at >= @from) AND (@to::timestamptz IS NULL OR a.at < @to)
              AND (@before::bigint IS NULL OR a.seq < @before)
            ORDER BY a.seq DESC LIMIT @take
            """, new { company = q.CompanyId, prefix, from = q.From, to = q.To, before, take = size + 1 })).ToList();
        var next = rows.Count > size ? Paging.Encode(rows[size - 1].Seq.ToString(CultureInfo.InvariantCulture)) : null;
        return new Page<AuditEntryDto>(rows.Take(size).ToList(), next);
    }

    public async Task<AuditVerification> VerifyAsync(DbSession s)
    {
        s.Context.RequireOffice(Permission.OfficeAuditRead);
        var v = await s.QuerySingleAsync<(long? BrokenSeq, long Entries, long? LastAnchorSeq, DateTime? LastAnchoredAt)>(
            "SELECT broken_seq, entries, last_anchor_seq, last_anchored_at FROM app.audit_verify_current()");
        await s.AuditAsync("security.audit_verified", "office", null, null, new { intact = v.BrokenSeq is null });
        return new AuditVerification(v.BrokenSeq is null, v.BrokenSeq, v.Entries, time.GetUtcNow(), v.LastAnchorSeq,
            v.LastAnchoredAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null);
    }

    /// <summary>Streams the audit log (office scope) as CSV; bounded to one year per request.</summary>
    public async Task<int> ExportCsvAsync(DbSession s, DateTimeOffset from, DateTimeOffset to, Stream output)
    {
        s.Context.RequireOffice(Permission.OfficeAuditRead);
        if (to <= from || to - from > TimeSpan.FromDays(366)) throw AppException.Invalid("RANGE_INVALID", "Zakres eksportu: maksymalnie 366 dni.");
        var rows = await s.QueryAsync<AuditEntryDto>("""
            SELECT a.seq, a.at, a.actor_user_id, NULL::text AS actor_name, a.actor_kind, a.company_id, a.action, a.object_type, a.object_id, a.details::text AS details
            FROM app.audit_log a WHERE a.tenant_id = app.tenant_id() AND a.at >= @from AND a.at < @to ORDER BY a.seq
            """, new { from, to });
        await using var w = new StreamWriter(output, new UTF8Encoding(true), leaveOpen: true) { NewLine = "\r\n" };
        await w.WriteLineAsync("seq;at_utc;actor_user_id;actor_kind;company_id;action;object_type;object_id;details");
        var n = 0;
        foreach (var r in rows)
        {
            await w.WriteLineAsync(string.Join(';', r.Seq.ToString(CultureInfo.InvariantCulture), r.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                r.ActorUserId?.ToString() ?? "", r.ActorKind, r.CompanyId?.ToString() ?? "", Csv.Cell(r.Action), Csv.Cell(r.ObjectType), Csv.Cell(r.ObjectId), Csv.Cell(r.Details)));
            n++;
        }
        await s.AuditAsync("security.audit_exported", "office", null, null, new { rows = n });
        return n;
    }
}

/// <summary>CSV cell encoding for exports: semicolon separated, quoted when needed, spreadsheet formula prefixes neutralized.</summary>
public static class Csv
{
    public static string Cell(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }

    public static string Num(decimal? d) => d?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
}

// ------------------------------------------------------------------------------------------------------------------------------
// Data exports (documents, findings, offboarding package)
// ------------------------------------------------------------------------------------------------------------------------------

public sealed record DataExportRequest(string Kind, DateOnly? From = null, DateOnly? To = null);
public sealed record DataExportPayload(Guid ExportId, string Kind, DateOnly? From, DateOnly? To);
public sealed record DataExportDto(Guid Id, string Kind, string Status, long? RowCount, DateTimeOffset RequestedAt, DateTimeOffset? ReadyAt, DateTimeOffset? ExpiresAt,
    string? ErrorCode, Guid RequestedBy);

public sealed class DataExportService(ObjectStorage storage, TimeProvider time)
{
    public const string JobKind = "export.data";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly HashSet<string> Kinds = ["DOCUMENTS_CSV", "FINDINGS_CSV", "OFFBOARDING", "INVOICE_XML_ZIP"];

    public async Task<Guid> RequestAsync(DbSession s, Guid companyId, DataExportRequest r)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        if (!Kinds.Contains(r.Kind)) throw AppException.Invalid("EXPORT_KIND_INVALID", "Nieobsługiwany rodzaj eksportu.");
        if (r.From is not null && r.To is not null && r.To < r.From) throw AppException.Invalid("RANGE_INVALID", "Nieprawidłowy zakres dat.");
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.data_exports (tenant_id, id, company_id, kind, parameters, requested_by) VALUES (app.tenant_id(), @id, @companyId, @kind, @p::jsonb, @u)
            """, new { id, companyId, kind = r.Kind, p = DbSession.ToJson(new { r.From, r.To }), u = s.Context.UserId });
        await s.EnqueueAsync(new JobRequest(JobKind, $"export:{id:N}", companyId, new DataExportPayload(id, r.Kind, r.From, r.To), Priority: 50, MaxAttempts: 3,
            RequestedBy: s.Context.UserId));
        await s.AuditAsync("data.export_requested", "data_export", id.ToString(), companyId, new { kind = r.Kind });
        return id;
    }

    public async Task<IReadOnlyList<DataExportDto>> ListAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        return (await s.QueryAsync<DataExportDto>("""
            SELECT id, kind, CASE WHEN status = 'READY' AND expires_at < now() THEN 'EXPIRED' ELSE status END AS status, row_count, requested_at, ready_at, expires_at, error_code, requested_by
            FROM app.data_exports WHERE company_id = @companyId ORDER BY requested_at DESC LIMIT 50
            """, new { companyId })).ToList();
    }

    public async Task<(StoredObject Meta, string FileName)> DownloadAsync(DbSession s, Guid companyId, Guid id, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var e = await s.QuerySingleOrDefaultAsync<(string Kind, string Status, Guid? ObjectId, DateTimeOffset? ExpiresAt)?>(
            "SELECT kind, status, object_id, expires_at FROM app.data_exports WHERE company_id = @companyId AND id = @id", new { companyId, id }) ?? throw AppException.NotFound("Eksport");
        if (e.Status != "READY" || e.ObjectId is null) throw AppException.Conflict("EXPORT_NOT_READY", "Eksport nie jest gotowy.");
        if (e.ExpiresAt < time.GetUtcNow()) throw AppException.Conflict("EXPORT_EXPIRED", "Eksport wygasł — zleć go ponownie.");
        var meta = await storage.ReadAsync(s, companyId, e.ObjectId.Value, output);
        await s.AuditAsync("data.export_downloaded", "data_export", id.ToString(), companyId, new { kind = e.Kind });
        var ext = e.Kind.EndsWith("_CSV", StringComparison.Ordinal) ? "csv" : "zip";
        return (meta, $"invoiceos-{e.Kind.ToLowerInvariant()}-{id:N}.{ext}");
    }

    /// <summary>Worker: builds the export into a temporary encrypted object. Bounded queries, streamed output, no payload in logs.</summary>
    public async Task ProcessAsync(DbSession s, ClaimedJob job)
    {
        var companyId = job.CompanyId!.Value;
        var p = job.PayloadAs<DataExportPayload>();
        var state = await s.ExecuteScalarAsync<string>("SELECT status FROM app.data_exports WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id = p.ExportId });
        if (state is not ("QUEUED" or "RUNNING")) return;
        var tmp = Path.Combine(Path.GetTempPath(), $"invoiceos-export-{Guid.NewGuid():N}");
        long rows;
        try
        {
            await using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose))
            {
                switch (p.Kind)
                {
                    case "DOCUMENTS_CSV": rows = await WriteDocumentsCsvAsync(s, companyId, p.From, p.To, f); break;
                    case "FINDINGS_CSV": rows = await WriteFindingsCsvAsync(s, companyId, f); break;
                    case "INVOICE_XML_ZIP":
                    case "OFFBOARDING":
                        rows = await WriteZipAsync(s, companyId, p, f); break;
                    default: throw AppException.Invalid("EXPORT_KIND_INVALID", "Nieobsługiwany rodzaj eksportu.");
                }
                f.Position = 0;
                var ct = p.Kind.EndsWith("_CSV", StringComparison.Ordinal) ? "text/csv" : "application/zip";
                var obj = await storage.PutAsync(s, companyId, "EXPORT", ct, f, job.RequestedBy);
                await s.ExecuteAsync("""
                    UPDATE app.data_exports SET status = 'READY', object_id = @obj, row_count = @rows, ready_at = now(), expires_at = @exp WHERE company_id = @companyId AND id = @id
                    """, new { companyId, id = p.ExportId, obj = obj.Id, rows, exp = time.GetUtcNow().Add(Retention) });
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        await s.AuditAsync("data.export_ready", "data_export", p.ExportId.ToString(), companyId, new { kind = p.Kind, rows });
    }

    public static Task FailAsync(DbSession s, Guid companyId, Guid exportId, string code) => s.ExecuteAsync(
        "UPDATE app.data_exports SET status = 'FAILED', error_code = left(@code, 100) WHERE company_id = @companyId AND id = @exportId AND status IN ('QUEUED','RUNNING')",
        new { companyId, exportId, code });

    private static async Task<long> WriteDocumentsCsvAsync(DbSession s, Guid companyId, DateOnly? from, DateOnly? to, Stream output)
    {
        await using var w = new StreamWriter(output, new UTF8Encoding(true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        await w.WriteLineAsync("document_id;source;ksef_number;invoice_number;document_type;direction;issuer_nip;issuer_name;buyer_nip;buyer_name;issue_date;currency;net_total;vat_total;gross_total;gross_status;posting_state;original_sha256;ingested_at_utc");
        long n = 0;
        Guid? after = null;
        while (true)
        {
            var batch = (await s.QueryAsync<(Guid Id, string Source, string? Ksef, string? Number, string? Type, string Direction, string? IssuerNip, string? IssuerName,
                string? BuyerNip, string? BuyerName, DateOnly? IssueDate, string? Currency, decimal? Net, decimal? Vat, decimal? Gross, string GrossStatus, string PostingState,
                byte[] Sha, DateTimeOffset IngestedAt)>("""
                SELECT id, source, ksef_number, invoice_number, document_type, direction, issuer_nip, issuer_name, buyer_nip, buyer_name, issue_date, currency,
                       net_total, vat_total, gross_total, gross_status, posting_state, original_sha256, ingested_at
                FROM app.documents WHERE company_id = @companyId AND (@from::date IS NULL OR issue_date >= @from) AND (@to::date IS NULL OR issue_date <= @to)
                  AND (@after::uuid IS NULL OR id > @after) ORDER BY id LIMIT 2000
                """, new { companyId, from, to, after })).ToList();
            if (batch.Count == 0) break;
            foreach (var d in batch)
            {
                await w.WriteLineAsync(string.Join(';', d.Id, d.Source, Csv.Cell(d.Ksef), Csv.Cell(d.Number), Csv.Cell(d.Type), d.Direction, Csv.Cell(d.IssuerNip), Csv.Cell(d.IssuerName),
                    Csv.Cell(d.BuyerNip), Csv.Cell(d.BuyerName), d.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", d.Currency ?? "", Csv.Num(d.Net), Csv.Num(d.Vat),
                    Csv.Num(d.Gross), d.GrossStatus, d.PostingState, Convert.ToHexStringLower(d.Sha), d.IngestedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)));
                n++;
            }
            after = batch[^1].Id;
        }
        return n;
    }

    private static async Task<long> WriteFindingsCsvAsync(DbSession s, Guid companyId, Stream output)
    {
        await using var w = new StreamWriter(output, new UTF8Encoding(true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        await w.WriteLineAsync("finding_id;module;code;severity;match_status;comparison_status;posting_status;coverage_status;review_status;reason_code;period_from;period_to;amount_delta;currency;resolution_code;updated_at_utc");
        var rows = await s.QueryAsync<(Guid Id, string Module, string Code, string Severity, string Match, string Comparison, string Posting, string Coverage, string Review,
            string Reason, DateOnly? PFrom, DateOnly? PTo, decimal? Delta, string? Currency, string? Resolution, DateTimeOffset UpdatedAt)>("""
            SELECT id, module, code, severity, match_status, comparison_status, posting_status, coverage_status, review_status, reason_code, period_from, period_to,
                   amount_delta, currency, resolution_code, updated_at
            FROM app.findings WHERE company_id = @companyId ORDER BY updated_at DESC LIMIT 200000
            """, new { companyId });
        long n = 0;
        foreach (var f in rows)
        {
            await w.WriteLineAsync(string.Join(';', f.Id, f.Module, f.Code, f.Severity, f.Match, f.Comparison, f.Posting, f.Coverage, f.Review, Csv.Cell(f.Reason),
                f.PFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", f.PTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", Csv.Num(f.Delta),
                f.Currency ?? "", Csv.Cell(f.Resolution), f.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)));
            n++;
        }
        return n;
    }

    private async Task<long> WriteZipAsync(DbSession s, Guid companyId, DataExportPayload p, Stream output)
    {
        long n = 0;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (p.Kind == "OFFBOARDING")
            {
                await using (var e = zip.CreateEntry("documents.csv", CompressionLevel.Optimal).Open()) n += await WriteDocumentsCsvAsync(s, companyId, null, null, e);
                await using (var e = zip.CreateEntry("findings.csv", CompressionLevel.Optimal).Open()) n += await WriteFindingsCsvAsync(s, companyId, e);
                // Original source files (immutable, exactly as received).
                var originals = await s.QueryAsync<(Guid Id, Guid ObjectId, string Source)>(
                    "SELECT id, original_object_id, source FROM app.documents WHERE company_id = @companyId AND original_object_id IS NOT NULL AND source IN ('KSEF','MANUAL_XML') ORDER BY id LIMIT 100000",
                    new { companyId });
                foreach (var o in originals)
                {
                    await using var e = zip.CreateEntry($"originals/{o.Source.ToLowerInvariant()}/{o.Id:N}.xml", CompressionLevel.Optimal).Open();
                    await storage.ReadAsync(s, companyId, o.ObjectId, e);
                }
            }
            var invoices = await s.QueryAsync<(Guid Id, string? Number, Guid XmlObjectId, Guid? UpoObjectId)>("""
                SELECT i.id, i.number, v.xml_object_id, i.upo_object_id FROM app.invoices i
                JOIN app.invoice_versions v ON v.tenant_id = i.tenant_id AND v.company_id = i.company_id AND v.invoice_id = i.id AND v.version = i.current_version
                WHERE i.company_id = @companyId AND v.xml_object_id IS NOT NULL
                  AND (@from::date IS NULL OR i.issue_date >= @from) AND (@to::date IS NULL OR i.issue_date <= @to)
                ORDER BY i.id LIMIT 50000
                """, new { companyId, from = p.From, to = p.To });
            foreach (var i in invoices)
            {
                await using (var e = zip.CreateEntry($"invoices/{i.Id:N}.xml", CompressionLevel.Optimal).Open()) await storage.ReadAsync(s, companyId, i.XmlObjectId, e);
                if (i.UpoObjectId is not null)
                {
                    await using var e = zip.CreateEntry($"invoices/{i.Id:N}.upo.xml", CompressionLevel.Optimal).Open();
                    await storage.ReadAsync(s, companyId, i.UpoObjectId.Value, e);
                }
                n++;
            }
        }
        return n;
    }
}

// ------------------------------------------------------------------------------------------------------------------------------
// Optional private AI: suggestions only, default off, DEMO mock only for DEMO companies, private provider fails closed.
// ------------------------------------------------------------------------------------------------------------------------------

/// <summary>Model port. Receives only minimized, redacted input; returns raw text that is validated independently.</summary>
public interface IClassificationModel
{
    string ModelId { get; }
    string Mode { get; }
    Task<string> ClassifyAsync(ClassificationInput input, CancellationToken ct);
}

/// <summary>Synthetic DEMO model: deterministic keyword categories, never an account. Labelled MOCK_DEMO and only usable on DEMO companies.</summary>
public sealed class DemoClassificationModel : IClassificationModel
{
    public string ModelId => "demo-keyword-classifier/1";
    public string Mode => "MOCK_DEMO";

    private static readonly (string Keyword, string Category)[] Keywords =
    [
        ("paliw", "FUEL"), ("benzyn", "FUEL"), ("olej napędowy", "FUEL"), ("najem", "RENT"), ("czynsz", "RENT"), ("energi", "UTILITIES"), ("gaz", "UTILITIES"),
        ("woda", "UTILITIES"), ("licencj", "IT"), ("hosting", "IT"), ("oprogramowan", "IT"), ("usług", "SERVICES"), ("doradztw", "SERVICES"), ("materiał", "MATERIALS"),
        ("towar", "GOODS"),
    ];

    public Task<string> ClassifyAsync(ClassificationInput input, CancellationToken ct)
    {
        var text = input.RedactedText.ToLowerInvariant();
        foreach (var (k, c) in Keywords)
            if (text.Contains(k, StringComparison.Ordinal)) return Task.FromResult($$"""{"accountCode":null,"category":"{{c}}","confidence":0.70,"abstain":false}""");
        return Task.FromResult("""{"accountCode":null,"category":null,"confidence":0,"abstain":true}""");
    }
}

/// <summary>Private (self-hosted, EU) model endpoint. Not configured in this build: every call fails closed.</summary>
public sealed class UnconfiguredPrivateModel : IClassificationModel
{
    public string ModelId => "private-unconfigured";
    public string Mode => "PRIVATE";
    public Task<string> ClassifyAsync(ClassificationInput input, CancellationToken ct) =>
        throw new AppException(AppErrorKind.Unavailable, "AI_PROVIDER_NOT_CONFIGURED", "Prywatny model AI nie jest skonfigurowany.");
}

public sealed record AiSuggestRequest(IReadOnlyList<Guid> DocumentIds);
public sealed record AiSuggestPayload(IReadOnlyList<Guid> DocumentIds, string Mode);
public sealed record AiSuggestionDto(Guid Id, Guid DocumentId, string? InvoiceNumber, string ModelId, string ModelMode, string Verdict, string ReasonCode,
    string? AccountCode, string? Category, decimal? Confidence, string ReviewStatus, DateTimeOffset CreatedAt);
public sealed record AiReview(bool Accept);

public sealed class AiSuggestionService(IEnumerable<IClassificationModel> models)
{
    public const string JobKind = "ai.suggest";
    public const int MaxDocuments = 100;
    public static readonly IReadOnlySet<string> Categories = new HashSet<string>(["FUEL", "RENT", "UTILITIES", "IT", "SERVICES", "MATERIALS", "GOODS", "OTHER"]);

    public bool PrivateAvailable => false;

    public async Task<Guid> RequestAsync(DbSession s, Guid companyId, AiSuggestRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.AiUse);
        var ids = (r.DocumentIds ?? []).Distinct().ToList();
        if (ids.Count is < 1 or > MaxDocuments) throw AppException.Invalid("AI_BATCH_INVALID", $"Wybierz od 1 do {MaxDocuments} dokumentów.");
        var mode = await s.ExecuteScalarAsync<string>("SELECT ai_mode FROM app.company_settings WHERE company_id = @companyId", new { companyId });
        if (mode is null or "OFF") throw AppException.Conflict("AI_DISABLED", "Funkcje AI są wyłączone dla tej firmy.");
        if (mode == "PRIVATE" && !PrivateAvailable) throw new AppException(AppErrorKind.Unavailable, "AI_PROVIDER_NOT_CONFIGURED", "Prywatny model AI nie jest skonfigurowany.");
        var found = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.documents WHERE company_id = @companyId AND id = ANY(@ids)", new { companyId, ids = ids.ToArray() });
        if (found != ids.Count) throw AppException.NotFound("Dokument");
        var key = Hashing.Sha256Hex(Encoding.UTF8.GetBytes(string.Join(',', ids.OrderBy(x => x))));
        var job = await s.EnqueueAsync(new JobRequest(JobKind, $"ai:{key}", companyId, new AiSuggestPayload(ids, mode), Priority: 80, MaxAttempts: 2, RequestedBy: s.Context.UserId));
        await s.AuditAsync("ai.suggest_requested", "company", companyId.ToString(), companyId, new { documents = ids.Count, mode });
        return job.JobId;
    }

    /// <summary>Worker: minimizes and redacts input, calls the configured model, validates output against the approved chart, stores the verdict.
    /// Nothing is posted or changed — suggestions wait for human review.</summary>
    public async Task<int> ProcessAsync(DbSession s, ClaimedJob job, CancellationToken ct)
    {
        var companyId = job.CompanyId!.Value;
        var p = job.PayloadAs<AiSuggestPayload>();
        var current = await s.QuerySingleOrDefaultAsync<(string Mode, bool IsDemo)?>(
            "SELECT st.ai_mode, c.is_demo FROM app.company_settings st JOIN app.companies c ON c.tenant_id = st.tenant_id AND c.id = st.company_id WHERE st.company_id = @companyId",
            new { companyId });
        if (current is null || current.Value.Mode != p.Mode || p.Mode == "OFF") return 0; // settings changed since request: do nothing
        if (p.Mode == "MOCK_DEMO" && !current.Value.IsDemo) throw new AppException(AppErrorKind.Forbidden, "AI_DEMO_ONLY", "Model DEMO dostępny tylko dla firm DEMO.");
        var model = models.FirstOrDefault(m => m.Mode == p.Mode) ?? throw new AppException(AppErrorKind.Unavailable, "AI_PROVIDER_NOT_CONFIGURED", "Model AI nie jest skonfigurowany.");
        var chart = await ChartService.ApprovedAsync(s, companyId) ?? new ChartOfAccounts(Guid.Empty, new Dictionary<string, ChartAccount>());
        var docs = await s.QueryAsync<(Guid Id, string Direction, string? DocumentType, string Normalized)>(
            "SELECT id, direction, document_type, normalized::text FROM app.documents WHERE company_id = @companyId AND id = ANY(@ids)", new { companyId, ids = p.DocumentIds.ToArray() });
        var n = 0;
        foreach (var d in docs)
        {
            var nd = DocumentWriter.Deserialize(d.Normalized);
            var text = string.Join(" | ", (nd?.Lines ?? []).Where(l => l.Description.IsPresent).Select(l => l.Description.Value).Take(20));
            var input = new ClassificationInput(d.Id.ToString(), SuggestionGuard.Redact(text), d.Direction, d.DocumentType);
            var inputHash = Hashing.Sha256Hex(Encoding.UTF8.GetBytes(input.RedactedText + "|" + input.Direction + "|" + input.DocumentType));
            var raw = await model.ClassifyAsync(input, ct);
            var v = SuggestionGuard.Validate(raw, chart, Categories, model.ModelId, model.Mode);
            await s.ExecuteAsync("""
                INSERT INTO app.ai_suggestions (tenant_id, company_id, document_id, model_id, model_mode, verdict, reason_code, account_code, category, confidence, input_hash)
                VALUES (app.tenant_id(), @companyId, @doc, @modelId, @mode, @verdict, @reason, @account, @category, @confidence, @inputHash)
                """, new
            {
                companyId, doc = d.Id, modelId = v.ModelId, mode = v.ModelMode, verdict = v.Verdict.ToString(), reason = v.ReasonCode,
                account = v.Verdict == SuggestionVerdict.Valid ? v.Suggestion?.AccountCode : null,
                category = v.Verdict == SuggestionVerdict.Valid ? v.Suggestion?.Category : null,
                confidence = v.Suggestion?.Confidence, inputHash,
            });
            n++;
        }
        await s.AuditAsync("ai.suggestions_created", "company", companyId.ToString(), companyId, new { count = n, mode = model.Mode });
        return n;
    }

    public async Task<IReadOnlyList<AiSuggestionDto>> ListAsync(DbSession s, Guid companyId, string? reviewStatus)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<AiSuggestionDto>("""
            SELECT a.id, a.document_id, d.invoice_number, a.model_id, a.model_mode, a.verdict, a.reason_code, a.account_code, a.category, a.confidence, a.review_status, a.created_at
            FROM app.ai_suggestions a JOIN app.documents d ON d.tenant_id = a.tenant_id AND d.company_id = a.company_id AND d.id = a.document_id
            WHERE a.company_id = @companyId AND (@reviewStatus::text IS NULL OR a.review_status = @reviewStatus)
            ORDER BY a.created_at DESC LIMIT 500
            """, new { companyId, reviewStatus })).ToList();
    }

    /// <summary>Records the human decision. Accepting does not post or change anything; it is evidence for rule authoring and evaluation.</summary>
    public async Task ReviewAsync(DbSession s, Guid companyId, Guid id, AiReview r)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        var n = await s.ExecuteAsync("""
            UPDATE app.ai_suggestions SET review_status = @st, reviewed_by = @u, reviewed_at = now()
            WHERE company_id = @companyId AND id = @id AND review_status = 'PENDING' AND (verdict = 'Valid' OR @st = 'REJECTED')
            """, new { companyId, id, st = r.Accept ? "ACCEPTED" : "REJECTED", u = s.Context.UserId });
        if (n == 0) throw AppException.Conflict("SUGGESTION_NOT_REVIEWABLE", "Sugestia została już oceniona lub nie jest prawidłowa.");
        await s.AuditAsync(r.Accept ? "ai.suggestion_accepted" : "ai.suggestion_rejected", "ai_suggestion", id.ToString(), companyId);
    }
}

// ------------------------------------------------------------------------------------------------------------------------------
// Today: attention items across granted companies (counts only; details live in each module).
// ------------------------------------------------------------------------------------------------------------------------------

public sealed record AttentionItem(Guid CompanyId, string CompanyName, string Kind, string Severity, long Count, string Label);
public sealed record FindingCount(string Severity, string Status, long Count);

public sealed class TodayService
{
    public async Task<IReadOnlyList<AttentionItem>> AttentionAsync(DbSession s)
    {
        var granted = s.Context.Companies.Where(kv => (kv.Value & Permission.DocumentsRead) != 0).Select(kv => kv.Key).ToArray();
        if (granted.Length == 0) return [];
        var rows = await s.QueryAsync<AttentionItem>("""
            WITH g AS (SELECT id, name FROM app.companies WHERE tenant_id = app.tenant_id() AND id = ANY(@granted) AND archived_at IS NULL)
            SELECT g.id AS company_id, g.name AS company_name, 'INVOICE_UNKNOWN_OUTCOME' AS kind, 'High' AS severity, count(*) AS count,
                   'Faktury z nieznanym wynikiem wysyłki — trwa uzgadnianie z KSeF' AS label
            FROM app.invoices i JOIN g ON g.id = i.company_id WHERE i.status = 'SubmittedUnknown' GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'INVOICE_REJECTED_OR_FAILED', 'High', count(*), 'Faktury odrzucone lub niewysłane'
            FROM app.invoices i JOIN g ON g.id = i.company_id WHERE i.status IN ('Rejected','Failed') GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'OFFLINE_DEADLINE', 'High', count(*), 'Faktury offline czekające na wysłanie do KSeF'
            FROM app.invoices i JOIN g ON g.id = i.company_id WHERE i.status = 'OfflineIssued' GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'IMPORT_FAILED', 'Medium', count(*), 'Nieudane importy (7 dni)'
            FROM app.import_jobs j JOIN g ON g.id = j.company_id WHERE j.status = 'FAILED' AND j.created_at > now() - interval '7 days' GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'CONNECTION_PROBLEM', 'High', count(*), 'Połączenia wymagające uwagi (błąd, wygasłe, wkrótce wygasają)'
            FROM app.connections c JOIN g ON g.id = c.company_id
            WHERE c.status IN ('ERROR','EXPIRED') OR (c.status = 'ACTIVE' AND c.expires_at < now() + interval '14 days') GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'POSTINGS_TO_REVIEW', 'Medium', count(*), 'Propozycje dekretów do przeglądu'
            FROM app.posting_proposals p JOIN g ON g.id = p.company_id WHERE p.mode = 'ACTIVE' AND p.status = 'NEEDS_REVIEW' GROUP BY g.id, g.name
            UNION ALL
            SELECT g.id, g.name, 'BANK_TO_REVIEW', 'Low', count(*), 'Powiązania płatności do potwierdzenia'
            FROM app.payment_links l JOIN g ON g.id = l.company_id WHERE l.status = 'PROPOSED' GROUP BY g.id, g.name
            """, new { granted });
        static int Rank(string sev) => sev switch { "High" => 0, "Medium" => 1, _ => 2 };
        return rows.OrderBy(r => Rank(r.Severity)).ThenByDescending(r => r.Count).ThenBy(r => r.CompanyName, StringComparer.Ordinal).ToList();
    }
}
