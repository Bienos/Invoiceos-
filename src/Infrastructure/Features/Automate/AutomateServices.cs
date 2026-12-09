using System.Globalization;
using System.Text;
using System.Text.Json;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Guard;
using InvoiceOS.Domain.Imports;
using InvoiceOS.Domain.Rules;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Features.Guard;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Automate;

public sealed record ChartAccountInput(string Code, string Name, bool Active = true);
public sealed record ChartVersionDto(Guid Id, int Version, string Status, string Source, string ContentHash, Guid CreatedBy, DateTimeOffset CreatedAt, Guid? ApprovedBy,
    DateTimeOffset? ApprovedAt, int AccountCount);
public sealed record ChartDetail(ChartVersionDto Version, IReadOnlyList<ChartAccountInput> Accounts);

public sealed record RuleSetDto(Guid Id, int Version, string Status, string ContentHash, Guid ChartVersionId, DateOnly? EffectiveFrom, Guid? PreviousVersionId,
    Guid? SimulationId, string? Notes, Guid CreatedBy, DateTimeOffset CreatedAt, Guid? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? ActivatedAt,
    DateTimeOffset? RetiredAt, int RuleCount);
public sealed record RuleSetDetail(RuleSetDto RuleSet, IReadOnlyList<RuleDefinition> Rules);
public sealed record RuleSetDraft(IReadOnlyList<RuleDefinition> Rules, string? Notes);
public sealed record SimulationRequest(DateOnly PeriodFrom, DateOnly PeriodTo);
public sealed record SimulationDto(Guid Id, Guid RuleSetId, Guid? BaselineRuleSetId, DateOnly? PeriodFrom, DateOnly? PeriodTo, string Report, string ReportHash, int Items,
    int Changed, DateTimeOffset CreatedAt);
public sealed record SubmitRuleSetRequest(string Mode, DateOnly? EffectiveFrom, string? Reason);

public sealed record ApprovalDto(Guid Id, Guid CompanyId, string CompanyName, string SubjectType, Guid SubjectId, string SubjectHash, string Payload, string Status,
    Guid RequestedBy, string? RequestedByName, DateTimeOffset RequestedAt, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? Reason);
public sealed record ApprovalDecision(bool Approve, string SubjectHash, string? Reason);
public sealed record AutomationPolicyRequest(bool Enabled, decimal MaxGrossForAutoApproval, string? Reason);
public sealed record ProductionSendsRequest(bool Enabled, string? Reason);

public sealed record PostingProposalDto(Guid Id, Guid DocumentId, string? InvoiceNumber, string? KsefNumber, string? CounterpartyName, DateOnly? IssueDate, decimal? GrossTotal,
    string? Currency, Guid RuleSetId, string? RuleKey, string Mode, string Outcome, string ReasonCode, string Lines, string ProposalHash, string Status,
    string? PolicyDecision, Guid? DecidedBy, DateTimeOffset? DecidedAt, Guid? ExportId, string? ErpReference, DateTimeOffset CreatedAt);
public sealed record ProposalDecision(Guid ProposalId, string ProposalHash);
public sealed record BulkProposalRequest(IReadOnlyList<ProposalDecision> Items, bool Approve, string? Reason);
public sealed record ApplyRulesRequest(DateOnly PeriodFrom, DateOnly PeriodTo);
public sealed record ApplyRulesPayload(DateOnly PeriodFrom, DateOnly PeriodTo);
public sealed record ErpExportDto(Guid Id, string Format, Guid ObjectId, int ProposalCount, string ContentSha256, string Status, Guid? ConfirmationImportId,
    DateTimeOffset CreatedAt);

/// <summary>Shared two-person approvals. Requester and decider must differ (also enforced by a database constraint); the decision binds to the
/// exact subject hash shown to the decider, so a changed subject cannot be approved by accident.</summary>
public sealed class ApprovalService(TimeProvider time)
{
    public async Task<Guid> RequestAsync(DbSession s, Guid companyId, string subjectType, Guid subjectId, string subjectHash, object payload, string? reason)
    {
        var pending = await s.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM app.approvals WHERE company_id = @companyId AND subject_type = @subjectType AND subject_id = @subjectId AND status = 'PENDING')
            """, new { companyId, subjectType, subjectId });
        if (pending) throw AppException.Conflict("APPROVAL_ALREADY_PENDING", "Wniosek o zatwierdzenie już oczekuje.");
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.approvals (tenant_id, company_id, id, subject_type, subject_id, subject_hash, payload, requested_by, reason)
            VALUES (app.tenant_id(), @companyId, @id, @subjectType, @subjectId, @subjectHash, @payload::jsonb, app.user_id(), @reason)
            """, new { companyId, id, subjectType, subjectId, subjectHash, payload = DbSession.ToJson(payload), reason = Trim(reason, 1000) });
        await s.AuditAsync("approval.requested", "approval", id.ToString(), companyId, new { subjectType, subjectId });
        return id;
    }

    public async Task<IReadOnlyList<ApprovalDto>> ListAsync(DbSession s, Guid? companyId, string? status)
    {
        var companies = companyId is { } c ? [c] : s.Context.Companies.Where(kv => (kv.Value & (Permission.RulesApprove | Permission.RulesEdit | Permission.CompanySettings)) != 0)
            .Select(kv => kv.Key).ToArray();
        if (companyId is { } cid) s.Context.Require(cid, Permission.DocumentsRead);
        return (await s.QueryAsync<ApprovalDto>("""
            SELECT a.id, a.company_id, c.name AS company_name, a.subject_type, a.subject_id, a.subject_hash, a.payload::text AS payload, a.status, a.requested_by,
                   u.display_name AS requested_by_name, a.requested_at, a.decided_by, a.decided_at, a.reason
            FROM app.approvals a JOIN app.companies c ON c.tenant_id = a.tenant_id AND c.id = a.company_id LEFT JOIN app.users u ON u.id = a.requested_by
            WHERE a.tenant_id = app.tenant_id() AND a.company_id = ANY(@companies) AND (@status::text IS NULL OR a.status = @status)
            ORDER BY a.requested_at DESC LIMIT 200
            """, new { companies, status })).ToList();
    }

    /// <summary>Records the decision and returns the approval row for the subject-specific effect. Caller applies the effect in the same transaction.</summary>
    public async Task<(string SubjectType, Guid SubjectId, string Payload, Guid RequestedBy)> DecideAsync(DbSession s, Guid companyId, Guid approvalId, ApprovalDecision d,
        Permission required)
    {
        s.Context.RequireWritable(companyId, required);
        var a = await s.QuerySingleOrDefaultAsync<(string SubjectType, Guid SubjectId, string SubjectHash, string Payload, string Status, Guid RequestedBy)?>("""
            SELECT subject_type, subject_id, subject_hash, payload::text, status, requested_by FROM app.approvals
            WHERE company_id = @companyId AND id = @approvalId FOR UPDATE
            """, new { companyId, approvalId }) ?? throw AppException.NotFound("Wniosek");
        if (a.Status != "PENDING") throw AppException.Conflict("APPROVAL_NOT_PENDING", "Wniosek został już rozpatrzony.");
        if (a.RequestedBy == s.Context.UserId) throw new AppException(AppErrorKind.Forbidden, "TWO_PERSON_RULE", "Wniosek musi zatwierdzić inna osoba niż wnioskodawca.");
        if (!string.Equals(a.SubjectHash, d.SubjectHash, StringComparison.Ordinal))
            throw AppException.Conflict("SUBJECT_CHANGED", "Treść wniosku zmieniła się od czasu wyświetlenia. Odśwież i sprawdź ponownie.");
        await s.ExecuteAsync("""
            UPDATE app.approvals SET status = @st, decided_by = app.user_id(), decided_at = @now, reason = COALESCE(@reason, reason)
            WHERE company_id = @companyId AND id = @approvalId
            """, new { companyId, approvalId, st = d.Approve ? "APPROVED" : "REJECTED", now = time.GetUtcNow(), reason = Trim(d.Reason, 1000) });
        await s.AuditAsync(d.Approve ? "approval.approved" : "approval.rejected", "approval", approvalId.ToString(), companyId, new { a.SubjectType, a.SubjectId });
        return (a.SubjectType, a.SubjectId, a.Payload, a.RequestedBy);
    }

    public static string? Trim(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim().Length <= max ? v.Trim() : v.Trim()[..max];
}

public sealed class ChartService(ApprovalService approvals)
{
    public const int MaxAccounts = 5000;
    public const long MaxCsvBytes = 5 * 1024 * 1024;

    public async Task<IReadOnlyList<ChartVersionDto>> ListAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<ChartVersionDto>("""
            SELECT v.id, v.version, v.status, v.source, v.content_hash, v.created_by, v.created_at, v.approved_by, v.approved_at,
                   (SELECT count(*)::int FROM app.chart_accounts a WHERE a.tenant_id = v.tenant_id AND a.company_id = v.company_id AND a.chart_version_id = v.id) AS account_count
            FROM app.chart_versions v WHERE v.company_id = @companyId ORDER BY v.version DESC
            """, new { companyId })).ToList();
    }

    public async Task<ChartDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var v = (await ListAsync(s, companyId)).FirstOrDefault(x => x.Id == id) ?? throw AppException.NotFound("Plan kont");
        var accounts = (await s.QueryAsync<ChartAccountInput>(
            "SELECT code, name, active FROM app.chart_accounts WHERE company_id = @companyId AND chart_version_id = @id ORDER BY code", new { companyId, id })).ToList();
        return new ChartDetail(v, accounts);
    }

    public static async Task<ChartOfAccounts?> ApprovedAsync(DbSession s, Guid companyId)
    {
        var id = await s.ExecuteScalarAsync<Guid?>("SELECT id FROM app.chart_versions WHERE company_id = @companyId AND status = 'APPROVED'", new { companyId });
        return id is null ? null : await LoadAsync(s, companyId, id.Value);
    }

    public static async Task<ChartOfAccounts> LoadAsync(DbSession s, Guid companyId, Guid id)
    {
        var accounts = await s.QueryAsync<ChartAccountInput>(
            "SELECT code, name, active FROM app.chart_accounts WHERE company_id = @companyId AND chart_version_id = @id", new { companyId, id });
        return new ChartOfAccounts(id, accounts.ToDictionary(a => a.Code, a => new ChartAccount(a.Code, a.Name, a.Active), StringComparer.Ordinal));
    }

    /// <summary>
    /// Parses a chart-of-accounts CSV (UTF-8, ';', header with konto|code, nazwa|name and optional aktywne|active). Blank lines are skipped.
    /// Every malformed row is reported with its line number; nothing is guessed. An empty "aktywne" cell means active.
    /// </summary>
    public static IReadOnlyList<ChartAccountInput> ParseCsv(Stream csv)
    {
        var list = new List<ChartAccountInput>();
        var issues = new List<ValidationIssue>();
        try
        {
            using var text = StrictUtf8.OpenReader(csv, leaveOpen: true);
            var reader = new CsvStreamReader(text, ';');
            List<string>? header;
            do header = reader.ReadRecord(); while (header is not null && StrictUtf8.IsBlank(header));
            if (header is null) throw AppException.Invalid("CSV_EMPTY", "Plik jest pusty.");
            var names = header.Select(h => h.Trim().ToLowerInvariant()).ToArray();
            var iCode = Array.FindIndex(names, h => h is "code" or "konto");
            var iName = Array.FindIndex(names, h => h is "name" or "nazwa");
            var iActive = Array.FindIndex(names, h => h is "active" or "aktywne");
            if (iCode < 0 || iName < 0) throw AppException.Invalid("CSV_HEADER", "Wymagane kolumny: konto;nazwa[;aktywne].");
            var needed = Math.Max(iCode, iName) + 1;
            var line = 1L;
            while (reader.ReadRecord() is { } row)
            {
                line++;
                if (StrictUtf8.IsBlank(row)) continue;
                if (list.Count >= MaxAccounts) throw AppException.Invalid("CHART_TOO_LARGE", $"Plan kont może mieć maksymalnie {MaxAccounts} kont.");
                if (row.Count < needed) { AddIssue(issues, "ROW_TOO_SHORT", line, "Wiersz ma za mało kolumn."); continue; }
                bool active;
                if (iActive < 0 || iActive >= row.Count) active = true;
                else if (ParseActive(row[iActive]) is { } parsed) active = parsed;
                else { AddIssue(issues, "ACTIVE_VALUE_INVALID", line, "Kolumna aktywne: dozwolone 1/0, tak/nie, true/false, yes/no albo puste (aktywne)."); continue; }
                list.Add(new ChartAccountInput(row[iCode].Trim(), row[iName].Trim(), active));
            }
        }
        catch (DecoderFallbackException) { throw AppException.Invalid("CSV_ENCODING_INVALID", "Plik nie jest poprawnym tekstem UTF-8."); }
        catch (DomainException e) { throw AppException.Invalid(e.Code, "Plik CSV jest nieprawidłowy: " + e.Message); }
        if (issues.Count > 0) throw new AppException(AppErrorKind.Validation, "CHART_INVALID", "Plan kont zawiera błędy.", issues);
        return list;
    }

    private static void AddIssue(List<ValidationIssue> issues, string code, long line, string message)
    {
        if (issues.Count < 100) issues.Add(new(code, "wiersz " + line.ToString(CultureInfo.InvariantCulture), message));
    }

    /// <summary>Explicit yes/no vocabulary only; an empty cell means active (documented default). Anything else is rejected.</summary>
    public static bool? ParseActive(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "1" or "tak" or "true" or "yes" => true,
        "0" or "nie" or "false" or "no" => false,
        _ => null,
    };

    public async Task<Guid> CreateDraftAsync(DbSession s, Guid companyId, IReadOnlyList<ChartAccountInput> accounts, string source)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        var issues = Validate(accounts);
        if (issues.Count > 0) throw new AppException(AppErrorKind.Validation, "CHART_INVALID", "Plan kont zawiera błędy.", issues);
        var id = Guid.CreateVersion7();
        var version = await s.ExecuteScalarAsync<int>("SELECT coalesce(max(version), 0) + 1 FROM app.chart_versions WHERE company_id = @companyId", new { companyId });
        await s.ExecuteAsync("""
            INSERT INTO app.chart_versions (tenant_id, company_id, id, version, source, content_hash, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @version, @source, @hash, app.user_id())
            """, new { companyId, id, version, source, hash = Hash(accounts) });
        await s.ExecuteAsync("""
            INSERT INTO app.chart_accounts (tenant_id, company_id, chart_version_id, code, name, active)
            SELECT app.tenant_id(), @companyId, @id, u.code, u.name, u.active FROM unnest(@codes, @names, @actives) AS u(code, name, active)
            """, new { companyId, id, codes = accounts.Select(a => a.Code).ToArray(), names = accounts.Select(a => a.Name).ToArray(), actives = accounts.Select(a => a.Active).ToArray() });
        await s.AuditAsync("chart.draft_created", "chart_version", id.ToString(), companyId, new { version, accounts = accounts.Count });
        return id;
    }

    public async Task<Guid> RequestApprovalAsync(DbSession s, Guid companyId, Guid id, string? reason)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        var hash = await s.ExecuteScalarAsync<string>("SELECT content_hash FROM app.chart_versions WHERE company_id = @companyId AND id = @id AND status = 'DRAFT'", new { companyId, id })
            ?? throw AppException.NotFound("Wersja robocza planu kont");
        return await approvals.RequestAsync(s, companyId, "CHART", id, hash, new { chartVersionId = id }, reason);
    }

    internal static async Task ApplyApprovedAsync(DbSession s, Guid companyId, Guid chartId)
    {
        await s.ExecuteAsync("UPDATE app.chart_versions SET status = 'RETIRED' WHERE company_id = @companyId AND status = 'APPROVED'", new { companyId });
        var n = await s.ExecuteAsync("""
            UPDATE app.chart_versions SET status = 'APPROVED', approved_by = app.user_id(), approved_at = now()
            WHERE company_id = @companyId AND id = @chartId AND status = 'DRAFT'
            """, new { companyId, chartId });
        if (n == 0) throw AppException.Conflict("CHART_NOT_DRAFT", "Plan kont nie jest wersją roboczą.");
    }

    private static List<ValidationIssue> Validate(IReadOnlyList<ChartAccountInput> accounts)
    {
        var issues = new List<ValidationIssue>();
        if (accounts.Count == 0) issues.Add(new("CHART_EMPTY", null, "Plan kont nie może być pusty."));
        if (accounts.Count > MaxAccounts) issues.Add(new("CHART_TOO_LARGE", null, $"Maksymalnie {MaxAccounts} kont."));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in accounts)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(a.Code ?? "", "^[0-9A-Za-z][0-9A-Za-z\\-./]{0,39}$")) issues.Add(new("ACCOUNT_CODE_INVALID", a.Code, "Nieprawidłowy numer konta."));
            if (string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 200) issues.Add(new("ACCOUNT_NAME_INVALID", a.Code, "Nazwa konta: 1–200 znaków."));
            if (!seen.Add(a.Code ?? "")) issues.Add(new("ACCOUNT_DUPLICATE", a.Code, "Powtórzony numer konta."));
            if (issues.Count > 100) break;
        }
        return issues;
    }

    private static string Hash(IReadOnlyList<ChartAccountInput> accounts) =>
        Hashing.StableKey(accounts.OrderBy(a => a.Code, StringComparer.Ordinal).Select(a => a.Code + "|" + a.Name + "|" + (a.Active ? "1" : "0")).ToArray());
}

public sealed class RuleSetService(ApprovalService approvals)
{
    public const int MaxSimulationDocuments = 20000;

    private const string Columns = """
        r.id, r.version, r.status, r.content_hash, r.chart_version_id, r.effective_from, r.previous_version_id, r.simulation_id, r.notes, r.created_by, r.created_at,
        r.approved_by, r.approved_at, r.activated_at, r.retired_at, jsonb_array_length(r.content) AS rule_count
        """;

    public async Task<IReadOnlyList<RuleSetDto>> ListAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<RuleSetDto>($"SELECT {Columns} FROM app.rule_sets r WHERE r.company_id = @companyId ORDER BY r.version DESC", new { companyId })).ToList();
    }

    public async Task<RuleSetDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var dto = await s.QuerySingleOrDefaultAsync<RuleSetDto>($"SELECT {Columns} FROM app.rule_sets r WHERE r.company_id = @companyId AND r.id = @id", new { companyId, id })
            ?? throw AppException.NotFound("Zestaw reguł");
        var content = await s.QuerySingleAsync<string>("SELECT content::text FROM app.rule_sets WHERE company_id = @companyId AND id = @id", new { companyId, id });
        return new RuleSetDetail(dto, RuleSetSerializer.Deserialize(content));
    }

    public async Task<Guid> CreateDraftAsync(DbSession s, Guid companyId, RuleSetDraft d)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        var chart = await ChartService.ApprovedAsync(s, companyId) ?? throw AppException.Invalid("CHART_NOT_APPROVED", "Najpierw zatwierdź plan kont.");
        Validate(d.Rules, chart);
        var id = Guid.CreateVersion7();
        var version = await s.ExecuteScalarAsync<int>("SELECT coalesce(max(version), 0) + 1 FROM app.rule_sets WHERE company_id = @companyId", new { companyId });
        var previous = await s.ExecuteScalarAsync<Guid?>("SELECT id FROM app.rule_sets WHERE company_id = @companyId AND status = 'ACTIVE'", new { companyId });
        await s.ExecuteAsync("""
            INSERT INTO app.rule_sets (tenant_id, company_id, id, version, content, content_hash, chart_version_id, previous_version_id, notes, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @version, @content::jsonb, @hash, @chart, @previous, @notes, app.user_id())
            """, new { companyId, id, version, content = RuleSetSerializer.Serialize(d.Rules), hash = RuleSetSerializer.ContentHash(d.Rules), chart = chart.VersionId, previous,
            notes = ApprovalService.Trim(d.Notes, 2000) });
        await s.AuditAsync("rules.draft_created", "rule_set", id.ToString(), companyId, new { version, rules = d.Rules.Count });
        return id;
    }

    public async Task UpdateDraftAsync(DbSession s, Guid companyId, Guid id, RuleSetDraft d)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        var chart = await ChartService.ApprovedAsync(s, companyId) ?? throw AppException.Invalid("CHART_NOT_APPROVED", "Najpierw zatwierdź plan kont.");
        Validate(d.Rules, chart);
        var n = await s.ExecuteAsync("""
            UPDATE app.rule_sets SET content = @content::jsonb, content_hash = @hash, chart_version_id = @chart, notes = @notes, simulation_id = NULL
            WHERE company_id = @companyId AND id = @id AND status = 'DRAFT'
            """, new { companyId, id, content = RuleSetSerializer.Serialize(d.Rules), hash = RuleSetSerializer.ContentHash(d.Rules), chart = chart.VersionId,
            notes = ApprovalService.Trim(d.Notes, 2000) });
        if (n == 0) throw AppException.Conflict("RULE_SET_NOT_DRAFT", "Tylko wersję roboczą można edytować — utwórz nową wersję.");
        await s.AuditAsync("rules.draft_updated", "rule_set", id.ToString(), companyId, new { rules = d.Rules.Count });
    }

    private static void Validate(IReadOnlyList<RuleDefinition> rules, ChartOfAccounts chart)
    {
        var issues = RuleEngine.Validate(rules, chart);
        if (issues.Count > 0) throw new AppException(AppErrorKind.Validation, "RULES_INVALID", "Zestaw reguł zawiera błędy.", issues);
    }

    /// <summary>Historical replay over the period's documents vs the active baseline, with gold labels only from human-approved postings.</summary>
    public async Task<SimulationDto> SimulateAsync(DbSession s, Guid companyId, Guid id, SimulationRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        if (r.PeriodFrom > r.PeriodTo || r.PeriodTo.DayNumber - r.PeriodFrom.DayNumber > 400) throw AppException.Invalid("PERIOD_INVALID", "Nieprawidłowy okres symulacji.");
        var candidate = (await GetAsync(s, companyId, id)).Rules;
        var baselineId = await s.ExecuteScalarAsync<Guid?>("SELECT id FROM app.rule_sets WHERE company_id = @companyId AND status = 'ACTIVE'", new { companyId });
        IReadOnlyList<RuleDefinition>? baseline = baselineId is { } b && b != id ? (await GetAsync(s, companyId, b)).Rules : null;
        var docs = (await s.QueryAsync<(Guid Id, string Json)>("""
            SELECT id, normalized::text FROM app.documents WHERE company_id = @companyId AND source IN ('KSEF','MANUAL_XML') AND issue_date BETWEEN @from AND @to
            ORDER BY id LIMIT @max
            """, new { companyId, from = r.PeriodFrom, to = r.PeriodTo, max = MaxSimulationDocuments + 1 })).ToList();
        if (docs.Count > MaxSimulationDocuments) throw AppException.Invalid("SIMULATION_TOO_LARGE", $"Okres zawiera ponad {MaxSimulationDocuments} dokumentów — zawęź zakres.");
        var gold = (await s.QueryAsync<(Guid DocumentId, string Lines)>("""
            SELECT document_id, lines::text FROM app.posting_proposals
            WHERE company_id = @companyId AND mode = 'ACTIVE' AND decided_by IS NOT NULL AND status IN ('APPROVED','EXPORTED','POSTING_CONFIRMED')
              AND document_id = ANY(@ids)
            """, new { companyId, ids = docs.Select(d => d.Id).ToArray() })).ToDictionary(g => g.DocumentId, g => g.Lines);
        var items = docs.Select(d =>
        {
            var doc = DocumentWriter.Deserialize(d.Json)!;
            GoldLabel? label = gold.TryGetValue(d.Id, out var lines) ? new GoldLabel(JsonSerializer.Deserialize<List<PostingLine>>(lines, DbSession.Json)!) : null;
            return new SimulationItem(d.Id.ToString(), PostingEngine.Facts(doc), label);
        });
        var report = RuleSimulator.Simulate(candidate, baseline, items);
        var stored = report with { Rows = report.Rows.Where(x => x.Changed || x.GoldVerdict == "INCORRECT" || x.Candidate.Kind == RuleOutcomeKind.Conflict).Take(500).ToList() };
        var simId = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.rule_simulations (tenant_id, company_id, id, rule_set_id, baseline_rule_set_id, period_from, period_to, report, report_hash, items, changed, created_by)
            VALUES (app.tenant_id(), @companyId, @simId, @id, @baseline, @from, @to, @report::jsonb, @hash, @items, @changed, app.user_id())
            """, new { companyId, simId, id, baseline = baseline is null ? null : baselineId, from = r.PeriodFrom, to = r.PeriodTo, report = DbSession.ToJson(stored),
            hash = report.ReportHash, items = report.Total, changed = report.Changed });
        await s.ExecuteAsync("UPDATE app.rule_sets SET simulation_id = @simId WHERE company_id = @companyId AND id = @id AND status = 'DRAFT'", new { companyId, id, simId });
        await s.AuditAsync("rules.simulated", "rule_set", id.ToString(), companyId, new { items = report.Total, changed = report.Changed, precision = report.Precision });
        return new SimulationDto(simId, id, baseline is null ? null : baselineId, r.PeriodFrom, r.PeriodTo, DbSession.ToJson(stored), report.ReportHash, report.Total, report.Changed, DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<SimulationDto>> SimulationsAsync(DbSession s, Guid companyId, Guid ruleSetId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<SimulationDto>("""
            SELECT id, rule_set_id, baseline_rule_set_id, period_from, period_to, report::text AS report, report_hash, items, changed, created_at
            FROM app.rule_simulations WHERE company_id = @companyId AND rule_set_id = @ruleSetId ORDER BY created_at DESC LIMIT 20
            """, new { companyId, ruleSetId })).ToList();
    }

    /// <summary>Submits a simulated draft for two-person approval in ACTIVE or SHADOW mode. Content is frozen from here on.</summary>
    public async Task<Guid> SubmitAsync(DbSession s, Guid companyId, Guid id, SubmitRuleSetRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        if (r.Mode is not ("ACTIVE" or "SHADOW")) throw AppException.Invalid("MODE_INVALID", "Tryb: ACTIVE lub SHADOW.");
        var row = await s.QuerySingleOrDefaultAsync<(string Status, string Hash, Guid? Simulation)?>(
            "SELECT status, content_hash, simulation_id FROM app.rule_sets WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id })
            ?? throw AppException.NotFound("Zestaw reguł");
        if (row.Status != "DRAFT") throw AppException.Conflict("RULE_SET_NOT_DRAFT", "Zestaw nie jest wersją roboczą.");
        if (row.Simulation is null) throw AppException.Invalid("SIMULATION_REQUIRED", "Przed zatwierdzeniem uruchom symulację na danych historycznych.");
        await s.ExecuteAsync("UPDATE app.rule_sets SET status = 'PENDING_APPROVAL', submitted_at = now(), effective_from = @eff WHERE company_id = @companyId AND id = @id",
            new { companyId, id, eff = r.EffectiveFrom });
        return await approvals.RequestAsync(s, companyId, "RULE_SET", id, row.Hash + "|" + r.Mode, new { mode = r.Mode, effectiveFrom = r.EffectiveFrom }, r.Reason);
    }

    public async Task<Guid> RequestRollbackAsync(DbSession s, Guid companyId, Guid targetId, string? reason)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        var row = await s.QuerySingleOrDefaultAsync<(string Status, string Hash, DateTimeOffset? Activated)?>(
            "SELECT status, content_hash, activated_at FROM app.rule_sets WHERE company_id = @companyId AND id = @targetId", new { companyId, targetId })
            ?? throw AppException.NotFound("Zestaw reguł");
        if (row.Status != "RETIRED" || row.Activated is null) throw AppException.Invalid("ROLLBACK_TARGET_INVALID", "Przywrócić można tylko wcześniej aktywną, wycofaną wersję.");
        return await approvals.RequestAsync(s, companyId, "RULE_ROLLBACK", targetId, row.Hash + "|ROLLBACK", new { mode = "ACTIVE" }, reason);
    }

    internal static async Task ApplyApprovedAsync(DbSession s, Guid companyId, Guid id, string payload, bool approved)
    {
        if (!approved)
        {
            await s.ExecuteAsync("UPDATE app.rule_sets SET status = 'REJECTED' WHERE company_id = @companyId AND id = @id AND status = 'PENDING_APPROVAL'", new { companyId, id });
            return;
        }
        var mode = JsonDocument.Parse(payload).RootElement.GetProperty("mode").GetString();
        await s.ExecuteAsync("UPDATE app.rule_sets SET status = 'APPROVED', approved_by = app.user_id(), approved_at = now() WHERE company_id = @companyId AND id = @id AND status = 'PENDING_APPROVAL'",
            new { companyId, id });
        await ActivateAsync(s, companyId, id, mode!);
        await Organization.OfficeService.MarkStepAsync(s, "rules");
    }

    internal static async Task ApplyRollbackAsync(DbSession s, Guid companyId, Guid targetId) => await ActivateAsync(s, companyId, targetId, "ACTIVE");

    private static async Task ActivateAsync(DbSession s, Guid companyId, Guid id, string mode)
    {
        await s.ExecuteAsync("UPDATE app.rule_sets SET status = 'RETIRED', retired_at = now() WHERE company_id = @companyId AND status = @mode AND id <> @id", new { companyId, mode, id });
        var n = await s.ExecuteAsync("UPDATE app.rule_sets SET status = @mode, activated_at = now(), retired_at = NULL WHERE company_id = @companyId AND id = @id AND status IN ('APPROVED','RETIRED')",
            new { companyId, id, mode });
        if (n == 0) throw AppException.Conflict("RULE_SET_STATE", "Nie można aktywować zestawu w obecnym stanie.");
        // Pending (unreviewed) proposals from the previous set in this mode are superseded; decided ones stay untouched.
        await s.ExecuteAsync("""
            UPDATE app.posting_proposals SET status = 'SUPERSEDED' WHERE company_id = @companyId AND mode = @mode AND status = 'NEEDS_REVIEW' AND rule_set_id <> @id
            """, new { companyId, mode, id });
        await s.AuditAsync("rules.activated", "rule_set", id.ToString(), companyId, new { mode });
    }
}

/// <summary>Turns documents into posting proposals using the active (and shadow) rule set. Shadow proposals are never approvable.</summary>
public static class PostingEngine
{
    public static RuleFacts Facts(NormalizedDocument d) => new(
        d.Direction,
        d.Direction == DocumentDirection.Incoming ? Val(d.IssuerNip) : Val(d.BuyerNip),
        Val(d.DocumentType),
        Val(d.Currency),
        d.NetTotalDerived.IsPresent ? d.NetTotalDerived.Value : null,
        d.VatTotalDerived.IsPresent ? d.VatTotalDerived.Value : null,
        d.GrossTotal.IsPresent ? d.GrossTotal.Value : null,
        d.Lines.Where(l => l.Description.IsPresent).Select(l => l.Description.Value!).Take(50).ToList());

    private static string? Val(FieldValue<string> v) => v.IsPresent ? v.Value : null;

    public static string ProposalHash(Guid documentId, Guid ruleSetId, RuleOutcome o) => Hashing.StableKey(
        [documentId.ToString("N"), ruleSetId.ToString("N"), o.Kind.ToString(), o.RuleKey, o.ReasonCode,
        .. o.Lines.Select(l => l.Account + ":" + l.Side + ":" + l.Amount.ToString(CultureInfo.InvariantCulture))]);
}

public sealed class PostingService(ObjectStorage storage, SubscriptionService subscriptions, TimeProvider time)
{
    public const string ApplyJobKind = "rules.apply";
    public const string ExportFormat = "invoiceos.posting-neutral/1";
    public const int MaxBulk = 200;

    public async Task<Guid> RequestApplyAsync(DbSession s, Guid companyId, ApplyRulesRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.RulesEdit);
        await subscriptions.RequireAsync(s, Capability.Automation);
        if (r.PeriodFrom > r.PeriodTo || r.PeriodTo.DayNumber - r.PeriodFrom.DayNumber > 400) throw AppException.Invalid("PERIOD_INVALID", "Nieprawidłowy okres.");
        var job = await s.EnqueueAsync(new JobRequest(ApplyJobKind, $"apply:{companyId:N}:{r.PeriodFrom:yyyyMMdd}:{r.PeriodTo:yyyyMMdd}:{time.GetUtcNow():yyyyMMddHHmm}", companyId,
            new ApplyRulesPayload(r.PeriodFrom, r.PeriodTo), RequestedBy: s.Context.UserId, MaxAttempts: 3));
        await s.AuditAsync("rules.apply_requested", "job", job.JobId.ToString(), companyId);
        return job.JobId;
    }

    /// <summary>Worker: evaluates active and shadow rule sets for the period's documents. Existing decided proposals are never changed;
    /// undecided ones are superseded only when the outcome changed.</summary>
    public static async Task<int> ApplyAsync(DbSession s, ClaimedJob job)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var p = job.PayloadAs<ApplyRulesPayload>();
        var sets = (await s.QueryAsync<(Guid Id, string Status, string Content)>(
            "SELECT id, status, content::text FROM app.rule_sets WHERE company_id = @companyId AND status IN ('ACTIVE','SHADOW')", new { companyId })).ToList();
        if (sets.Count == 0) return 0;
        var settings = await s.QuerySingleAsync<(bool Enabled, decimal Max)>(
            "SELECT automation_enabled, automation_max_gross FROM app.company_settings WHERE company_id = @companyId", new { companyId });
        var policy = new AutomationPolicy(settings.Enabled, settings.Max);
        var coverage = await ReconRunProcessor.KsefCoverageAsync(s, companyId, p.PeriodTo);
        var docs = (await s.QueryAsync<(Guid Id, string Json, bool OpenFindings)>("""
            SELECT d.id, d.normalized::text,
                   EXISTS (SELECT 1 FROM app.finding_document_links l
                             JOIN app.findings f ON f.tenant_id = l.tenant_id AND f.company_id = l.company_id AND f.id = l.finding_id
                             WHERE l.tenant_id = d.tenant_id AND l.company_id = d.company_id AND l.document_id = d.id
                               AND f.review_status IN ('OPEN','IN_REVIEW','REOPENED'))
            FROM app.documents d WHERE d.company_id = @companyId AND d.source IN ('KSEF','MANUAL_XML') AND d.issue_date BETWEEN @from AND @to
            """, new { companyId, from = p.PeriodFrom, to = p.PeriodTo })).ToList();
        var current = (await s.QueryAsync<(Guid Id, Guid DocumentId, string Mode, string Hash, string Status)>("""
            SELECT id, document_id, mode, proposal_hash, status FROM app.posting_proposals WHERE company_id = @companyId AND status <> 'SUPERSEDED' AND document_id = ANY(@ids)
            """, new { companyId, ids = docs.Select(d => d.Id).ToArray() })).ToDictionary(c => (c.DocumentId, c.Mode));

        var supersede = new List<Guid>();
        var ins = new List<(Guid Doc, Guid Set, string? Key, string Mode, string Outcome, string Reason, string Lines, string Hash, string Status, string Policy)>();
        foreach (var set in sets)
        {
            var rules = RuleSetSerializer.Deserialize(set.Content);
            var byKey = rules.ToDictionary(r => r.Key, StringComparer.Ordinal);
            foreach (var d in docs)
            {
                var doc = DocumentWriter.Deserialize(d.Json)!;
                var outcome = RuleEngine.Evaluate(rules, PostingEngine.Facts(doc));
                var hash = PostingEngine.ProposalHash(d.Id, set.Id, outcome);
                if (current.TryGetValue((d.Id, set.Status), out var existing))
                {
                    if (existing.Hash == hash || existing.Status != "NEEDS_REVIEW") continue;
                    supersede.Add(existing.Id);
                }
                string status = "NEEDS_REVIEW", decision = set.Status == "SHADOW" ? "SHADOW_MODE" : "POLICY_DISABLED";
                if (set.Status == "ACTIVE")
                {
                    var (auto, reason) = policy.Decide(outcome, outcome.RuleKey is { } k ? byKey.GetValueOrDefault(k) : null,
                        doc.GrossTotal.IsPresent ? doc.GrossTotal.Value : null, coverage.Status == CoverageStatus.Complete, d.OpenFindings);
                    decision = reason;
                    if (auto) status = "AUTO_APPROVED";
                }
                ins.Add((d.Id, set.Id, outcome.RuleKey, set.Status, outcome.Kind.ToString(), outcome.ReasonCode, JsonSerializer.Serialize(outcome.Lines, DbSession.Json), hash, status, decision));
            }
        }
        await s.AssertFenceAsync(job);
        if (supersede.Count > 0)
            await s.ExecuteAsync("UPDATE app.posting_proposals SET status = 'SUPERSEDED' WHERE company_id = @companyId AND id = ANY(@ids) AND status = 'NEEDS_REVIEW'",
                new { companyId, ids = supersede.ToArray() });
        if (ins.Count > 0)
            await s.ExecuteAsync("""
                INSERT INTO app.posting_proposals (tenant_id, company_id, document_id, rule_set_id, rule_key, mode, outcome, reason_code, lines, proposal_hash, status,
                  policy_decision, approval_hash, decided_at)
                SELECT app.tenant_id(), @companyId, u.doc, u.rs, u.rk, u.mode, u.outcome, u.reason, u.lines::jsonb, u.hash, u.status, u.policy,
                       CASE WHEN u.status = 'AUTO_APPROVED' THEN u.hash END, CASE WHEN u.status = 'AUTO_APPROVED' THEN now() END
                FROM unnest(@docs, @rss, @rks, @modes, @outcomes, @reasons, @lines, @hashes, @statuses, @policies)
                  AS u(doc, rs, rk, mode, outcome, reason, lines, hash, status, policy)
                ON CONFLICT DO NOTHING
                """, new
            {
                companyId,
                docs = ins.Select(i => i.Doc).ToArray(), rss = ins.Select(i => i.Set).ToArray(), rks = ins.Select(i => i.Key).ToArray(),
                modes = ins.Select(i => i.Mode).ToArray(), outcomes = ins.Select(i => i.Outcome).ToArray(), reasons = ins.Select(i => i.Reason).ToArray(),
                lines = ins.Select(i => i.Lines).ToArray(), hashes = ins.Select(i => i.Hash).ToArray(), statuses = ins.Select(i => i.Status).ToArray(),
                policies = ins.Select(i => i.Policy).ToArray(),
            });
        await s.AuditAsync("rules.applied", "company", companyId.ToString(), companyId, new { proposals = ins.Count, superseded = supersede.Count });
        return ins.Count;
    }

    private const string ProposalColumns = """
        p.id, p.document_id, d.invoice_number, d.ksef_number, CASE WHEN d.direction = 'INCOMING' THEN d.issuer_name ELSE d.buyer_name END AS counterparty_name,
        d.issue_date, d.gross_total, d.currency, p.rule_set_id, p.rule_key, p.mode, p.outcome, p.reason_code, p.lines::text AS lines, p.proposal_hash, p.status,
        p.policy_decision, p.decided_by, p.decided_at, p.export_id, p.erp_reference, p.created_at
        """;

    public async Task<Page<PostingProposalDto>> ListAsync(DbSession s, Guid companyId, string? status, string mode, string? cursor, int? size)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var n = Paging.Size(size);
        var cur = Paging.Decode(cursor);
        DateTimeOffset? curAt = cur is { Length: 2 } ? DateTimeOffset.Parse(cur[0], CultureInfo.InvariantCulture) : null;
        Guid? curId = cur is { Length: 2 } ? Guid.Parse(cur[1]) : null;
        var rows = (await s.QueryAsync<PostingProposalDto>($"""
            SELECT {ProposalColumns}
            FROM app.posting_proposals p JOIN app.documents d ON d.tenant_id = p.tenant_id AND d.company_id = p.company_id AND d.id = p.document_id
            WHERE p.tenant_id = app.tenant_id() AND p.company_id = @companyId AND p.mode = @mode AND (@status::text IS NULL OR p.status = @status)
              AND (@curId::uuid IS NULL OR (p.created_at, p.id) < (@curAt, @curId))
            ORDER BY p.created_at DESC, p.id DESC LIMIT @limit
            """, new { companyId, status, mode, curAt, curId, limit = n + 1 })).ToList();
        string? next = null;
        if (rows.Count > n) { rows = rows.Take(n).ToList(); next = Paging.Encode(rows[^1].CreatedAt.ToString("O", CultureInfo.InvariantCulture), rows[^1].Id.ToString()); }
        return new Page<PostingProposalDto>(rows, next);
    }

    /// <summary>Approve/reject proposals; each decision is bound to the proposal hash the reviewer saw. Bounded to 200 per call.</summary>
    public async Task<IReadOnlyList<(Guid Id, string Outcome)>> DecideAsync(DbSession s, Guid companyId, BulkProposalRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.PostingsApprove);
        if (r.Items.Count is 0 or > MaxBulk) throw AppException.Invalid("BULK_SIZE", $"Od 1 do {MaxBulk} pozycji.");
        var results = new List<(Guid, string)>();
        foreach (var item in r.Items.DistinctBy(i => i.ProposalId))
        {
            var row = await s.QuerySingleOrDefaultAsync<(string Status, string Hash, string Mode, string Outcome)?>(
                "SELECT status, proposal_hash, mode, outcome FROM app.posting_proposals WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id = item.ProposalId });
            if (row is null) { results.Add((item.ProposalId, "NOT_FOUND")); continue; }
            var v = row.Value;
            if (v.Mode != "ACTIVE") { results.Add((item.ProposalId, "SHADOW_NOT_APPROVABLE")); continue; }
            if (v.Status != "NEEDS_REVIEW") { results.Add((item.ProposalId, "NOT_PENDING")); continue; }
            if (v.Hash != item.ProposalHash) { results.Add((item.ProposalId, "HASH_MISMATCH")); continue; }
            if (r.Approve && v.Outcome != "Proposal") { results.Add((item.ProposalId, "NOTHING_TO_APPROVE")); continue; }
            await s.ExecuteAsync("""
                UPDATE app.posting_proposals SET status = @st, decided_by = app.user_id(), decided_at = now(), approval_hash = CASE WHEN @approve THEN proposal_hash END
                WHERE company_id = @companyId AND id = @id
                """, new { companyId, id = item.ProposalId, st = r.Approve ? "APPROVED" : "REJECTED", approve = r.Approve });
            results.Add((item.ProposalId, "APPLIED"));
        }
        await s.AuditAsync(r.Approve ? "posting.approved" : "posting.rejected", "posting_proposal", null, companyId,
            new { count = results.Count(x => x.Item2 == "APPLIED") });
        return results;
    }

    /// <summary>Generates the neutral ERP buffer file for approved proposals not yet exported. Nothing is written to any ERP directly.</summary>
    public async Task<ErpExportDto> ExportAsync(DbSession s, Guid companyId)
    {
        s.Context.RequireWritable(companyId, Permission.DocumentsExport | Permission.PostingsApprove);
        var rows = (await s.QueryAsync<(Guid Id, Guid DocumentId, string? Ksef, string? Number, DateOnly? Date, string? Currency, string Lines, string Hash)>("""
            SELECT p.id, p.document_id, d.ksef_number, d.invoice_number, d.issue_date, d.currency, p.lines::text, p.proposal_hash
            FROM app.posting_proposals p JOIN app.documents d ON d.tenant_id = p.tenant_id AND d.company_id = p.company_id AND d.id = p.document_id
            WHERE p.company_id = @companyId AND p.mode = 'ACTIVE' AND p.status IN ('APPROVED','AUTO_APPROVED') AND p.approval_hash = p.proposal_hash
            ORDER BY d.issue_date, p.id FOR UPDATE OF p
            """, new { companyId })).ToList();
        if (rows.Count == 0) throw AppException.Invalid("NOTHING_TO_EXPORT", "Brak zatwierdzonych dekretacji do eksportu.");
        var exportId = Guid.CreateVersion7();
        // RFC 4180 line terminator (CRLF) regardless of the server OS, so the file bytes and their SHA-256 are reproducible.
        var sb = new StringBuilder();
        sb.Append("format;export_id;proposal_id;proposal_hash;document_id;ksef_number;invoice_number;issue_date;line_no;account;side;amount;currency").Append("\r\n");
        foreach (var r in rows)
        {
            var lines = JsonSerializer.Deserialize<List<PostingLine>>(r.Lines, DbSession.Json)!;
            for (var i = 0; i < lines.Count; i++)
            {
                // Amounts come from source totals stored at scale 2. The file states amounts at scale 2, so a value with more
                // decimals would be rounded: refuse to export instead of changing the approved amount.
                if (decimal.Round(lines[i].Amount, 2) != lines[i].Amount)
                    throw AppException.Invalid("EXPORT_AMOUNT_SCALE", "Dekretacja zawiera kwotę z więcej niż 2 miejscami po przecinku; eksport wstrzymany.");
                sb.Append(CultureInfo.InvariantCulture, $"{ExportFormat};{exportId};{r.Id};{r.Hash};{r.DocumentId};{MonthEndService.Csv(r.Ksef)};{MonthEndService.Csv(r.Number)};" +
                    $"{r.Date:yyyy-MM-dd};{i + 1};{lines[i].Account};{lines[i].Side};{DecimalText.Format2(lines[i].Amount)};{r.Currency}").Append("\r\n");
            }
        }
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var obj = await storage.PutBytesAsync(s, companyId, "EXPORT", "text/csv; charset=utf-8", bytes);
        await s.ExecuteAsync("""
            INSERT INTO app.erp_exports (tenant_id, company_id, id, format, object_id, proposal_count, content_sha256, created_by)
            VALUES (app.tenant_id(), @companyId, @exportId, @format, @obj, @count, @sha, app.user_id())
            """, new { companyId, exportId, format = ExportFormat, obj = obj.Id, count = rows.Count, sha = obj.Sha256Hex });
        await s.ExecuteAsync("UPDATE app.posting_proposals SET status = 'EXPORTED', export_id = @exportId WHERE company_id = @companyId AND id = ANY(@ids)",
            new { companyId, exportId, ids = rows.Select(r => r.Id).ToArray() });
        await s.AuditAsync("posting.exported", "erp_export", exportId.ToString(), companyId, new { proposals = rows.Count });
        return new ErpExportDto(exportId, ExportFormat, obj.Id, rows.Count, obj.Sha256Hex, "GENERATED", null, time.GetUtcNow());
    }

    public async Task<IReadOnlyList<ErpExportDto>> ExportsAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<ErpExportDto>("""
            SELECT id, format, object_id, proposal_count, content_sha256, status, confirmation_import_id, created_at FROM app.erp_exports
            WHERE company_id = @companyId ORDER BY created_at DESC LIMIT 100
            """, new { companyId })).ToList();
    }

    public async Task<StoredObject> DownloadExportAsync(DbSession s, Guid companyId, Guid exportId, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var obj = await s.ExecuteScalarAsync<Guid?>("SELECT object_id FROM app.erp_exports WHERE company_id = @companyId AND id = @exportId", new { companyId, exportId })
            ?? throw AppException.NotFound("Eksport");
        var meta = await storage.ReadAsync(s, companyId, obj, output);
        await s.ExecuteAsync("UPDATE app.erp_exports SET status = 'DOWNLOADED' WHERE company_id = @companyId AND id = @exportId AND status = 'GENERATED'", new { companyId, exportId });
        await s.AuditAsync("posting.export_downloaded", "erp_export", exportId.ToString(), companyId);
        return meta;
    }

    /// <summary>Worker: imports the ERP's posting confirmation file (proposal_id;proposal_hash;result;erp_reference). Only rows that refer to an
    /// exported proposal with the identical hash are applied; posted status is never inferred.</summary>
    public const int MaxConfirmationRows = 200_000;

    public async Task ProcessConfirmationAsync(DbSession s, ClaimedJob job, Guid importId)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var imp = await s.QuerySingleAsync<(string Status, Guid FileObjectId)>(
            "SELECT status, file_object_id FROM app.import_jobs WHERE company_id = @companyId AND id = @importId", new { companyId, importId });
        if (imp.Status is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") return;
        var bytes = await storage.ReadBytesAsync(s, companyId, imp.FileObjectId);

        // Phase 1: read and validate the whole file. A file-level defect (encoding, CSV syntax, header, size) fails the
        // import before any proposal is touched, so a broken file never leaves a partial confirmation behind.
        var rows = new List<(long Row, Guid ProposalId, string Hash, string Result, string ErpRef)>();
        var rejections = new List<object>();
        long read = 0;
        try
        {
            using var text = StrictUtf8.OpenReader(new MemoryStream(bytes));
            var reader = new CsvStreamReader(text, ';');
            List<string>? first;
            do first = reader.ReadRecord(); while (first is not null && StrictUtf8.IsBlank(first));
            var header = first?.Select(h => h.Trim().ToLowerInvariant()).ToArray();
            if (header is null || !header.Contains("proposal_id") || !header.Contains("proposal_hash") || !header.Contains("result"))
            {
                await DocumentImportProcessor.FailAsync(s, companyId, importId, "CONFIRMATION_HEADER_INVALID");
                return;
            }
            int iId = Array.IndexOf(header, "proposal_id"), iHash = Array.IndexOf(header, "proposal_hash"), iRes = Array.IndexOf(header, "result"), iRef = Array.IndexOf(header, "erp_reference");
            var seen = new HashSet<Guid>();
            var line = 1L;
            while (reader.ReadRecord() is { } row)
            {
                line++;
                if (StrictUtf8.IsBlank(row)) continue;
                if (++read > MaxConfirmationRows)
                {
                    await DocumentImportProcessor.FailAsync(s, companyId, importId, "TOO_MANY_ROWS");
                    return;
                }
                string Cell(int i) => i >= 0 && i < row.Count ? row[i].Trim() : "";
                if (!Guid.TryParse(Cell(iId), out var pid)) { rejections.Add(new { row = line, code = "PROPOSAL_ID_INVALID", column = "proposal_id" }); continue; }
                var result = Cell(iRes).ToUpperInvariant();
                if (result is not ("POSTED" or "REJECTED")) { rejections.Add(new { row = line, code = "RESULT_INVALID", column = "result" }); continue; }
                var erpRef = Cell(iRef);
                if (erpRef.Length > 200) { rejections.Add(new { row = line, code = "ERP_REFERENCE_TOO_LONG", column = "erp_reference" }); continue; }
                if (!seen.Add(pid)) { rejections.Add(new { row = line, code = "DUPLICATE_PROPOSAL", column = "proposal_id" }); continue; }
                rows.Add((line, pid, Cell(iHash), result, erpRef));
            }
        }
        catch (DecoderFallbackException)
        {
            await DocumentImportProcessor.FailAsync(s, companyId, importId, "CSV_ENCODING_INVALID");
            return;
        }
        catch (DomainException e)
        {
            await DocumentImportProcessor.FailAsync(s, companyId, importId, e.Code);
            return;
        }

        // Phase 2: apply rows that refer to an exported proposal with the identical hash. Posted status is never inferred.
        long accepted = 0;
        var exports = new HashSet<Guid>();
        foreach (var r in rows)
        {
            var export = await s.ExecuteScalarAsync<Guid?>("""
                UPDATE app.posting_proposals SET status = @st, erp_reference = NULLIF(@erpRef, ''), confirmed_at = now(), confirmation_import_id = @importId
                WHERE company_id = @companyId AND id = @pid AND status = 'EXPORTED' AND proposal_hash = @hash RETURNING export_id
                """, new { companyId, pid = r.ProposalId, hash = r.Hash, st = r.Result == "POSTED" ? "POSTING_CONFIRMED" : "POSTING_REJECTED", erpRef = r.ErpRef, importId });
            if (export is null) { rejections.Add(new { row = r.Row, code = "PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH", column = "proposal_id" }); continue; }
            exports.Add(export.Value);
            accepted++;
        }
        // An export is CONFIRMATION_IMPORTED only when every proposal in it has an ERP outcome; otherwise PARTIALLY_CONFIRMED.
        if (exports.Count > 0)
            await s.ExecuteAsync("""
                UPDATE app.erp_exports e SET confirmation_import_id = @importId,
                       status = CASE WHEN EXISTS (SELECT 1 FROM app.posting_proposals p
                                                  WHERE p.tenant_id = e.tenant_id AND p.company_id = e.company_id AND p.export_id = e.id AND p.status = 'EXPORTED')
                                     THEN 'PARTIALLY_CONFIRMED' ELSE 'CONFIRMATION_IMPORTED' END
                WHERE e.company_id = @companyId AND e.id = ANY(@ids)
                """, new { companyId, importId, ids = exports.ToArray() });
        await DocumentImportProcessor.FinishAsync(s, companyId, importId, null, read, accepted, rejections.Take(1000).ToList(), rejections.Count);
        await s.AuditAsync("posting.confirmation_imported", "import", importId.ToString(), companyId, new { accepted, rejected = rejections.Count });
    }
}

/// <summary>Applies approved subject-specific effects. All approval decisions go through here so that each subject type has exactly one effect path.</summary>
public sealed class ApprovalWorkflow(ApprovalService approvals)
{
    public async Task DecideAsync(DbSession s, Guid companyId, Guid approvalId, ApprovalDecision d)
    {
        var subjectType = await s.ExecuteScalarAsync<string>("SELECT subject_type FROM app.approvals WHERE company_id = @companyId AND id = @approvalId", new { companyId, approvalId })
            ?? throw AppException.NotFound("Wniosek");
        var required = subjectType switch
        {
            "RULE_SET" or "RULE_ROLLBACK" or "CHART" => Permission.RulesApprove,
            "AUTOMATION_POLICY" => Permission.RulesApprove,
            "PRODUCTION_SENDS" => Permission.CompanySettings,
            _ => Permission.PostingsApprove,
        };
        var a = await approvals.DecideAsync(s, companyId, approvalId, d, required);
        switch (a.SubjectType)
        {
            case "CHART":
                if (d.Approve) await ChartService.ApplyApprovedAsync(s, companyId, a.SubjectId);
                break;
            case "RULE_SET":
                await RuleSetService.ApplyApprovedAsync(s, companyId, a.SubjectId, a.Payload, d.Approve);
                break;
            case "RULE_ROLLBACK":
                if (d.Approve) await RuleSetService.ApplyRollbackAsync(s, companyId, a.SubjectId);
                break;
            case "AUTOMATION_POLICY":
                if (d.Approve)
                {
                    var p = JsonSerializer.Deserialize<AutomationPolicyRequest>(a.Payload, DbSession.Json)!;
                    await s.ExecuteAsync("""
                        UPDATE app.company_settings SET automation_enabled = @e, automation_max_gross = @m, updated_at = now(), updated_by = app.user_id(), version = version + 1
                        WHERE company_id = @companyId
                        """, new { companyId, e = p.Enabled, m = p.MaxGrossForAutoApproval });
                }
                break;
            case "PRODUCTION_SENDS":
                if (d.Approve)
                {
                    var p = JsonSerializer.Deserialize<ProductionSendsRequest>(a.Payload, DbSession.Json)!;
                    await s.ExecuteAsync("""
                        UPDATE app.company_settings SET production_sends_enabled = @e, production_sends_granted_by = CASE WHEN @e THEN @by END,
                          production_sends_granted_at = CASE WHEN @e THEN now() END, ksef_write_environment = CASE WHEN @e THEN 'PROD' ELSE ksef_write_environment END,
                          updated_at = now(), updated_by = app.user_id(), version = version + 1
                        WHERE company_id = @companyId
                        """, new { companyId, e = p.Enabled, by = a.RequestedBy });
                }
                break;
            default:
                throw AppException.Invalid("SUBJECT_UNSUPPORTED", "Nieobsługiwany typ wniosku.");
        }
    }

    public async Task<Guid> RequestAutomationPolicyAsync(DbSession s, Guid companyId, AutomationPolicyRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.CompanySettings);
        if (r.MaxGrossForAutoApproval is < 0 or > 1_000_000m) throw AppException.Invalid("CAP_INVALID", "Limit kwoty poza zakresem.");
        var payload = new AutomationPolicyRequest(r.Enabled, decimal.Round(r.MaxGrossForAutoApproval, 2), null);
        return await approvals.RequestAsync(s, companyId, "AUTOMATION_POLICY", companyId, Hashing.Sha256Hex(DbSession.ToJson(payload)), payload, r.Reason);
    }

    /// <summary>Production KSeF sends: a two-person, per-company grant. The deployment-level release flag is checked separately by the write gateway.</summary>
    public async Task<Guid> RequestProductionSendsAsync(DbSession s, Guid companyId, ProductionSendsRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.CompanySettings);
        var isDemo = await s.ExecuteScalarAsync<bool>("SELECT is_demo FROM app.companies WHERE id = @companyId", new { companyId });
        if (isDemo && r.Enabled) throw AppException.Invalid("DEMO_COMPANY", "Firma demonstracyjna nie może wysyłać do produkcyjnego KSeF.");
        var payload = new ProductionSendsRequest(r.Enabled, null);
        return await approvals.RequestAsync(s, companyId, "PRODUCTION_SENDS", companyId, Hashing.Sha256Hex(DbSession.ToJson(payload)), payload, r.Reason);
    }
}
