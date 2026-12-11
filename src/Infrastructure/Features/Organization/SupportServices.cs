using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;
using Npgsql;

namespace InvoiceOS.Infrastructure.Features.Organization;

public sealed record SupportRequestCreate(string Category, string Subject, string Message, Guid? CompanyId);

public sealed record SupportRequestDto(Guid Id, Guid? CompanyId, string Category, string Subject, string Message, string Status, DateTimeOffset CreatedAt,
    string? Answer, string? AnsweredBy, DateTimeOffset? AnsweredAt, bool ReadByOperator, bool Mine);

/// <summary>Support requests of an office (migration 0035). Members see their own requests, office-scope members all of the office's
/// (enforced by RLS). The audit entry records only the category: the subject and message are not copied into the audit chain.</summary>
public sealed class SupportService
{
    public static readonly string[] Categories = ["ACCOUNT", "KSEF", "IMPORT", "RECONCILIATION", "BILLING", "SECURITY", "OTHER"];
    /// <summary>Open requests one member may have at once (abuse bound; answered or closed ones do not count).</summary>
    public const int MaxOpenPerUser = 20;

    public async Task<Guid> CreateAsync(DbSession s, SupportRequestCreate r)
    {
        if (!Categories.Contains(r.Category)) throw AppException.Invalid("SUPPORT_CATEGORY_INVALID", "Nieznana kategoria zgłoszenia.");
        var subject = (r.Subject ?? "").Trim();
        var message = (r.Message ?? "").Trim();
        if (subject.Length is < 3 or > 200) throw AppException.Invalid("SUPPORT_SUBJECT_INVALID", "Temat musi mieć od 3 do 200 znaków.");
        if (message.Length is < 1 or > 4000) throw AppException.Invalid("SUPPORT_MESSAGE_INVALID", "Opis musi mieć od 1 do 4000 znaków.");
        // A company may be named only if the requester has access to it (otherwise it would reveal that the company exists).
        if (r.CompanyId is { } c && !s.Context.Companies.ContainsKey(c)) throw AppException.NotFound("Firma");
        var open = await s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.support_requests WHERE tenant_id = app.tenant_id() AND status = 'OPEN' AND created_by = @u",
            new { u = s.Context.UserId });
        if (open >= MaxOpenPerUser)
            throw AppException.Conflict("SUPPORT_TOO_MANY_OPEN", $"Masz już {MaxOpenPerUser} otwartych zgłoszeń. Poczekaj na odpowiedź.");
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.support_requests (tenant_id, id, company_id, category, subject, message, created_by)
            VALUES (app.tenant_id(), @id, @company, @category, @subject, @message, @u)
            """, new { id, company = r.CompanyId, category = r.Category, subject, message, u = s.Context.UserId });
        await s.AuditAsync("support.request_created", "support_request", id.ToString(), r.CompanyId, new { category = r.Category });
        return id;
    }

    public async Task<IReadOnlyList<SupportRequestDto>> ListAsync(DbSession s)
    {
        var rows = await s.QueryAsync<(Guid Id, Guid? CompanyId, string Category, string Subject, string Message, string Status, DateTime CreatedAt, string? Answer,
            string? AnsweredBy, DateTime? AnsweredAt, bool ReadByOperator, Guid CreatedBy)>("""
            SELECT id, company_id, category, subject, message, status, created_at, answer, answered_by, answered_at,
                   first_read_by_operator_at IS NOT NULL, created_by
            FROM app.support_requests WHERE tenant_id = app.tenant_id() ORDER BY created_at DESC LIMIT 200
            """);
        return rows.Select(x => new SupportRequestDto(x.Id, x.CompanyId, x.Category, x.Subject, x.Message, x.Status, new DateTimeOffset(x.CreatedAt, TimeSpan.Zero),
            x.Answer, x.AnsweredBy, x.AnsweredAt is { } a ? new DateTimeOffset(a, TimeSpan.Zero) : null, x.ReadByOperator, x.CreatedBy == s.Context.UserId)).ToList();
    }
}

public sealed record SupportListRow(Guid Id, Guid TenantId, string OfficeName, string Category, string Subject, string Status, DateTime CreatedAt,
    DateTime? AnsweredAt, bool ReadByOperator);
public sealed record SupportOpenRow(Guid Id, Guid TenantId, string Category, string Subject, string Message, string Status, DateTime CreatedAt, string? Answer);

/// <summary>Operator commands (InvoiceOS.Migrator support-*; runbook §11). Connects as invoiceos_owner. Reading a message and answering
/// are written to the office's audit chain by the database functions.</summary>
public static class SupportOperations
{
    public static async Task<IReadOnlyList<SupportListRow>> ListAsync(string ownerCs, string? status, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        return (await c.QueryAsync<SupportListRow>(new CommandDefinition("""
            SELECT id, tenant_id AS tenantid, office_name AS officename, category, subject, status, created_at AS createdat,
                   answered_at AS answeredat, read_by_operator AS readbyoperator
            FROM app.support_list(@status)
            """, new { status }, cancellationToken: ct))).ToList();
    }

    public static async Task<SupportOpenRow> OpenAsync(string ownerCs, Guid id, string @operator, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        return await c.QuerySingleAsync<SupportOpenRow>(new CommandDefinition("""
            SELECT id, tenant_id AS tenantid, category, subject, message, status, created_at AS createdat, answer FROM app.support_open(@id, @operator)
            """, new { id, @operator }, cancellationToken: ct));
    }

    public static async Task AnswerAsync(string ownerCs, Guid id, string @operator, string answer, bool close, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        await c.ExecuteAsync(new CommandDefinition("SELECT app.support_answer(@id, @operator, @answer, @close)", new { id, @operator, answer, close }, cancellationToken: ct));
    }
}
