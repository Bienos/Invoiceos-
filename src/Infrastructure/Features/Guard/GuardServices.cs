using System.Globalization;
using System.Text;
using System.Text.Json;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Guard;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Guard;

public sealed record ReconRunRequest(DateOnly PeriodFrom, DateOnly PeriodTo, Guid? ErpSnapshotId = null, decimal AmountTolerance = 0m, bool RequirePostedInErp = false);

public sealed record ReconRunPayload(DateOnly PeriodFrom, DateOnly PeriodTo, Guid? ErpSnapshotId, decimal AmountTolerance, bool RequirePostedInErp);

public sealed record ReconRunDto(Guid Id, DateOnly PeriodFrom, DateOnly PeriodTo, Guid? ErpSnapshotId, string KsefCoverage, string ErpCoverage, string RuleVersion,
    string ResultHash, string Denominator, int FindingsCount, string Status, DateTimeOffset CreatedAt);

public sealed record FindingListItem(Guid Id, Guid CompanyId, string CompanyName, string Module, string Code, string Severity, string MatchStatus, string ComparisonStatus,
    string PostingStatus, string CoverageStatus, string ReviewStatus, string ReasonCode, DateOnly? PeriodFrom, DateOnly? PeriodTo, decimal? AmountDelta, string? Currency,
    Guid? AssignedTo, string? AssignedToName, DateTimeOffset UpdatedAt, int Version);

public sealed record FindingQuery(Guid? CompanyId = null, string? ReviewStatus = null, string? Severity = null, string? Code = null, bool? Mine = null,
    bool? Unassigned = null, string? Cursor = null, int? Size = null, bool IncludeClosed = false);

public sealed record FindingEventDto(Guid Id, string Kind, Guid? ActorUserId, string? ActorName, string? FromStatus, string? ToStatus, string? ReasonCode, string? Comment,
    string? EvidenceHash, DateTimeOffset At);

public sealed record FindingDetail(FindingListItem Summary, string Evidence, string EvidenceHash, string[] KsefRecordIds, string[] ErpRecordIds, string? ResolutionCode,
    string? ResolvedEvidenceHash, IReadOnlyList<FindingEventDto> Events, IReadOnlyList<DocumentListItem> Documents);

public sealed record FindingStatusChange(string ToStatus, int ExpectedVersion, string? ReasonCode, string? Comment);
public sealed record FindingAssign(Guid? UserId, int ExpectedVersion);
public sealed record BulkFindingItem(Guid CompanyId, Guid FindingId, int ExpectedVersion);
public sealed record BulkFindingRequest(IReadOnlyList<BulkFindingItem> Items, string Action, string? ReasonCode, string? Comment, Guid? AssignTo);
public sealed record BulkItemResult(Guid FindingId, string Outcome, string? Code);

public static class ReviewStatuses
{
    public const string Open = "OPEN", InReview = "IN_REVIEW", Resolved = "RESOLVED", Accepted = "ACCEPTED", Reopened = "REOPENED", Obsolete = "OBSOLETE";
    public static readonly string[] Active = [Open, InReview, Reopened];
    public static bool IsActive(string s) => s is Open or InReview or Reopened;
    public static bool IsClosed(string s) => s is Resolved or Accepted;

    /// <summary>Resolution reason codes offered to reviewers. ACCEPTED means "known, accepted deviation" and requires a comment.</summary>
    public static readonly string[] ResolutionReasons =
    [
        "CORRECTED_IN_ERP", "CORRECTED_IN_KSEF", "TIMING_DIFFERENCE", "DUPLICATE_CONFIRMED_HANDLED", "OUT_OF_SCOPE_CONFIRMED", "COVERAGE_GAP_ACKNOWLEDGED",
        "CLIENT_CONFIRMED", "NOT_AN_ISSUE", "OTHER",
    ];
}

public sealed class ReconService(SubscriptionService subscriptions)
{
    public const string JobKind = "recon.run";

    public async Task<Guid> StartRunAsync(DbSession s, Guid companyId, ReconRunRequest r, string? idempotencyKey)
    {
        s.Context.RequireWritable(companyId, Permission.ReconciliationRun);
        if (r.PeriodFrom > r.PeriodTo) throw AppException.Invalid("PERIOD_INVALID", "Data początkowa musi poprzedzać końcową.");
        if (r.PeriodTo.DayNumber - r.PeriodFrom.DayNumber > 366) throw AppException.Invalid("PERIOD_TOO_LONG", "Okres uzgodnienia nie może przekraczać 12 miesięcy.");
        if (r.AmountTolerance is < 0m or > 1m) throw AppException.Invalid("TOLERANCE_INVALID", "Tolerancja kwoty musi mieścić się w zakresie 0,00–1,00.");
        await subscriptions.RequireAsync(s, Capability.Write);
        if (r.ErpSnapshotId is { } snap)
        {
            var src = await s.ExecuteScalarAsync<string>("SELECT source FROM app.source_snapshots WHERE company_id = @companyId AND id = @snap", new { companyId, snap });
            if (src != "ERP") throw AppException.NotFound("Migawka ERP");
        }
        var key = idempotencyKey is { Length: > 0 and <= 100 } ? idempotencyKey : Guid.CreateVersion7().ToString();
        var payload = new ReconRunPayload(r.PeriodFrom, r.PeriodTo, r.ErpSnapshotId, decimal.Round(r.AmountTolerance, 2), r.RequirePostedInErp);
        var job = await s.EnqueueAsync(new JobRequest(JobKind, "recon:" + key, companyId, payload, RequestedBy: s.Context.UserId, MaxAttempts: 3));
        if (job.Created) await s.AuditAsync("recon.requested", "job", job.JobId.ToString(), companyId, new { from = r.PeriodFrom, to = r.PeriodTo });
        return job.JobId;
    }

    public async Task<IReadOnlyList<ReconRunDto>> RunsAsync(DbSession s, Guid companyId, int limit = 50)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<ReconRunDto>("""
            SELECT id, period_from, period_to, erp_snapshot_id, ksef_coverage, erp_coverage, rule_version, result_hash, denominator::text AS denominator,
                   findings_count, status, created_at
            FROM app.recon_runs WHERE company_id = @companyId ORDER BY created_at DESC LIMIT @limit
            """, new { companyId, limit = Math.Clamp(limit, 1, 200) })).ToList();
    }
}

/// <summary>
/// Worker side of reconciliation: loads the KSeF and ERP sides of one period with their explicit coverage, runs the pure engine and
/// merges the findings into the persistent inbox (stable issue keys, reopen on changed evidence, obsolete when gone).
/// </summary>
public sealed class ReconRunProcessor(TimeProvider time)
{
    /// <summary>Rows per INSERT/UPDATE statement when merging findings: bounds parameter size and memory on large runs (same transaction).</summary>
    private const int MergeBatchSize = 5000;

    private sealed record ExistingFinding(Guid Id, string IssueKey, string EvidenceHash, string ReviewStatus, Guid? ResolvedBy, string? ResolutionCode, string Code);

    public async Task<Guid?> RunAsync(DbSession s, ClaimedJob job)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var p = job.PayloadAs<ReconRunPayload>();

        var ksefCoverage = await KsefCoverageAsync(s, companyId, p.PeriodTo);
        var erpSnapshot = p.ErpSnapshotId ?? await s.ExecuteScalarAsync<Guid?>("""
            SELECT id FROM app.source_snapshots WHERE company_id = @companyId AND source = 'ERP' AND completed_at IS NOT NULL
              AND (period_from IS NULL OR period_from <= @from) AND (period_to IS NULL OR period_to >= @to)
            ORDER BY (coverage_status = 'COMPLETE') DESC, completed_at DESC LIMIT 1
            """, new { companyId, from = p.PeriodFrom, to = p.PeriodTo });
        SourceCoverage erpCoverage;
        List<ReconRecord> erp = [];
        if (erpSnapshot is { } snap)
        {
            var sn = await s.QuerySingleAsync<(string Coverage, DateOnly? From, DateOnly? To, string[] Directions)>(
                "SELECT coverage_status, period_from, period_to, directions FROM app.source_snapshots WHERE company_id = @companyId AND id = @snap", new { companyId, snap });
            erpCoverage = new SourceCoverage(ParseCoverage(sn.Coverage), sn.From, sn.To, ParseDirections(sn.Directions), null);
            erp = await LoadAsync(s, """
                SELECT id, normalized::text FROM app.documents WHERE company_id = @companyId AND snapshot_id = @snap
                  AND (issue_date IS NULL OR issue_date BETWEEN @from AND @to)
                """, new { companyId, snap, from = p.PeriodFrom, to = p.PeriodTo }, ReconSide.Erp);
        }
        else
        {
            erpCoverage = SourceCoverage.Simple(CoverageStatus.Unknown);
        }

        var ksef = await LoadAsync(s, """
            SELECT id, normalized::text FROM app.documents WHERE company_id = @companyId AND source IN ('KSEF','MANUAL_XML') AND issue_date BETWEEN @from AND @to
            """, new { companyId, from = p.PeriodFrom, to = p.PeriodTo }, ReconSide.Ksef);

        var policy = new ReconciliationPolicy(AmountTolerance: p.AmountTolerance, RequirePostedInErp: p.RequirePostedInErp);
        var result = ReconciliationEngine.Run(new ReconciliationInput(s.Context.TenantId, companyId, ksef, erp, ksefCoverage, erpCoverage, policy));
        await s.AssertFenceAsync(job);

        var runId = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.recon_runs (tenant_id, company_id, id, period_from, period_to, erp_snapshot_id, ksef_coverage, erp_coverage, rule_version, policy,
              result_hash, denominator, findings_count, created_by)
            VALUES (app.tenant_id(), @companyId, @runId, @from, @to, @erpSnapshot, @kc, @ec, @rv, @policy::jsonb, @hash, @den::jsonb, @count, @by)
            """, new
        {
            companyId, runId, from = p.PeriodFrom, to = p.PeriodTo, erpSnapshot, kc = CoverageText(ksefCoverage.Status), ec = CoverageText(erpCoverage.Status),
            rv = result.RuleVersion, policy = DbSession.ToJson(policy), hash = result.ResultHash, den = DbSession.ToJson(result.Denominator),
            count = result.Findings.Count, by = job.RequestedBy,
        });

        await MergeFindingsAsync(s, companyId, runId, p.PeriodFrom, p.PeriodTo, result.Findings, ksef, erp);
        await SubscriptionService.RecordUsageAsync(s, time.GetUtcNow(), reconRuns: 1);
        await OfficeService.MarkStepAsync(s, "first_recon");
        await s.AuditAsync("recon.completed", "recon_run", runId.ToString(), companyId, new { findings = result.Findings.Count, hash = result.ResultHash });
        return runId;
    }

    /// <summary>KSeF coverage for a period: COMPLETE only when both seller (Subject1) and buyer (Subject2) cursors of an active read
    /// connection are complete up to the end of the period. No connection → UNKNOWN. Anything else → INCOMPLETE.</summary>
    public static async Task<SourceCoverage> KsefCoverageAsync(DbSession s, Guid companyId, DateOnly periodTo)
    {
        var rows = (await s.QueryAsync<(string Subject, DateTimeOffset? CompleteUpTo)>("""
            SELECT c.subject_type, c.complete_up_to FROM app.ksef_sync_cursors c
            JOIN app.connections k ON k.tenant_id = c.tenant_id AND k.company_id = c.company_id AND k.id = c.connection_id
            WHERE c.company_id = @companyId AND k.kind = 'KSEF_READ' AND k.status = 'ACTIVE'
            """, new { companyId })).ToList();
        if (rows.Count == 0) return new SourceCoverage(CoverageStatus.Unknown, null, null, SourceCoverage.AllDirections, "NO_ACTIVE_KSEF_CONNECTION");
        var end = new DateTimeOffset(periodTo.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        bool Complete(string subject) => rows.Any(r => r.Subject == subject && r.CompleteUpTo is { } c && c >= end);
        return Complete("Subject1") && Complete("Subject2")
            ? new SourceCoverage(CoverageStatus.Complete, null, periodTo, SourceCoverage.AllDirections, null)
            : new SourceCoverage(CoverageStatus.Incomplete, null, null, SourceCoverage.AllDirections, "KSEF_SYNC_NOT_COMPLETE_FOR_PERIOD");
    }

    private static async Task<List<ReconRecord>> LoadAsync(DbSession s, string sql, object param, ReconSide side)
    {
        var list = new List<ReconRecord>();
        await foreach (var (id, json) in s.QueryStreamAsync<(Guid, string)>(sql, param).WithCancellation(s.Ct))
        {
            var doc = DocumentWriter.Deserialize(json) ?? throw new InvalidOperationException("normalized document unreadable");
            list.Add(new ReconRecord(id.ToString(), side, ReconProjection.Slim(doc)));
        }
        return list;
    }

    private async Task MergeFindingsAsync(DbSession s, Guid companyId, Guid runId, DateOnly from, DateOnly to, IReadOnlyList<ReconFinding> findings,
        List<ReconRecord> ksef, List<ReconRecord> erp)
    {
        var existing = (await s.QueryAsync<ExistingFinding>("""
            SELECT id, issue_key, evidence_hash, review_status, resolved_by, resolution_code, code FROM app.findings
            WHERE company_id = @companyId AND module = 'RECON' AND (issue_key = ANY(@keys) OR (period_from >= @from AND period_to <= @to))
            """, new { companyId, keys = findings.Select(f => f.IssueKey).ToArray(), from, to })).ToDictionary(e => e.IssueKey, StringComparer.Ordinal);

        var docs = ksef.Concat(erp).ToDictionary(r => r.RecordId, r => r.Doc, StringComparer.Ordinal);
        var inserts = new List<(Guid Id, ReconFinding F, string Status, decimal? Delta, string? Cur)>();
        var updates = new List<(Guid Id, ReconFinding F, string Status, bool Resolve, string? Resolution, decimal? Delta, string? Cur)>();
        var events = new List<(Guid FindingId, string Kind, string? From, string? To, string? Reason, string? Hash)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var f in findings)
        {
            seen.Add(f.IssueKey);
            var (delta, cur) = Delta(f, docs);
            var needsReview = f.Code.RequiresReview();
            if (!existing.TryGetValue(f.IssueKey, out var e))
            {
                var id = Guid.CreateVersion7();
                var status = needsReview ? ReviewStatuses.Open : ReviewStatuses.Resolved;
                inserts.Add((id, f, status, delta, cur));
                events.Add((id, "CREATED", null, status, f.ReasonCode, f.EvidenceHash));
                continue;
            }
            if (e.EvidenceHash == f.EvidenceHash && e.ReviewStatus != ReviewStatuses.Obsolete) { updates.Add((e.Id, f, e.ReviewStatus, false, null, delta, cur)); continue; }

            var systemResolved = e.ResolvedBy is null && e.ResolutionCode is "NO_ACTION_REQUIRED" or "AUTO_EVIDENCE_AGREES";
            string next;
            string kind;
            if (!needsReview)
            {
                next = ReviewStatuses.Resolved; kind = ReviewStatuses.IsClosed(e.ReviewStatus) ? "EVIDENCE_UPDATED" : "STATUS";
                updates.Add((e.Id, f, next, !ReviewStatuses.IsClosed(e.ReviewStatus) || systemResolved, ReviewStatuses.IsClosed(e.ReviewStatus) && !systemResolved ? null : "AUTO_EVIDENCE_AGREES", delta, cur));
                events.Add((e.Id, kind, e.ReviewStatus, next, f.ReasonCode, f.EvidenceHash));
                continue;
            }
            if (ReviewStatuses.IsClosed(e.ReviewStatus) || e.ReviewStatus == ReviewStatuses.Obsolete)
            {
                // Changed evidence reopens a closed finding; a finding that was only auto-closed simply becomes open again.
                next = ReviewStatuses.IsClosed(e.ReviewStatus) && !systemResolved ? ReviewStatuses.Reopened : ReviewStatuses.Open;
                kind = next == ReviewStatuses.Reopened ? "REOPENED_EVIDENCE_CHANGED" : "STATUS";
            }
            else
            {
                next = e.ReviewStatus; kind = "EVIDENCE_UPDATED";
            }
            updates.Add((e.Id, f, next, false, null, delta, cur));
            events.Add((e.Id, kind, e.ReviewStatus, next, f.ReasonCode, f.EvidenceHash));
        }

        // Findings of this period that no longer occur: obsolete when still active (closed ones keep their history unchanged).
        var obsolete = existing.Values.Where(e => !seen.Contains(e.IssueKey) && ReviewStatuses.IsActive(e.ReviewStatus)).Select(e => e.Id).ToArray();

        var insertChunks = 0;
        foreach (var chunk in inserts.Chunk(MergeBatchSize))
        {
            if (insertChunks++ == 1)
            {
                // Large merge: refresh statistics now that this company has rows, so the foreign-key checks of the following
                // chunks and of finding_events use the primary key (see migration 0020).
                await s.ExecuteAsync("ANALYZE app.findings");
            }
            await s.ExecuteAsync("""
                INSERT INTO app.findings (tenant_id, company_id, id, issue_key, module, code, severity, match_status, comparison_status, posting_status, coverage_status,
                  review_status, reason_code, period_from, period_to, evidence_hash, evidence, ksef_record_ids, erp_record_ids, amount_delta, currency,
                  first_seen_run, last_seen_run, resolved_at, resolution_code, resolved_evidence_hash)
                SELECT app.tenant_id(), @companyId, u.id, u.key, 'RECON', u.code, u.sev, u.ms, u.cs, u.ps, u.cov, u.status, u.reason, @from, @to, u.hash, u.ev::jsonb,
                       ARRAY(SELECT jsonb_array_elements_text(u.kids::jsonb)), ARRAY(SELECT jsonb_array_elements_text(u.eids::jsonb)), u.delta, u.cur, @runId, @runId,
                       CASE WHEN u.status = 'RESOLVED' THEN now() END, CASE WHEN u.status = 'RESOLVED' THEN 'NO_ACTION_REQUIRED' END,
                       CASE WHEN u.status = 'RESOLVED' THEN u.hash END
                FROM unnest(@ids, @keys, @codes, @sevs, @mss, @css, @pss, @covs, @statuses, @reasons, @hashes, @evs, @kidss, @eidss, @deltas, @curs)
                  AS u(id, key, code, sev, ms, cs, ps, cov, status, reason, hash, ev, kids, eids, delta, cur)
                """, new
            {
                companyId, from, to, runId,
                ids = chunk.Select(i => i.Id).ToArray(),
                keys = chunk.Select(i => i.F.IssueKey).ToArray(),
                codes = chunk.Select(i => i.F.CodeText).ToArray(),
                sevs = chunk.Select(i => i.F.Severity.ToString()).ToArray(),
                mss = chunk.Select(i => i.F.Match.ToString()).ToArray(),
                css = chunk.Select(i => i.F.Comparison.ToString()).ToArray(),
                pss = chunk.Select(i => i.F.Posting.ToString()).ToArray(),
                covs = chunk.Select(i => i.F.Coverage.ToString()).ToArray(),
                statuses = chunk.Select(i => i.Status).ToArray(),
                reasons = chunk.Select(i => i.F.ReasonCode).ToArray(),
                hashes = chunk.Select(i => i.F.EvidenceHash).ToArray(),
                evs = chunk.Select(i => JsonSerializer.Serialize(i.F.Evidence)).ToArray(),
                kidss = chunk.Select(i => JsonSerializer.Serialize(i.F.KsefRecordIds)).ToArray(),
                eidss = chunk.Select(i => JsonSerializer.Serialize(i.F.ErpRecordIds)).ToArray(),
                deltas = chunk.Select(i => i.Delta).ToArray(),
                curs = chunk.Select(i => i.Cur).ToArray(),
            });
        }

        foreach (var chunk in updates.Chunk(MergeBatchSize))
            await s.ExecuteAsync("""
                UPDATE app.findings f SET
                  code = u.code, severity = u.sev, match_status = u.ms, comparison_status = u.cs, posting_status = u.ps, coverage_status = u.cov,
                  reason_code = u.reason, evidence = u.ev::jsonb, ksef_record_ids = ARRAY(SELECT jsonb_array_elements_text(u.kids::jsonb)),
                  erp_record_ids = ARRAY(SELECT jsonb_array_elements_text(u.eids::jsonb)), amount_delta = u.delta, currency = u.cur, last_seen_run = @runId,
                  period_from = LEAST(f.period_from, @from), period_to = GREATEST(f.period_to, @to),
                  updated_at = CASE WHEN f.evidence_hash = u.hash AND f.review_status = u.status THEN f.updated_at ELSE now() END,
                  version = CASE WHEN f.evidence_hash = u.hash AND f.review_status = u.status THEN f.version ELSE f.version + 1 END,
                  evidence_hash = u.hash,
                  review_status = u.status,
                  resolved_at = CASE WHEN u.status IN ('RESOLVED','ACCEPTED') THEN CASE WHEN u.resolve THEN now() ELSE f.resolved_at END END,
                  resolved_by = CASE WHEN u.status IN ('RESOLVED','ACCEPTED') THEN CASE WHEN u.resolve THEN NULL ELSE f.resolved_by END END,
                  resolution_code = CASE WHEN u.status IN ('RESOLVED','ACCEPTED') THEN COALESCE(u.resolution, f.resolution_code) ELSE f.resolution_code END,
                  resolved_evidence_hash = CASE WHEN u.resolve THEN u.hash ELSE f.resolved_evidence_hash END
                FROM unnest(@ids, @codes, @sevs, @mss, @css, @pss, @covs, @statuses, @resolves, @resolutions, @reasons, @hashes, @evs, @kidss, @eidss, @deltas, @curs)
                  AS u(id, code, sev, ms, cs, ps, cov, status, resolve, resolution, reason, hash, ev, kids, eids, delta, cur)
                WHERE f.tenant_id = app.tenant_id() AND f.company_id = @companyId AND f.id = u.id
                """, new
            {
                companyId, from, to, runId,
                ids = chunk.Select(i => i.Id).ToArray(),
                codes = chunk.Select(i => i.F.CodeText).ToArray(),
                sevs = chunk.Select(i => i.F.Severity.ToString()).ToArray(),
                mss = chunk.Select(i => i.F.Match.ToString()).ToArray(),
                css = chunk.Select(i => i.F.Comparison.ToString()).ToArray(),
                pss = chunk.Select(i => i.F.Posting.ToString()).ToArray(),
                covs = chunk.Select(i => i.F.Coverage.ToString()).ToArray(),
                statuses = chunk.Select(i => i.Status).ToArray(),
                resolves = chunk.Select(i => i.Resolve).ToArray(),
                resolutions = chunk.Select(i => i.Resolution).ToArray(),
                reasons = chunk.Select(i => i.F.ReasonCode).ToArray(),
                hashes = chunk.Select(i => i.F.EvidenceHash).ToArray(),
                evs = chunk.Select(i => JsonSerializer.Serialize(i.F.Evidence)).ToArray(),
                kidss = chunk.Select(i => JsonSerializer.Serialize(i.F.KsefRecordIds)).ToArray(),
                eidss = chunk.Select(i => JsonSerializer.Serialize(i.F.ErpRecordIds)).ToArray(),
                deltas = chunk.Select(i => i.Delta).ToArray(),
                curs = chunk.Select(i => i.Cur).ToArray(),
            });

        if (obsolete.Length > 0)
        {
            await s.ExecuteAsync("""
                UPDATE app.findings SET review_status = 'OBSOLETE', updated_at = now(), version = version + 1, last_seen_run = @runId
                WHERE company_id = @companyId AND id = ANY(@obsolete)
                """, new { companyId, obsolete, runId });
            events.AddRange(obsolete.Select(id => (id, "OBSOLETED", (string?)null, (string?)ReviewStatuses.Obsolete, (string?)"NOT_PRESENT_IN_RUN", (string?)null)));
        }

        foreach (var chunk in events.Chunk(MergeBatchSize))
            await s.ExecuteAsync("""
                INSERT INTO app.finding_events (tenant_id, company_id, finding_id, kind, from_status, to_status, reason_code, evidence_hash, run_id)
                SELECT app.tenant_id(), @companyId, u.fid, u.kind, u.fs, u.ts, u.reason, u.hash, @runId
                FROM unnest(@fids, @kinds, @fss, @tss, @reasons, @hashes) AS u(fid, kind, fs, ts, reason, hash)
                """, new
            {
                companyId, runId,
                fids = chunk.Select(e => e.FindingId).ToArray(),
                kinds = chunk.Select(e => e.Kind).ToArray(),
                fss = chunk.Select(e => e.From).ToArray(),
                tss = chunk.Select(e => e.To).ToArray(),
                reasons = chunk.Select(e => e.Reason).ToArray(),
                hashes = chunk.Select(e => e.Hash).ToArray(),
            });
    }

    private static (decimal? Delta, string? Currency) Delta(ReconFinding f, Dictionary<string, NormalizedDocument> docs)
    {
        if (f.KsefRecordIds.Count != 1 || f.ErpRecordIds.Count != 1) return (null, null);
        var k = docs[f.KsefRecordIds[0]];
        var e = docs[f.ErpRecordIds[0]];
        if (!k.GrossTotal.IsPresent || !e.GrossTotal.IsPresent || !k.Currency.IsPresent || !e.Currency.IsPresent || k.Currency.Value != e.Currency.Value) return (null, null);
        return (k.GrossTotal.Value - e.GrossTotal.Value, k.Currency.Value);
    }

    public static CoverageStatus ParseCoverage(string s) => s switch
    {
        "COMPLETE" => CoverageStatus.Complete,
        "INCOMPLETE" => CoverageStatus.Incomplete,
        "STALE" => CoverageStatus.Stale,
        "NOT_IN_SCOPE" => CoverageStatus.NotInScope,
        _ => CoverageStatus.Unknown,
    };

    public static string CoverageText(CoverageStatus c) => c switch
    {
        CoverageStatus.Complete => "COMPLETE",
        CoverageStatus.Incomplete => "INCOMPLETE",
        CoverageStatus.Stale => "STALE",
        CoverageStatus.NotInScope => "NOT_IN_SCOPE",
        _ => "UNKNOWN",
    };

    private static IReadOnlySet<DocumentDirection> ParseDirections(string[] dirs)
    {
        if (dirs.Length == 0) return SourceCoverage.AllDirections;
        var set = new HashSet<DocumentDirection> { DocumentDirection.Unknown };
        foreach (var d in dirs)
            set.Add(d switch { "INCOMING" => DocumentDirection.Incoming, "OUTGOING" => DocumentDirection.Outgoing, "THIRD_PARTY" => DocumentDirection.ThirdParty, _ => DocumentDirection.Unknown });
        return set;
    }
}

public sealed class FindingService
{
    public const int MaxBulk = 200;

    private const string ListColumns = """
        f.id, f.company_id, c.name AS company_name, f.module, f.code, f.severity, f.match_status, f.comparison_status, f.posting_status, f.coverage_status,
        f.review_status, f.reason_code, f.period_from, f.period_to, f.amount_delta, f.currency, f.assigned_to, u.display_name AS assigned_to_name, f.updated_at, f.version
        """;

    private const string ListFrom = """
        FROM app.findings f
        JOIN app.companies c ON c.tenant_id = f.tenant_id AND c.id = f.company_id
        LEFT JOIN app.users u ON u.id = f.assigned_to
        """;

    /// <summary>Exception inbox across all companies the caller can read (or one company). Keyset paging by severity rank, updated_at, id.</summary>
    public async Task<Page<FindingListItem>> ListAsync(DbSession s, FindingQuery q)
    {
        Guid[] companies;
        if (q.CompanyId is { } cid) { s.Context.Require(cid, Permission.DocumentsRead); companies = [cid]; }
        else companies = s.Context.Companies.Where(kv => kv.Value.HasFlag(Permission.DocumentsRead)).Select(kv => kv.Key).ToArray();
        if (companies.Length == 0) return new Page<FindingListItem>([], null);
        var size = Paging.Size(q.Size);
        var cur = Paging.Decode(q.Cursor);
        int? curRank = cur is { Length: 3 } ? int.Parse(cur[0], CultureInfo.InvariantCulture) : null;
        DateTimeOffset? curAt = cur is { Length: 3 } ? DateTimeOffset.Parse(cur[1], CultureInfo.InvariantCulture) : null;
        Guid? curId = cur is { Length: 3 } ? Guid.Parse(cur[2]) : null;
        string[]? statuses = q.ReviewStatus is { Length: > 0 } rs ? rs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : q.IncludeClosed ? null : ReviewStatuses.Active;
        var rows = (await s.QueryAsync<FindingListItem>($"""
            SELECT {ListColumns}
            {ListFrom}
            WHERE f.tenant_id = app.tenant_id() AND f.company_id = ANY(@companies)
              AND (@statuses::text[] IS NULL OR f.review_status = ANY(@statuses))
              AND (@severity::text IS NULL OR f.severity = @severity)
              AND (@code::text IS NULL OR f.code = @code)
              AND (NOT @mine OR f.assigned_to = @me)
              AND (NOT @unassigned OR f.assigned_to IS NULL)
              AND (@curId::uuid IS NULL OR (f.severity_rank, f.updated_at, f.id) < (@curRank::smallint, @curAt, @curId))
            ORDER BY f.severity_rank DESC, f.updated_at DESC, f.id DESC
            LIMIT @limit
            """, new
        {
            companies, statuses, severity = q.Severity, code = q.Code, mine = q.Mine == true, me = s.Context.UserId, unassigned = q.Unassigned == true,
            curRank, curAt, curId, limit = size + 1,
        })).ToList();
        string? next = null;
        if (rows.Count > size)
        {
            rows = rows.Take(size).ToList();
            var last = rows[^1];
            next = Paging.Encode(Rank(last.Severity).ToString(CultureInfo.InvariantCulture), last.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString());
        }
        return new Page<FindingListItem>(rows, next);
    }

    private static int Rank(string severity) => severity switch { "High" => 4, "Medium" => 3, "Low" => 2, _ => 1 };

    public async Task<IReadOnlyList<(string Severity, string Status, long Count)>> CountsAsync(DbSession s)
    {
        var companies = s.Context.Companies.Where(kv => kv.Value.HasFlag(Permission.DocumentsRead)).Select(kv => kv.Key).ToArray();
        return (await s.QueryAsync<(string, string, long)>("""
            SELECT severity, review_status, count(*) FROM app.findings WHERE tenant_id = app.tenant_id() AND company_id = ANY(@companies)
              AND review_status IN ('OPEN','IN_REVIEW','REOPENED') GROUP BY severity, review_status
            """, new { companies })).ToList();
    }

    public async Task<FindingDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var item = await s.QuerySingleOrDefaultAsync<FindingListItem>($"SELECT {ListColumns} {ListFrom} WHERE f.company_id = @companyId AND f.id = @id", new { companyId, id })
            ?? throw AppException.NotFound("Rozbieżność");
        var meta = await s.QuerySingleAsync<(string Evidence, string Hash, string[] K, string[] E, string? Resolution, string? ResolvedHash)>(
            "SELECT evidence::text, evidence_hash, ksef_record_ids, erp_record_ids, resolution_code, resolved_evidence_hash FROM app.findings WHERE company_id = @companyId AND id = @id",
            new { companyId, id });
        var events = (await s.QueryAsync<FindingEventDto>("""
            SELECT e.id, e.kind, e.actor_user_id, u.display_name AS actor_name, e.from_status, e.to_status, e.reason_code, e.comment, e.evidence_hash, e.at
            FROM app.finding_events e LEFT JOIN app.users u ON u.id = e.actor_user_id
            WHERE e.company_id = @companyId AND e.finding_id = @id ORDER BY e.at, e.id
            """, new { companyId, id })).ToList();
        var docIds = meta.K.Concat(meta.E).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
        var documents = (await s.QueryAsync<DocumentListItem>("""
            SELECT d.id, d.source, d.ksef_number, d.invoice_number, d.document_type, d.direction, d.issuer_nip, d.issuer_name, d.buyer_nip, d.buyer_name,
                   d.issue_date, d.currency, d.gross_total, d.gross_status, d.posting_state, d.out_of_ksef_scope, d.is_demo, d.ingested_at, 0 AS open_findings
            FROM app.documents d WHERE d.company_id = @companyId AND d.id = ANY(@docIds) ORDER BY d.source, d.id
            """, new { companyId, docIds })).ToList();
        return new FindingDetail(item, meta.Evidence, meta.Hash, meta.K, meta.E, meta.Resolution, meta.ResolvedHash, events, documents);
    }

    public async Task<int> AssignAsync(DbSession s, Guid companyId, Guid id, FindingAssign a)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        if (a.UserId is { } uid) await RequireReviewerAsync(s, companyId, uid);
        var v = await s.ExecuteScalarAsync<int?>("""
            UPDATE app.findings SET assigned_to = @uid, version = version + 1, updated_at = now()
            WHERE company_id = @companyId AND id = @id AND version = @expected AND review_status <> 'OBSOLETE' RETURNING version
            """, new { companyId, id, uid = a.UserId, expected = a.ExpectedVersion }) ?? throw await ConflictAsync(s, companyId, id);
        await s.ExecuteAsync("""
            INSERT INTO app.finding_events (tenant_id, company_id, finding_id, kind, actor_user_id, reason_code)
            VALUES (app.tenant_id(), @companyId, @id, @kind, app.user_id(), @target)
            """, new { companyId, id, kind = a.UserId is null ? "UNASSIGNED" : "ASSIGNED", target = a.UserId?.ToString("N")[..12] });
        await s.AuditAsync(a.UserId is null ? "finding.unassigned" : "finding.assigned", "finding", id.ToString(), companyId);
        return v;
    }

    public async Task CommentAsync(DbSession s, Guid companyId, Guid id, string comment)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        comment = (comment ?? "").Trim();
        if (comment.Length is 0 or > 4000) throw AppException.Invalid("COMMENT_INVALID", "Komentarz musi mieć od 1 do 4000 znaków.");
        var exists = await s.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM app.findings WHERE company_id = @companyId AND id = @id)", new { companyId, id });
        if (!exists) throw AppException.NotFound("Rozbieżność");
        await s.ExecuteAsync("""
            INSERT INTO app.finding_events (tenant_id, company_id, finding_id, kind, actor_user_id, comment)
            VALUES (app.tenant_id(), @companyId, @id, 'COMMENT', app.user_id(), @comment)
            """, new { companyId, id, comment });
        await s.ExecuteAsync("UPDATE app.findings SET updated_at = now() WHERE company_id = @companyId AND id = @id", new { companyId, id });
        await s.AuditAsync("finding.commented", "finding", id.ToString(), companyId);
    }

    public async Task<int> SetStatusAsync(DbSession s, Guid companyId, Guid id, FindingStatusChange c)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        var row = await s.QuerySingleOrDefaultAsync<(string Status, string Severity, int Version)>(
            "SELECT review_status, severity, version FROM app.findings WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id })
            ;
        if (row.Status is null) throw AppException.NotFound("Rozbieżność");
        if (row.Version != c.ExpectedVersion) throw await ConflictAsync(s, companyId, id);
        Validate(row.Status, c.ToStatus, c.ReasonCode, c.Comment, bulk: false, row.Severity);
        return await ApplyStatusAsync(s, companyId, id, row.Status, c.ToStatus, c.ReasonCode, c.Comment);
    }

    /// <summary>Bounded bulk review (≤200 items). Each item is version-checked; stale items are reported, not overwritten. High severity
    /// findings cannot be bulk-accepted or bulk-resolved: they need an individual decision.</summary>
    public async Task<IReadOnlyList<BulkItemResult>> BulkAsync(DbSession s, BulkFindingRequest r)
    {
        if (r.Items.Count is 0 or > MaxBulk) throw AppException.Invalid("BULK_SIZE", $"Operacja zbiorcza obejmuje od 1 do {MaxBulk} pozycji.");
        if (r.Items.Select(i => i.FindingId).Distinct().Count() != r.Items.Count) throw AppException.Invalid("BULK_DUPLICATES", "Lista zawiera powtórzone pozycje.");
        foreach (var cid in r.Items.Select(i => i.CompanyId).Distinct()) s.Context.RequireWritable(cid, Permission.FindingsReview);
        if (r.Action == "ASSIGN" && r.AssignTo is { } target)
            foreach (var cid in r.Items.Select(i => i.CompanyId).Distinct()) await RequireReviewerAsync(s, cid, target);

        var results = new List<BulkItemResult>(r.Items.Count);
        foreach (var item in r.Items.OrderBy(i => i.FindingId))
        {
            var row = await s.QuerySingleOrDefaultAsync<(string Status, string Severity, int Version)>(
                "SELECT review_status, severity, version FROM app.findings WHERE company_id = @c AND id = @id FOR UPDATE", new { c = item.CompanyId, id = item.FindingId });
            if (row.Status is null) { results.Add(new(item.FindingId, "NOT_FOUND", null)); continue; }
            if (row.Version != item.ExpectedVersion) { results.Add(new(item.FindingId, "CONFLICT", "VERSION_CONFLICT")); continue; }
            try
            {
                if (r.Action == "ASSIGN")
                {
                    await s.ExecuteAsync("UPDATE app.findings SET assigned_to = @t, version = version + 1, updated_at = now() WHERE company_id = @c AND id = @id",
                        new { t = r.AssignTo, c = item.CompanyId, id = item.FindingId });
                    await s.ExecuteAsync("""
                        INSERT INTO app.finding_events (tenant_id, company_id, finding_id, kind, actor_user_id, reason_code)
                        VALUES (app.tenant_id(), @c, @id, 'BULK', app.user_id(), @reason)
                        """, new { c = item.CompanyId, id = item.FindingId, reason = r.AssignTo is null ? "UNASSIGN" : "ASSIGN" });
                }
                else
                {
                    Validate(row.Status, r.Action, r.ReasonCode, r.Comment, bulk: true, row.Severity);
                    await ApplyStatusAsync(s, item.CompanyId, item.FindingId, row.Status, r.Action, r.ReasonCode, r.Comment, bulk: true);
                }
                results.Add(new(item.FindingId, "APPLIED", null));
            }
            catch (AppException ex) when (ex.Kind == AppErrorKind.Validation)
            {
                results.Add(new(item.FindingId, "REJECTED", ex.Code));
            }
        }
        await s.AuditAsync("finding.bulk", "finding", null, null, new { action = r.Action, count = r.Items.Count, applied = results.Count(x => x.Outcome == "APPLIED") });
        return results;
    }

    private static void Validate(string from, string to, string? reason, string? comment, bool bulk, string severity)
    {
        var allowed = to switch
        {
            ReviewStatuses.InReview => ReviewStatuses.IsActive(from),
            ReviewStatuses.Resolved or ReviewStatuses.Accepted => ReviewStatuses.IsActive(from),
            ReviewStatuses.Open => ReviewStatuses.IsClosed(from) || from == ReviewStatuses.InReview,
            _ => false,
        };
        if (!allowed) throw AppException.Invalid("TRANSITION_NOT_ALLOWED", $"Zmiana statusu {from} → {to} jest niedozwolona.");
        if (to is ReviewStatuses.Resolved or ReviewStatuses.Accepted)
        {
            if (reason is null || !ReviewStatuses.ResolutionReasons.Contains(reason)) throw AppException.Invalid("REASON_REQUIRED", "Wybierz powód zamknięcia.");
            if ((to == ReviewStatuses.Accepted || reason == "OTHER") && string.IsNullOrWhiteSpace(comment))
                throw AppException.Invalid("COMMENT_REQUIRED", "Akceptacja odstępstwa wymaga komentarza.");
            if (bulk && severity == "High") throw AppException.Invalid("HIGH_SEVERITY_NEEDS_INDIVIDUAL_REVIEW", "Rozbieżności o wysokiej wadze wymagają indywidualnej decyzji.");
        }
        if (comment is { Length: > 4000 }) throw AppException.Invalid("COMMENT_INVALID", "Komentarz może mieć maksymalnie 4000 znaków.");
    }

    private static async Task<int> ApplyStatusAsync(DbSession s, Guid companyId, Guid id, string from, string to, string? reason, string? comment, bool bulk = false)
    {
        var closing = to is ReviewStatuses.Resolved or ReviewStatuses.Accepted;
        var v = await s.QuerySingleAsync<int>("""
            UPDATE app.findings SET review_status = @to, version = version + 1, updated_at = now(),
              resolved_at = CASE WHEN @closing THEN now() END, resolved_by = CASE WHEN @closing THEN app.user_id() END,
              resolution_code = CASE WHEN @closing THEN @reason ELSE resolution_code END,
              resolved_evidence_hash = CASE WHEN @closing THEN evidence_hash ELSE resolved_evidence_hash END
            WHERE company_id = @companyId AND id = @id RETURNING version
            """, new { companyId, id, to, closing, reason });
        await s.ExecuteAsync("""
            INSERT INTO app.finding_events (tenant_id, company_id, finding_id, kind, actor_user_id, from_status, to_status, reason_code, comment, evidence_hash)
            SELECT app.tenant_id(), @companyId, @id, @kind, app.user_id(), @from, @to, @reason, @comment, evidence_hash FROM app.findings WHERE company_id = @companyId AND id = @id
            """, new { companyId, id, kind = bulk ? "BULK" : "STATUS", from, to, reason, comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim() });
        if (!bulk) await s.AuditAsync("finding.status", "finding", id.ToString(), companyId, new { from, to, reason });
        return v;
    }

    private static async Task RequireReviewerAsync(DbSession s, Guid companyId, Guid userId)
    {
        var perms = await s.ExecuteScalarAsync<long?>("""
            SELECT g.permissions FROM app.company_grants g JOIN app.memberships m ON m.tenant_id = g.tenant_id AND m.user_id = g.user_id AND m.revoked_at IS NULL
            WHERE g.tenant_id = app.tenant_id() AND g.company_id = @companyId AND g.user_id = @userId AND g.revoked_at IS NULL
            """, new { companyId, userId });
        if (perms is null || !((Permission)perms.Value).HasFlag(Permission.FindingsReview))
            throw AppException.Invalid("ASSIGNEE_NOT_ALLOWED", "Wybrana osoba nie ma uprawnień do przeglądu rozbieżności tej firmy.");
    }

    private static async Task<AppException> ConflictAsync(DbSession s, Guid companyId, Guid id)
    {
        var exists = await s.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM app.findings WHERE company_id = @companyId AND id = @id)", new { companyId, id });
        return exists ? AppException.Conflict("VERSION_CONFLICT", "Rozbieżność została w międzyczasie zmieniona. Odśwież widok.") : AppException.NotFound("Rozbieżność");
    }
}

public sealed record ReadinessCheck(string Code, string Status, string Detail, long? Count = null);
public sealed record MonthEndReadiness(string Period, string Readiness, IReadOnlyList<ReadinessCheck> Checks, DateTimeOffset ComputedAt);
public sealed record MonthEndReportDto(Guid Id, string Period, string Readiness, string ReportHash, Guid? ExportObjectId, DateTimeOffset CreatedAt);

/// <summary>Month-end readiness: READY only when every source is complete for the period, a reconciliation ran after the last ingestion,
/// nothing requiring review is open and no submission outcome is unknown. Unknown coverage makes the result UNKNOWN, never READY.</summary>
public sealed class MonthEndService(ObjectStorage storage, TimeProvider time)
{
    public async Task<MonthEndReadiness> ReadinessAsync(DbSession s, Guid companyId, string period)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var (from, to) = ParsePeriod(period);
        var checks = new List<ReadinessCheck>();

        var ksef = await ReconRunProcessor.KsefCoverageAsync(s, companyId, to);
        checks.Add(new("KSEF_COVERAGE", Map(ksef.Status), ksef.Reason ?? "Synchronizacja KSeF kompletna dla okresu."));

        var erp = await s.QuerySingleOrDefaultAsync<(Guid Id, string Coverage, string? Reason)?>("""
            SELECT id, coverage_status, coverage_reason FROM app.source_snapshots WHERE company_id = @companyId AND source = 'ERP' AND completed_at IS NOT NULL
              AND (period_from IS NULL OR period_from <= @from) AND (period_to IS NULL OR period_to >= @to)
            ORDER BY (coverage_status = 'COMPLETE') DESC, completed_at DESC LIMIT 1
            """, new { companyId, from, to });
        checks.Add(erp is { } e
            ? new("ERP_COVERAGE", e.Coverage == "COMPLETE" ? "OK" : e.Coverage == "UNKNOWN" ? "UNKNOWN" : "BLOCKER", e.Reason ?? "Kompletny eksport ERP dla okresu.")
            : new("ERP_COVERAGE", "UNKNOWN", "Brak importu ERP obejmującego cały okres."));

        var lastRun = await s.QuerySingleOrDefaultAsync<(Guid Id, DateTimeOffset At)?>("""
            SELECT id, created_at FROM app.recon_runs WHERE company_id = @companyId AND period_from <= @from AND period_to >= @to AND status = 'COMPLETED'
            ORDER BY created_at DESC LIMIT 1
            """, new { companyId, from, to });
        var lastIngest = await s.ExecuteScalarAsync<DateTimeOffset?>(
            "SELECT max(ingested_at) FROM app.documents WHERE company_id = @companyId AND issue_date BETWEEN @from AND @to", new { companyId, from, to });
        checks.Add(lastRun is null
            ? new("RECONCILIATION", "BLOCKER", "Nie uruchomiono uzgodnienia dla okresu.")
            : lastIngest is { } li && li > lastRun.Value.At
                ? new("RECONCILIATION", "BLOCKER", "Po ostatnim uzgodnieniu pojawiły się nowe dokumenty — uruchom ponownie.")
                : new("RECONCILIATION", "OK", "Uzgodnienie aktualne."));

        var open = await s.QuerySingleAsync<(long High, long Medium, long Other)>("""
            SELECT count(*) FILTER (WHERE severity = 'High'), count(*) FILTER (WHERE severity = 'Medium'), count(*) FILTER (WHERE severity IN ('Low','Info'))
            FROM app.findings WHERE company_id = @companyId AND review_status IN ('OPEN','IN_REVIEW','REOPENED')
              AND (period_from IS NULL OR period_from <= @to) AND (period_to IS NULL OR period_to >= @from)
            """, new { companyId, from, to });
        checks.Add(new("OPEN_FINDINGS", open.High + open.Medium > 0 ? "BLOCKER" : open.Other > 0 ? "WARNING" : "OK",
            $"Otwarte rozbieżności: wysokie {open.High}, średnie {open.Medium}, pozostałe {open.Other}.", open.High + open.Medium + open.Other));

        var bank = await s.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM app.bank_transactions WHERE company_id = @companyId AND booking_date BETWEEN @from AND @to
              AND match_status IN ('UNMATCHED','PROPOSED','NEEDS_REVIEW','NO_CANDIDATE')
            """, new { companyId, from, to });
        checks.Add(new("BANK_UNMATCHED", bank > 0 ? "WARNING" : "OK", $"Nierozliczone transakcje bankowe: {bank}.", bank));

        var postings = await s.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM app.posting_proposals p JOIN app.documents d ON d.tenant_id = p.tenant_id AND d.company_id = p.company_id AND d.id = p.document_id
            WHERE p.company_id = @companyId AND p.mode = 'ACTIVE' AND p.status IN ('NEEDS_REVIEW','APPROVED','AUTO_APPROVED','EXPORTED') AND d.issue_date BETWEEN @from AND @to
            """, new { companyId, from, to });
        checks.Add(new("POSTINGS_PENDING", postings > 0 ? "WARNING" : "OK", $"Dekretacje bez potwierdzenia zaksięgowania: {postings}.", postings));

        var unknown = await s.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM app.invoices WHERE company_id = @companyId AND status IN ('Queued','Submitting','SubmittedUnknown','Submitted')
              AND issue_date BETWEEN @from AND @to
            """, new { companyId, from, to });
        checks.Add(new("ISSUANCE_UNCONFIRMED", unknown > 0 ? "BLOCKER" : "OK", $"Faktury bez potwierdzonego wyniku w KSeF: {unknown}.", unknown));

        var readiness = checks.Any(c => c.Status == "BLOCKER") ? "NOT_READY" : checks.Any(c => c.Status == "UNKNOWN") ? "UNKNOWN" : "READY";
        return new MonthEndReadiness(period, readiness, checks, time.GetUtcNow());
    }

    public async Task<MonthEndReportDto> GenerateAsync(DbSession s, Guid companyId, string period)
    {
        s.Context.RequireWritable(companyId, Permission.DocumentsExport);
        var r = await ReadinessAsync(s, companyId, period);
        var (from, to) = ParsePeriod(period);
        var json = DbSession.ToJson(r);
        var snapshotHash = Hashing.Sha256Hex(json);

        var csv = new StringBuilder();
        csv.Append((char)0xFEFF);
        csv.Append("sekcja;kod;status;opis;liczba").Append("\r\n");
        csv.Append(CultureInfo.InvariantCulture, $"podsumowanie;READINESS;{r.Readiness};{Csv("Gotowość zamknięcia okresu " + period)};").Append("\r\n");
        foreach (var c in r.Checks) csv.Append(CultureInfo.InvariantCulture, $"kontrola;{c.Code};{c.Status};{Csv(c.Detail)};{c.Count}").Append("\r\n");
        var findings = await s.QueryAsync<(string Code, string Severity, string Status, string Reason, decimal? Delta, string? Currency, Guid Id)>("""
            SELECT code, severity, review_status, reason_code, amount_delta, currency, id FROM app.findings
            WHERE company_id = @companyId AND (period_from IS NULL OR period_from <= @to) AND (period_to IS NULL OR period_to >= @from)
              AND review_status <> 'OBSOLETE' AND code NOT IN ('MATCHED_EXACT','MATCHED_COMPOSITE')
            ORDER BY CASE severity WHEN 'High' THEN 1 WHEN 'Medium' THEN 2 WHEN 'Low' THEN 3 ELSE 4 END, code, id
            """, new { companyId, from, to });
        csv.Append("rozbieznosc;kod;waga;status;powod;roznica;waluta;id").Append("\r\n");
        foreach (var f in findings)
            csv.Append(CultureInfo.InvariantCulture, $"rozbieznosc;{f.Code};{f.Severity};{f.Status};{f.Reason};{(f.Delta is { } d ? DecimalText.Format2(d) : "")};{f.Currency};{f.Id}").Append("\r\n");
        csv.Append(CultureInfo.InvariantCulture, $"integralnosc;SHA256_STANU_GOTOWOSCI;;{snapshotHash};").Append("\r\n");

        // report_hash is the SHA-256 of the exact bytes the user downloads, so the file can be verified independently.
        var bytes = Encoding.UTF8.GetBytes(csv.ToString());
        var hash = Hashing.Sha256Hex(bytes);
        var obj = await storage.PutBytesAsync(s, companyId, "EXPORT", "text/csv; charset=utf-8", bytes);
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.month_end_reports (tenant_id, company_id, id, period, readiness, report, report_hash, export_object_id, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @period, @readiness, @json::jsonb, @hash, @obj, app.user_id())
            """, new { companyId, id, period, readiness = r.Readiness, json, hash, obj = obj.Id });
        await s.AuditAsync("month_end.report_generated", "month_end_report", id.ToString(), companyId, new { period, readiness = r.Readiness });
        return new MonthEndReportDto(id, period, r.Readiness, hash, obj.Id, time.GetUtcNow());
    }

    public async Task<IReadOnlyList<MonthEndReportDto>> ReportsAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<MonthEndReportDto>(
            "SELECT id, period, readiness, report_hash, export_object_id, created_at FROM app.month_end_reports WHERE company_id = @companyId ORDER BY created_at DESC LIMIT 100",
            new { companyId })).ToList();
    }

    public async Task<StoredObject> DownloadAsync(DbSession s, Guid companyId, Guid reportId, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var obj = await s.ExecuteScalarAsync<Guid?>("SELECT export_object_id FROM app.month_end_reports WHERE company_id = @companyId AND id = @reportId", new { companyId, reportId })
            ?? throw AppException.NotFound("Raport");
        var meta = await storage.ReadAsync(s, companyId, obj, output);
        await s.AuditAsync("month_end.report_downloaded", "month_end_report", reportId.ToString(), companyId);
        return meta;
    }

    public static (DateOnly From, DateOnly To) ParsePeriod(string period)
    {
        if (period is not { Length: 7 } || !DateOnly.TryParseExact(period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            throw AppException.Invalid("PERIOD_INVALID", "Okres w formacie RRRR-MM.");
        return (from, from.AddMonths(1).AddDays(-1));
    }

    private static string Map(CoverageStatus c) => c switch { CoverageStatus.Complete => "OK", CoverageStatus.Unknown => "UNKNOWN", _ => "BLOCKER" };

    /// <summary>CSV cell for semicolon-separated Polish Excel; neutralizes formula injection.</summary>
    /// <summary>One CSV cell rule for every export (formula neutralisation + RFC 4180 quoting, CR included).</summary>
    public static string Csv(string? v) => Platform.Csv.Cell(v);
}
