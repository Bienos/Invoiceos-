using System.Globalization;
using System.Text;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Imports;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Connect;

public sealed record DocumentListItem(Guid Id, string Source, string? KsefNumber, string? InvoiceNumber, string? DocumentType, string Direction, string? IssuerNip,
    string? IssuerName, string? BuyerNip, string? BuyerName, DateOnly? IssueDate, string? Currency, decimal? GrossTotal, string GrossStatus, string PostingState,
    bool OutOfKsefScope, bool IsDemo, DateTimeOffset IngestedAt, int OpenFindings);

public sealed record DocumentQuery(string? Source = null, string? Direction = null, DateOnly? From = null, DateOnly? To = null, string? Search = null,
    bool? WithOpenFindings = null, string? Cursor = null, int? Size = null);

public sealed record DocumentDetail(DocumentListItem Summary, string SchemaVersion, string ParserVersion, string NormalizedJson, Guid? OriginalObjectId,
    string OriginalSha256, long? OriginalSize, Guid SnapshotId, string SnapshotCoverage, string? SnapshotCoverageReason, IReadOnlyList<RelatedFinding> Findings,
    IReadOnlyList<RelatedPayment> Payments, IReadOnlyList<RelatedPosting> Postings);
public sealed record RelatedFinding(Guid Id, string Code, string Severity, string ReviewStatus, string ReasonCode);
public sealed record RelatedPayment(Guid LinkId, Guid TransactionId, DateOnly BookingDate, decimal AllocatedAmount, string Currency, string Status);
public sealed record RelatedPosting(Guid Id, string Mode, string Outcome, string Status, string? RuleKey);

/// <summary>Read-only visualization of a stored document built only from normalized fields (no invented data). Each value keeps its
/// provenance status; DERIVED values are computed by InvoiceOS and labelled as such; INVALID never exposes the raw source text.</summary>
public sealed record VisValue(string? Value, string Status, string? SourcePath);
public sealed record VisLine(int LineNo, VisValue Description, VisValue Quantity, VisValue UnitNetPrice, VisValue NetAmount, VisValue VatRate, bool BeforeCorrection);
public sealed record DocumentVisualization(Guid Id, string Source, string Direction, bool IsDemo, string SchemaVersion, string ParserVersion, string OriginalSha256,
    VisValue KsefNumber, VisValue InvoiceNumber, VisValue DocumentType, VisValue IssuerName, VisValue IssuerNip, VisValue BuyerName, VisValue BuyerNip,
    VisValue IssueDate, VisValue SaleDate, VisValue Currency, VisValue NetTotal, VisValue VatTotal, VisValue GrossTotal,
    IReadOnlyList<VisLine> Lines, IReadOnlyList<string> CorrectedKsefNumbers, IReadOnlyList<string> CorrectedInvoiceNumbers, int ValidationIssues,
    VisDetails? Details);
/// <summary>Addresses and payment terms read at display time from the hash-verified FA(3) original (<see cref="Fa3Details"/>); null for
/// sources without an XML original. Bank accounts are masked.</summary>
public sealed record VisDetails(VisAddress? Seller, VisAddress? Buyer, VisPayment? Payment, IReadOnlyList<VisAnnotation>? Annotations,
    VisCorrection? Correction, VisSettlement? Settlement, VisTerms? Terms, IReadOnlyList<VisKeyValue> AdditionalDescriptions, VisFooter? Footer);
public sealed record VisAnnotation(string Element, VisValue Text, IReadOnlyList<VisValue> Details);
public sealed record VisCorrection(VisValue Reason, VisValue TypeCode, VisValue TypeLabel);
public sealed record VisAmount(VisValue Amount, VisValue Reason);
public sealed record VisSettlement(IReadOnlyList<VisAmount> Charges, VisValue ChargesTotal, IReadOnlyList<VisAmount> Deductions, VisValue DeductionsTotal,
    VisValue DueAmount, VisValue OverpaidToSettle);
public sealed record VisReference(VisValue Date, VisValue Number);
public sealed record VisTerms(IReadOnlyList<VisReference> Contracts, IReadOnlyList<VisReference> Orders, IReadOnlyList<VisValue> BatchNumbers, VisValue DeliveryTerms,
    VisValue ContractRate, VisValue ContractCurrency, int TransportEntries);
public sealed record VisKeyValue(VisValue LineNo, VisValue Key, VisValue Value);
public sealed record VisRegister(VisValue FullName, VisValue Krs, VisValue Regon, VisValue Bdo);
public sealed record VisFooter(IReadOnlyList<VisValue> Texts, IReadOnlyList<VisRegister> Registers);
public sealed record VisAddress(VisValue CountryCode, VisValue Line1, VisValue Line2);
public sealed record VisDueDate(VisValue Date, VisValue Description);
public sealed record VisPayment(VisValue Paid, VisValue PaidDate, VisValue PartialPaymentMarker, IReadOnlyList<VisDueDate> DueDates, VisValue FormCode,
    VisValue FormLabel, VisValue OtherFormDescription, IReadOnlyList<VisValue> BankAccountsMasked);

public sealed record ImportJobDto(Guid Id, string Kind, string Status, long? RowsRead, long? RowsAccepted, long? RowsRejected, string Rejections, string? ErrorCode,
    Guid? SnapshotId, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt);
public sealed record SnapshotDto(Guid Id, string Source, DateOnly? PeriodFrom, DateOnly? PeriodTo, string[] Directions, string[] PostingStates, string CoverageStatus,
    string? CoverageReason, long? RecordCount, long? DeclaredCount, string? SourceSystem, DateTimeOffset CreatedAt);

public sealed class DocumentService(ObjectStorage storage)
{
    public async Task<Page<DocumentListItem>> ListAsync(DbSession s, Guid companyId, DocumentQuery q)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var size = Paging.Size(q.Size);
        var cur = Paging.Decode(q.Cursor);
        DateOnly? curDate = cur is { Length: 2 } && cur[0] != "" ? DateOnly.Parse(cur[0], CultureInfo.InvariantCulture) : null;
        var curNull = cur is { Length: 2 } && cur[0] == "";
        Guid? curId = cur is { Length: 2 } ? Guid.Parse(cur[1]) : null;
        var search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim();
        if (search is { Length: > 100 }) search = search[..100];
        // Search is a case-insensitive prefix match on invoice number and a prefix match on KSeF number / NIPs, written with leakproof
        // operators so the prefix indexes stay usable under RLS (see migration 0017). % and _ are ordinary characters.
        var rows = (await s.QueryAsync<DocumentListItem>("""
            SELECT d.id, d.source, d.ksef_number, d.invoice_number, d.document_type, d.direction, d.issuer_nip, d.issuer_name, d.buyer_nip, d.buyer_name,
                   d.issue_date, d.currency, d.gross_total, d.gross_status, d.posting_state, d.out_of_ksef_scope, d.is_demo, d.ingested_at,
                   (SELECT count(*)::int FROM app.finding_document_links l
                      JOIN app.findings f ON f.tenant_id = l.tenant_id AND f.company_id = l.company_id AND f.id = l.finding_id
                      WHERE l.tenant_id = d.tenant_id AND l.company_id = d.company_id AND l.document_id = d.id
                        AND f.review_status IN ('OPEN','IN_REVIEW','REOPENED')) AS open_findings
            FROM app.documents d
            WHERE d.tenant_id = app.tenant_id() AND d.company_id = @companyId
              AND (@source::text IS NULL OR d.source = @source)
              AND (@direction::text IS NULL OR d.direction = @direction)
              AND (@from::date IS NULL OR d.issue_date >= @from)
              AND (@to::date IS NULL OR d.issue_date <= @to)
              AND (@search::text IS NULL
                   OR (d.invoice_number_lc ~>=~ lower(@search) AND (app.prefix_upper(lower(@search)) IS NULL OR d.invoice_number_lc ~<~ app.prefix_upper(lower(@search))))
                   OR (d.ksef_number ~>=~ upper(@search) AND (app.prefix_upper(upper(@search)) IS NULL OR d.ksef_number ~<~ app.prefix_upper(upper(@search))))
                   OR (d.issuer_nip ~>=~ @search AND (app.prefix_upper(@search) IS NULL OR d.issuer_nip ~<~ app.prefix_upper(@search)))
                   OR (d.buyer_nip ~>=~ @search AND (app.prefix_upper(@search) IS NULL OR d.buyer_nip ~<~ app.prefix_upper(@search))))
              AND (@curId::uuid IS NULL
                   OR (@curNull AND d.issue_date IS NULL AND d.id < @curId)
                   OR (NOT @curNull AND (d.issue_date < @curDate OR d.issue_date IS NULL OR (d.issue_date = @curDate AND d.id < @curId))))
            ORDER BY d.issue_date DESC NULLS LAST, d.id DESC
            LIMIT @limit
            """, new { companyId, source = q.Source, direction = q.Direction, from = q.From, to = q.To, search, curId, curNull, curDate, limit = size + 1 })).ToList();
        if (q.WithOpenFindings == true) rows = rows.Where(r => r.OpenFindings > 0).ToList();
        string? next = null;
        if (rows.Count > size)
        {
            rows = rows.Take(size).ToList();
            var last = rows[^1];
            next = Paging.Encode(last.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", last.Id.ToString());
        }
        return new Page<DocumentListItem>(rows, next);
    }

    public async Task<DocumentDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var page = await s.QuerySingleOrDefaultAsync<DocumentListItem>("""
            SELECT d.id, d.source, d.ksef_number, d.invoice_number, d.document_type, d.direction, d.issuer_nip, d.issuer_name, d.buyer_nip, d.buyer_name,
                   d.issue_date, d.currency, d.gross_total, d.gross_status, d.posting_state, d.out_of_ksef_scope, d.is_demo, d.ingested_at, 0 AS open_findings
            FROM app.documents d WHERE d.company_id = @companyId AND d.id = @id
            """, new { companyId, id }) ?? throw AppException.NotFound("Dokument");
        var meta = await s.QuerySingleAsync<(string SchemaVersion, string ParserVersion, string Normalized, Guid? OriginalObjectId, byte[] Sha, Guid SnapshotId, string Coverage, string? Reason, long? Size)>("""
            SELECT d.schema_version, d.parser_version, d.normalized::text, d.original_object_id, d.original_sha256, d.snapshot_id, sn.coverage_status, sn.coverage_reason, o.size_bytes
            FROM app.documents d JOIN app.source_snapshots sn ON sn.tenant_id = d.tenant_id AND sn.company_id = d.company_id AND sn.id = d.snapshot_id
            LEFT JOIN app.objects o ON o.tenant_id = d.tenant_id AND o.company_id = d.company_id AND o.id = d.original_object_id
            WHERE d.company_id = @companyId AND d.id = @id
            """, new { companyId, id });
        var findings = (await s.QueryAsync<RelatedFinding>("""
            SELECT f.id, f.code, f.severity, f.review_status, f.reason_code FROM app.finding_document_links l
            JOIN app.findings f ON f.tenant_id = l.tenant_id AND f.company_id = l.company_id AND f.id = l.finding_id
            WHERE l.company_id = @companyId AND l.document_id = @id ORDER BY f.updated_at DESC LIMIT 50
            """, new { companyId, id })).ToList();
        var payments = (await s.QueryAsync<RelatedPayment>("""
            SELECT l.id AS link_id, l.transaction_id, t.booking_date, l.allocated_amount, t.currency, l.status FROM app.payment_links l
            JOIN app.bank_transactions t ON t.tenant_id = l.tenant_id AND t.company_id = l.company_id AND t.id = l.transaction_id
            WHERE l.company_id = @companyId AND l.document_id = @id ORDER BY t.booking_date
            """, new { companyId, id })).ToList();
        var postings = (await s.QueryAsync<RelatedPosting>(
            "SELECT id, mode, outcome, status, rule_key FROM app.posting_proposals WHERE company_id = @companyId AND document_id = @id ORDER BY created_at DESC LIMIT 20",
            new { companyId, id })).ToList();
        return new DocumentDetail(page with { OpenFindings = findings.Count(f => f.ReviewStatus is "OPEN" or "IN_REVIEW" or "REOPENED") }, meta.SchemaVersion, meta.ParserVersion,
            meta.Normalized, meta.OriginalObjectId, Convert.ToHexStringLower(meta.Sha), meta.Size, meta.SnapshotId, meta.Coverage, meta.Reason, findings, payments, postings);
    }

    public async Task<DocumentVisualization> VisualizationAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var row = await s.QuerySingleOrDefaultAsync<(Guid Id, string Source, string Direction, bool IsDemo, string Normalized, byte[] Sha, Guid? OriginalId)>(
            "SELECT id, source, direction, is_demo, normalized::text, original_sha256, original_object_id FROM app.documents WHERE company_id = @companyId AND id = @id",
            new { companyId, id });
        if (row.Id == Guid.Empty) throw AppException.NotFound("Dokument");
        var d = DocumentWriter.Deserialize(row.Normalized) ?? throw new InvalidOperationException("normalized document unreadable");
        return new DocumentVisualization(row.Id, row.Source, row.Direction, row.IsDemo, d.SchemaVersion, d.ParserVersion, Convert.ToHexStringLower(row.Sha),
            V(d.KsefNumber), V(d.InvoiceNumber), V(d.DocumentType), V(d.IssuerName), V(d.IssuerNip), V(d.BuyerName), V(d.BuyerNip),
            V(d.IssueDate), V(d.SaleDate), V(d.Currency), V(d.NetTotalDerived, derived: true), V(d.VatTotalDerived, derived: true), V(d.GrossTotal),
            d.Lines.OrderBy(l => l.LineNo).Select(l => new VisLine(l.LineNo, V(l.Description), V(l.Quantity), V(l.UnitNetPrice), V(l.NetAmount), V(l.VatRate), l.BeforeCorrection)).ToList(),
            d.CorrectedKsefNumbers, d.CorrectedInvoiceNumbers, d.Issues.Count,
            row.OriginalId is { } o && row.Source is "KSEF" or "MANUAL_XML" ? await DetailsAsync(s, companyId, o) : null);
    }

    /// <summary>Reads the original (integrity-verified by <see cref="ObjectStorage.ReadAsync"/>) and extracts addresses and payment
    /// terms. A document that is not FA(3) XML yields null rather than an error: the normalized fields are still shown.</summary>
    private async Task<VisDetails?> DetailsAsync(DbSession s, Guid companyId, Guid objectId)
    {
        using var ms = new MemoryStream();
        await storage.ReadAsync(s, companyId, objectId, ms);
        ms.Position = 0;
        Fa3Details.Result? r;
        try { r = Fa3Details.Extract(SafeXml.Load(ms)); }
        catch (DomainException) { return null; }
        if (r is null) return null;
        static VisAddress? A(Fa3Address? a) => a is null ? null : new VisAddress(V(a.CountryCode), V(a.Line1), V(a.Line2));
        var p = r.Payment;
        static List<VisAmount> Am(IReadOnlyList<Fa3Amount> a) => a.Select(x => new VisAmount(V(x.Amount), V(x.Reason))).ToList();
        static List<VisReference> Rf(IReadOnlyList<Fa3Reference> a) => a.Select(x => new VisReference(V(x.Date), V(x.Number))).ToList();
        var st = r.Settlement;
        var t = r.Terms;
        return new VisDetails(A(r.Seller), A(r.Buyer), p is null ? null : new VisPayment(V(p.Paid), V(p.PaidDate), V(p.PartialPaymentMarker),
            p.DueDates.Select(x => new VisDueDate(V(x.Date), V(x.Description))).ToList(), V(p.FormCode), V(p.FormLabel), V(p.OtherFormDescription),
            p.BankAccountsMasked.Select(x => V(x)).ToList()),
            r.Annotations?.Select(a => new VisAnnotation(a.Element, V(a.Text), a.Details.Select(d => V(d)).ToList())).ToList(),
            r.Correction is { } c ? new VisCorrection(V(c.Reason), V(c.TypeCode), V(c.TypeLabel)) : null,
            st is null ? null : new VisSettlement(Am(st.Charges), V(st.ChargesTotal), Am(st.Deductions), V(st.DeductionsTotal), V(st.DueAmount), V(st.OverpaidToSettle)),
            t is null ? null : new VisTerms(Rf(t.Contracts), Rf(t.Orders), t.BatchNumbers.Select(x => V(x)).ToList(), V(t.DeliveryTerms), V(t.ContractRate),
                V(t.ContractCurrency), t.TransportEntries),
            (r.AdditionalDescriptions ?? []).Select(k => new VisKeyValue(V(k.LineNo), V(k.Key), V(k.Value))).ToList(),
            r.Footer is { } f ? new VisFooter(f.Texts.Select(x => V(x)).ToList(), f.Registers.Select(g => new VisRegister(V(g.FullName), V(g.Krs), V(g.Regon), V(g.Bdo))).ToList()) : null);
    }

    internal static VisValue V<T>(FieldValue<T> f, bool derived = false) => f.Status switch
    {
        FieldStatus.Present => new VisValue(Format(f.Value), derived ? "DERIVED" : "PRESENT", f.SourcePath),
        FieldStatus.Invalid => new VisValue(null, "INVALID", f.SourcePath),
        FieldStatus.NotApplicable => new VisValue(null, "NOT_APPLICABLE", f.SourcePath),
        _ => new VisValue(null, "MISSING", f.SourcePath),
    };

    private static string? Format<T>(T? v) => v switch
    {
        null => null,
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        DateOnly dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture),
    };

    /// <summary>Authorized download of the immutable original (export permission), audited.</summary>
    public async Task<(StoredObject Meta, string FileName)> DownloadOriginalAsync(DbSession s, Guid companyId, Guid id, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var row = await s.QuerySingleOrDefaultAsync<(Guid? ObjectId, string? Ksef, string? Number)>(
            "SELECT original_object_id, ksef_number, invoice_number FROM app.documents WHERE company_id = @companyId AND id = @id", new { companyId, id });
        if (row.ObjectId is null) throw AppException.NotFound("Oryginał dokumentu");
        var meta = await storage.ReadAsync(s, companyId, row.ObjectId.Value, output);
        await s.AuditAsync("document.original_downloaded", "document", id.ToString(), companyId);
        var name = SafeFileName(row.Ksef ?? row.Number ?? id.ToString()) + (meta.ContentType.Contains("xml", StringComparison.Ordinal) ? ".xml" : ".csv");
        return (meta, name);
    }

    public static string SafeFileName(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Take(80)) sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        return sb.Length == 0 ? "dokument" : sb.ToString();
    }

    public async Task<IReadOnlyList<SnapshotDto>> SnapshotsAsync(DbSession s, Guid companyId, string? source)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<SnapshotDto>("""
            SELECT id, source, period_from, period_to, directions, posting_states, coverage_status, coverage_reason, record_count, declared_count, source_system, created_at
            FROM app.source_snapshots WHERE company_id = @companyId AND (@source::text IS NULL OR source = @source) ORDER BY created_at DESC LIMIT 100
            """, new { companyId, source })).ToList();
    }

    public async Task<IReadOnlyList<ImportJobDto>> ImportsAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<ImportJobDto>("""
            SELECT id, kind, status, rows_read, rows_accepted, rows_rejected, rejections::text, error_code, snapshot_id, created_at, finished_at
            FROM app.import_jobs WHERE company_id = @companyId ORDER BY created_at DESC LIMIT 100
            """, new { companyId })).ToList();
    }
}

/// <summary>API side of imports: store originals encrypted, create the import record and enqueue the job in one transaction.</summary>
public sealed class ImportService(ObjectStorage storage, SubscriptionService subscriptions)
{
    public const long MaxUploadBytes = 200L * 1024 * 1024;

    public static Permission RequiredPermission(string kind) => kind switch
    {
        "MANUAL_XML" or "ERP_NEUTRAL" => Permission.DocumentsImport,
        "BANK_CAMT053" or "BANK_CSV" => Permission.BankImport,
        "ORDERS_CSV" => Permission.InvoicesEdit,
        "POSTING_CONFIRMATION" => Permission.PostingsApprove,
        _ => throw AppException.Invalid("IMPORT_KIND_UNSUPPORTED", "Nieobsługiwany rodzaj importu."),
    };

    public async Task<Guid> CreateAsync(DbSession s, Guid companyId, string kind, Stream file, string contentType, Stream? manifest)
    {
        s.Context.RequireWritable(companyId, RequiredPermission(kind));
        await subscriptions.RequireAsync(s, Domain.Commercial.Capability.Write);
        // Early refusal when the month is already at the import cap (the job re-checks with the exact number of new documents).
        if (kind is "MANUAL_XML" or "ERP_NEUTRAL") await subscriptions.RequireDocumentVolumeAsync(s, 1);
        var objectKind = kind switch
        {
            "MANUAL_XML" => "MANUAL_XML",
            "ERP_NEUTRAL" => "ERP_FILE",
            "BANK_CAMT053" or "BANK_CSV" => "BANK_FILE",
            "ORDERS_CSV" => "ORDER_CSV",
            "POSTING_CONFIRMATION" => "POSTING_CONFIRMATION",
            _ => throw AppException.Invalid("IMPORT_KIND_UNSUPPORTED", "Nieobsługiwany rodzaj importu."),
        };
        var obj = await storage.PutAsync(s, companyId, objectKind, contentType, file);
        Guid? manifestId = null;
        if (manifest is not null) manifestId = (await storage.PutAsync(s, companyId, "ERP_MANIFEST", "application/json", manifest)).Id;
        if (kind == "ERP_NEUTRAL" && manifestId is null) throw AppException.Invalid("MANIFEST_REQUIRED", "Import ERP wymaga pliku manifestu.");
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.import_jobs (tenant_id, company_id, id, kind, file_object_id, manifest_object_id, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @kind, @file, @manifestId, @u)
            """, new { companyId, id, kind, file = obj.Id, manifestId, u = s.Context.UserId });
        var jobKind = kind switch
        {
            "MANUAL_XML" => "import.xml",
            "ERP_NEUTRAL" => "import.erp",
            "BANK_CAMT053" or "BANK_CSV" => "import.bank",
            "ORDERS_CSV" => "import.orders",
            _ => "import.posting_confirmation",
        };
        await s.EnqueueAsync(new JobRequest(jobKind, id.ToString(), companyId, new { importId = id }, RequestedBy: s.Context.UserId, MaxAttempts: 3));
        await s.AuditAsync("import.created", "import", id.ToString(), companyId, new { kind, size = obj.Size });
        return id;
    }
}

/// <summary>Worker side of document imports (manual XML incl. ZIP, neutral ERP). Originals are preserved; coverage is explicit.</summary>
public sealed class DocumentImportProcessor(ObjectStorage storage, TimeProvider time, DocumentVolumePolicy? volume = null)
{
    private readonly int _tolerance = (volume ?? new DocumentVolumePolicy()).TolerancePercent;

    /// <summary>Plan volume check after the exact number of new (non-duplicate) documents is known; on refusal the caller rolls back to
    /// its savepoint so the import leaves no snapshot or documents (all or nothing) and is marked FAILED with PLAN_DOCUMENT_LIMIT.</summary>
    private async Task<bool> FitsPlanAsync(DbSession s, long adding)
    {
        try { await SubscriptionService.RequireDocumentVolumeAsync(s, time.GetUtcNow(), adding, _tolerance); return true; }
        catch (AppException ex) when (ex.Code == "PLAN_DOCUMENT_LIMIT") { return false; }
    }

    private const int Batch = 1000;

    private sealed record ImportRow(Guid Id, string Kind, Guid FileObjectId, Guid? ManifestObjectId, string Status);

    private static async Task<ImportRow> LoadAsync(DbSession s, Guid companyId, Guid importId)
    {
        var r = await s.QuerySingleOrDefaultAsync<ImportRow>("SELECT id, kind, file_object_id, manifest_object_id, status FROM app.import_jobs WHERE company_id = @companyId AND id = @importId",
            new { companyId, importId }) ?? throw AppException.NotFound("Import");
        return r;
    }

    public async Task ProcessXmlAsync(DbSession s, ClaimedJob job, Guid importId)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var imp = await LoadAsync(s, companyId, importId);
        if (imp.Status is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") return; // idempotent replay
        var company = await s.QuerySingleAsync<(string Nip, bool IsDemo)>("SELECT nip, is_demo FROM app.companies WHERE id = @companyId", new { companyId });
        var bytes = await storage.ReadBytesAsync(s, companyId, imp.FileObjectId);
        var entries = new List<(string Name, byte[] Content, Guid? ObjectId)>();
        var rejections = new List<object>();
        var isZip = bytes.Length > 4 && bytes[0] == 'P' && bytes[1] == 'K';
        if (isZip)
        {
            try
            {
                foreach (var e in ZipGuard.Extract(new MemoryStream(bytes)))
                {
                    if (!e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) { rejections.Add(new { row = entries.Count + rejections.Count + 1, code = "ZIP_ENTRY_NOT_XML", column = "" }); continue; }
                    var o = await storage.PutBytesAsync(s, companyId, "MANUAL_XML", "application/xml", e.Content);
                    entries.Add((e.Name, e.Content, o.Id));
                }
            }
            catch (DomainException ex)
            {
                await FailAsync(s, companyId, importId, ex.Code);
                return;
            }
        }
        else
        {
            entries.Add(("upload.xml", bytes, imp.FileObjectId));
        }

        await s.Transaction.SaveAsync("xml_import", s.Ct);
        var snapshot = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status, coverage_reason, original_object_id, created_by)
            VALUES (app.tenant_id(), @companyId, @snapshot, 'MANUAL_XML', 'INCOMPLETE', 'MANUAL_UPLOAD_NOT_A_COMPLETE_SOURCE', @obj, @u)
            """, new { companyId, snapshot, obj = imp.FileObjectId, u = job.RequestedBy });
        var docs = new List<DocumentToInsert>();
        var row = 0;
        foreach (var (name, content, objectId) in entries)
        {
            row++;
            try
            {
                var parsed = Fa3Parser.Parse(content, company.Nip, SourceSystem.ManualXml, null);
                if (!parsed.Supported || parsed.Document is null) { rejections.Add(new { row, code = parsed.UnsupportedReason ?? "UNSUPPORTED", column = "" }); continue; }
                var schemaIssues = Domain.Billing.Fa3SchemaValidator.Validate(content);
                var doc = parsed.Document with { Issues = [.. parsed.Document.Issues, .. schemaIssues.Select(i => i with { Code = "XSD_" + i.Code })] };
                // Stored totals are numeric(18,2) (FA(3) TKwotowy also allows at most 2 fraction digits): a value that would be rounded
                // or overflow on insert is rejected with an explicit code instead of being silently changed.
                if (StoredAmountProblem(doc) is { } amountProblem)
                {
                    rejections.Add(new { row, code = "AMOUNT_" + amountProblem.Problem, column = amountProblem.Path });
                    continue;
                }
                docs.Add(new DocumentToInsert(Guid.CreateVersion7(), "MANUAL_XML", objectId, System.Security.Cryptography.SHA256.HashData(content), null, doc));
            }
            catch (DomainException ex)
            {
                rejections.Add(new { row, code = ex.Code, column = "" });
            }
        }
        var inserted = await DocumentWriter.InsertBatchAsync(s, companyId, snapshot, docs, company.IsDemo);
        if (!await FitsPlanAsync(s, inserted.Count))
        {
            await s.Transaction.RollbackAsync("xml_import", s.Ct);
            await FailAsync(s, companyId, importId, "PLAN_DOCUMENT_LIMIT");
            return;
        }
        var duplicates = docs.Count - inserted.Count;
        for (var i = 0; i < duplicates; i++) rejections.Add(new { row = 0, code = "DUPLICATE_ORIGINAL_ALREADY_IMPORTED", column = "" });
        await s.ExecuteAsync("UPDATE app.source_snapshots SET record_count = @n, completed_at = now() WHERE company_id = @companyId AND id = @snapshot",
            new { n = (long)inserted.Count, companyId, snapshot });
        await FinishAsync(s, companyId, importId, snapshot, entries.Count, inserted.Count, rejections);
        await SubscriptionService.RecordUsageAsync(s, time.GetUtcNow(), documents: inserted.Count);
        await OfficeService.MarkStepAsync(s, "first_import");
    }

    public async Task ProcessErpAsync(DbSession s, ClaimedJob job, Guid importId)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var imp = await LoadAsync(s, companyId, importId);
        if (imp.Status is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") return;
        var isDemo = await s.ExecuteScalarAsync<bool>("SELECT is_demo FROM app.companies WHERE id = @companyId", new { companyId });
        ErpManifest manifest;
        try
        {
            if (imp.ManifestObjectId is not { } manifestObjectId) throw new DomainException("MANIFEST_REQUIRED", "ERP import has no manifest.");
            // Strict UTF-8 (optional BOM); malformed, null or mistyped members fail closed as MANIFEST_INVALID (permanent, no retry).
            manifest = ErpManifest.Parse(await storage.ReadBytesAsync(s, companyId, manifestObjectId));
        }
        catch (DomainException ex)
        {
            await FailAsync(s, companyId, importId, ex.Code);
            return;
        }
        var tmp = Path.Combine(Path.GetTempPath(), "ios-erp-" + Guid.NewGuid().ToString("N"));
        await using var csv = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await storage.ReadAsync(s, companyId, imp.FileObjectId, csv);
        csv.Position = 0;

        // Failure atomicity: everything the import writes downstream (snapshot, documents) happens after this savepoint and is rolled
        // back if the file fails mid-way, so a FAILED import leaves no snapshot or documents visible to reconciliation, month-end,
        // document lists or exports. Only the FAILED import row and its audit entry are committed.
        await s.Transaction.SaveAsync("erp_import", s.Ct);
        var snapshot = Guid.CreateVersion7();
        var directions = manifest.Direction switch { "incoming" => new[] { "INCOMING" }, "outgoing" => new[] { "OUTGOING" }, _ => new[] { "INCOMING", "OUTGOING" } };
        await s.ExecuteAsync("""
            INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, period_from, period_to, directions, posting_states, coverage_status, coverage_reason,
              declared_count, original_object_id, manifest_object_id, manifest, source_system, created_by)
            VALUES (app.tenant_id(), @companyId, @snapshot, 'ERP', @from, @to, @directions, @states, 'UNKNOWN', 'IMPORT_IN_PROGRESS', @declared, @file, @man,
              @manifestJson::jsonb, @system, @u)
            """, new
        {
            companyId, snapshot, from = manifest.PeriodFrom!.Value, to = manifest.PeriodTo!.Value, directions, states = manifest.PostingStates.Select(x => x.ToUpperInvariant()).ToArray(),
            declared = manifest.RecordCount, file = imp.FileObjectId, man = imp.ManifestObjectId, manifestJson = DbSession.ToJson(new { manifest.Format, manifest.Completeness, manifest.Direction, manifest.RecordCount, manifest.PostingStates }),
            system = manifest.SourceSystem, u = job.RequestedBy, // length validated by ErpManifest.Validate (<= 100)
        });

        long accepted = 0;
        ErpImportSummary summary;
        // ERP rows share the original file: original_sha256 is the source file hash; row identity is (snapshot, external id).
        var fileSha = await s.QuerySingleAsync<byte[]>("SELECT sha256 FROM app.objects WHERE company_id = @companyId AND id = @id", new { companyId, id = imp.FileObjectId });
        try
        {
            using var importer = new ErpNeutralImporter(manifest, csv);
            var batch = new List<DocumentToInsert>(Batch);
            foreach (var r in importer.Rows())
            {
                batch.Add(new DocumentToInsert(Guid.CreateVersion7(), "ERP", imp.FileObjectId, fileSha, r.ExternalId, r.Document));
                if (batch.Count == Batch)
                {
                    accepted += (await DocumentWriter.InsertBatchAsync(s, companyId, snapshot, batch, isDemo)).Count;
                    batch.Clear();
                }
            }
            accepted += (await DocumentWriter.InsertBatchAsync(s, companyId, snapshot, batch, isDemo)).Count;
            summary = importer.Summary();
        }
        catch (DomainException ex)
        {
            await s.Transaction.RollbackAsync("erp_import", s.Ct);
            await FailAsync(s, companyId, importId, ex.Code);
            return;
        }
        if (!await FitsPlanAsync(s, accepted))
        {
            await s.Transaction.RollbackAsync("erp_import", s.Ct);
            await FailAsync(s, companyId, importId, "PLAN_DOCUMENT_LIMIT");
            return;
        }
        var coverage = summary.CoverageStatus == "COMPLETE" && accepted == summary.Accepted ? "COMPLETE" : "INCOMPLETE";
        var reason = coverage == "COMPLETE" ? null :
            !summary.HashMatches ? "FILE_HASH_MISMATCH" : !summary.CountMatches ? "RECORD_COUNT_MISMATCH" : summary.RejectedCount > 0 ? "ROWS_REJECTED" :
            manifest.Completeness != "complete" ? "MANIFEST_DECLARES_PARTIAL" : "DUPLICATE_ROWS";
        await s.ExecuteAsync("UPDATE app.source_snapshots SET coverage_status = @coverage, coverage_reason = @reason, record_count = @accepted, completed_at = now() WHERE company_id = @companyId AND id = @snapshot",
            new { coverage, reason, accepted, companyId, snapshot });
        // Rows the database skipped as duplicates of already imported documents are rejected rows too: rows_rejected counts every
        // rejected row (rows_read = rows_accepted + rows_rejected); the rejections array holds at most 1000 row details.
        var dbSkipped = summary.Accepted - accepted;
        var details = summary.Rejected.Take(ErpNeutralImporter.MaxRejectedDetails).Select(r => (object)new { row = r.RowNumber, code = r.Code, column = r.Column }).ToList();
        if (dbSkipped > 0 && details.Count < ErpNeutralImporter.MaxRejectedDetails)
            details.Add(new { row = (int?)null, code = "DUPLICATE_ORIGINAL_ALREADY_IMPORTED", column = (string?)null, count = dbSkipped });
        await FinishAsync(s, companyId, importId, snapshot, summary.RowsRead, accepted, details, summary.RejectedCount + dbSkipped);
        await SubscriptionService.RecordUsageAsync(s, time.GetUtcNow(), documents: accepted);
        await OfficeService.MarkStepAsync(s, "first_import");
    }

    /// <param name="rejectedCount">Total rejected rows when <paramref name="rejections"/> is a capped detail list; defaults to its length.</param>
    internal static async Task FinishAsync(DbSession s, Guid companyId, Guid importId, Guid? snapshot, long read, long accepted, IReadOnlyList<object> rejections,
        long? rejectedCount = null)
    {
        var rejected = rejectedCount ?? rejections.Count;
        await s.ExecuteAsync("""
            UPDATE app.import_jobs SET status = @status, snapshot_id = @snapshot, rows_read = @read, rows_accepted = @accepted, rows_rejected = @rejected,
              rejections = @rej::jsonb, finished_at = now() WHERE company_id = @companyId AND id = @importId
            """, new
        {
            status = rejections.Count == 0 && rejected == 0 ? "COMPLETED" : "COMPLETED_WITH_REJECTIONS", snapshot, read, accepted, rejected,
            rej = DbSession.ToJson(rejections), companyId, importId,
        });
        await s.AuditAsync("import.completed", "import", importId.ToString(), companyId, new { accepted, rejected });
    }

    private static (string Problem, string? Path)? StoredAmountProblem(NormalizedDocument d)
    {
        foreach (var f in new[] { d.GrossTotal, d.NetTotalDerived, d.VatTotalDerived })
            if (f.IsPresent && StoredAmount.Problem(f.Value) is { } p) return (p, f.SourcePath);
        return null;
    }

    internal static async Task FailAsync(DbSession s, Guid companyId, Guid importId, string code)
    {
        await s.ExecuteAsync("UPDATE app.import_jobs SET status = 'FAILED', error_code = @code, finished_at = now() WHERE company_id = @companyId AND id = @importId",
            new { code, companyId, importId });
        await s.AuditAsync("import.failed", "import", importId.ToString(), companyId, new { code });
    }
}
