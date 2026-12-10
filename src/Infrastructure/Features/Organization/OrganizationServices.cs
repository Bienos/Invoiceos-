using System.Security.Cryptography;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Storage;
using Dapper;
using Npgsql;

namespace InvoiceOS.Infrastructure.Features.Organization;

public sealed record OfficeSummary(Guid Id, string Name, string Role, bool IsDemo, bool KillSwitch);
public sealed record MeResponse(Guid UserId, string Email, string DisplayName, IReadOnlyList<OfficeSummary> Offices);

/// <summary>Resolves identities and builds a fresh <see cref="AccessContext"/> per request from memberships and grants.</summary>
public sealed class IdentityService(Db db)
{
    public async Task<(Guid UserId, bool Disabled)> EnsureUserAsync(string issuer, string subject, string email, string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject)) throw new AppException(AppErrorKind.Unauthenticated, "IDENTITY_INVALID", "Brak identyfikatora użytkownika.");
        email = string.IsNullOrWhiteSpace(email) ? $"{subject}@unknown.invalid" : email.Trim();
        name = string.IsNullOrWhiteSpace(name) ? email : name.Trim();
        if (name.Length > 200) name = name[..200];
        return await db.RunSystemAsync(async (c, tx) => await c.QuerySingleAsync<(Guid, bool)>(
            new CommandDefinition("SELECT user_id, disabled FROM app.upsert_user(@issuer, @subject, @email, @name)", new { issuer, subject, email, name }, tx, cancellationToken: ct)), ct);
    }

    /// <summary>Opens a server-side session (migration 0021). Null when the user is disabled.</summary>
    public Task<Guid?> OpenSessionAsync(Guid userId, int hours, CancellationToken ct) =>
        db.RunSystemAsync((c, tx) => c.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT app.session_open(@userId, @hours)", new { userId, hours }, tx, cancellationToken: ct)), ct);

    /// <summary>True only for an unrevoked, unexpired session of this user whose account is enabled.</summary>
    public Task<bool> SessionActiveAsync(Guid sessionId, Guid userId, CancellationToken ct) =>
        db.RunSystemAsync((c, tx) => c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT app.session_active(@sessionId, @userId)", new { sessionId, userId }, tx, cancellationToken: ct)), ct);

    public Task<int> RevokeSessionAsync(Guid sessionId, Guid userId, CancellationToken ct) =>
        db.RunSystemAsync((c, tx) => c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT app.session_revoke(@sessionId, @userId)", new { sessionId, userId }, tx, cancellationToken: ct)), ct);

    public Task<int> RevokeAllSessionsAsync(Guid userId, string reason, CancellationToken ct) =>
        db.RunSystemAsync((c, tx) => c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT app.session_revoke_all(@userId, @reason)", new { userId, reason }, tx, cancellationToken: ct)), ct);

    public async Task<MeResponse> MeAsync(Guid userId, CancellationToken ct) =>
        await db.RunSystemAsync(async (c, tx) =>
        {
            var offices = (await c.QueryAsync<OfficeSummary>(new CommandDefinition(
                "SELECT tenant_id AS id, office_name AS name, role, is_demo, kill_switch FROM app.user_offices(@userId)", new { userId }, tx, cancellationToken: ct))).ToList();
            // Own user row is visible through RLS with only app.user_id set.
            await Db.ApplyContextAsync(c, tx, new AccessContext { TenantId = Guid.Empty, UserId = userId, Actor = ActorKind.User }, ct);
            var u = await c.QuerySingleOrDefaultAsync<(string Email, string DisplayName)>(new CommandDefinition(
                "SELECT email, display_name FROM app.users WHERE id = @userId", new { userId }, tx, cancellationToken: ct));
            return new MeResponse(userId, u.Email ?? "", u.DisplayName ?? "", offices);
        }, ct);

    /// <summary>Returns null when the user has no active membership in the office (callers answer 404, not 403).</summary>
    public async Task<AccessContext?> ContextAsync(Guid userId, Guid tenantId, CancellationToken ct)
    {
        var rows = await db.RunSystemAsync(async (c, tx) => (await c.QueryAsync<(string Role, bool OfficeKill, Guid? CompanyId, long? Permissions, bool? CompanyKill)>(
            new CommandDefinition("SELECT role, office_kill_switch, company_id, permissions, company_kill_switch FROM app.principal_context(@userId, @tenantId)",
                new { userId, tenantId }, tx, cancellationToken: ct))).ToList(), ct);
        if (rows.Count == 0) return null;
        var role = Enum.Parse<OfficeRole>(rows[0].Role);
        var companies = rows.Where(r => r.CompanyId is not null).ToDictionary(r => r.CompanyId!.Value, r => (Permission)r.Permissions!.Value);
        return new AccessContext
        {
            TenantId = tenantId,
            UserId = userId,
            Actor = ActorKind.User,
            Role = role,
            OfficePermissions = RolePermissions.Office(role),
            Companies = companies,
            OfficeKillSwitch = rows[0].OfficeKill,
            KilledCompanies = rows.Where(r => r.CompanyKill == true).Select(r => r.CompanyId!.Value).ToHashSet(),
        };
    }
}

public sealed record MemberDto(Guid UserId, string DisplayName, string Email, string Role, string Status, IReadOnlyList<GrantDto> Grants);
public sealed record GrantDto(Guid CompanyId, string CompanyName, long Permissions, IReadOnlyList<string> PermissionNames);
public sealed record InvitationCreated(Guid InvitationId, string Token, DateTimeOffset ExpiresAt, string DeliveryNote);
public sealed record InvitationDto(Guid Id, string Email, string Role, DateTimeOffset ExpiresAt, DateTimeOffset? AcceptedAt, DateTimeOffset? RevokedAt);
public sealed record GrantRequest(Guid CompanyId, long Permissions);
public sealed record OnboardingStep(string Step, string Label, bool Done);

public sealed class OfficeService(Db db, TenantKeyRing keys, TimeProvider time, SubscriptionService subscriptions)
{
    public static readonly IReadOnlyList<(string Step, string Label)> Steps =
    [
        ("office", "Utwórz biuro"), ("invite_team", "Zaproś zespół"), ("company", "Dodaj firmę"), ("connection", "Skonfiguruj połączenie"),
        ("first_import", "Zaimportuj pierwsze dokumenty"), ("first_recon", "Uruchom pierwsze uzgodnienie"), ("rules", "Zatwierdź plan kont i reguły"),
        ("billing_series", "Skonfiguruj serię numeracji"), ("plan", "Wybierz plan"),
    ];

    public async Task<Guid> CreateOfficeAsync(Guid userId, string name, string? nip, bool demo, string planCode, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length is < 1 or > 200) throw AppException.Invalid("OFFICE_NAME_INVALID", "Nazwa biura jest wymagana (do 200 znaków).");
        var n = Nip.Normalize(nip);
        if (nip is not null && nip.Length > 0 && (n is null || !Nip.IsValid(n))) throw AppException.Invalid("NIP_INVALID", "Nieprawidłowy NIP.");
        _ = PlanCatalog.Get(planCode);
        var office = Guid.CreateVersion7();
        var (wrapped, mref) = await keys.NewWrappedKeyAsync(office, ct);
        return await db.RunSystemAsync(async (c, tx) => await c.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT app.create_office(@office, @userId, @name, @n, @demo, @planCode, @trial, @wrapped, @mref)",
            new { office, userId, name, n, demo, planCode, trial = PlanCatalog.TrialDays, wrapped, mref }, tx, cancellationToken: ct)), ct);
    }

    public async Task<IReadOnlyList<OnboardingStep>> OnboardingAsync(DbSession s)
    {
        var done = (await s.QueryAsync<string>("SELECT step FROM app.onboarding_steps WHERE tenant_id = app.tenant_id()")).ToHashSet();
        return Steps.Select(x => new OnboardingStep(x.Step, x.Label, done.Contains(x.Step))).ToList();
    }

    public static Task MarkStepAsync(DbSession s, string step) => s.ExecuteAsync(
        "INSERT INTO app.onboarding_steps (tenant_id, step, completed_by) VALUES (app.tenant_id(), @step, @u) ON CONFLICT DO NOTHING",
        new { step, u = s.Context.UserId });

    public async Task<IReadOnlyList<MemberDto>> MembersAsync(DbSession s)
    {
        var members = await s.QueryAsync<(Guid UserId, string DisplayName, string Email, string Role, string Status)>("""
            SELECT m.user_id, u.display_name, u.email, m.role, m.status FROM app.memberships m JOIN app.users u ON u.id = m.user_id
            WHERE m.tenant_id = app.tenant_id() ORDER BY m.status, u.display_name
            """);
        var grants = (await s.QueryAsync<(Guid UserId, Guid CompanyId, string Name, long Permissions)>("""
            SELECT g.user_id, g.company_id, c.name, g.permissions FROM app.company_grants g JOIN app.companies c ON c.tenant_id = g.tenant_id AND c.id = g.company_id
            WHERE g.tenant_id = app.tenant_id() AND g.revoked_at IS NULL ORDER BY c.name
            """)).ToLookup(g => g.UserId);
        return members.Select(m => new MemberDto(m.UserId, m.DisplayName, s.Context.OfficeScope || m.UserId == s.Context.UserId ? m.Email : "", m.Role, m.Status,
            grants[m.UserId].Select(g => new GrantDto(g.CompanyId, g.Name, g.Permissions, PermissionNames((Permission)g.Permissions))).ToList())).ToList();
    }

    public static IReadOnlyList<string> PermissionNames(Permission p) =>
        Enum.GetValues<Permission>().Where(x => x != Permission.None && (p & x) == x && System.Numerics.BitOperations.PopCount((ulong)x) == 1).Select(x => x.ToString()).ToList();

    public async Task<InvitationCreated> InviteAsync(DbSession s, string email, OfficeRole role, IReadOnlyList<GrantRequest> grants)
    {
        s.Context.RequireOffice(Permission.OfficeMembersManage);
        email = (email ?? "").Trim();
        if (email.Length is < 3 or > 320 || !email.Contains('@', StringComparison.Ordinal)) throw AppException.Invalid("EMAIL_INVALID", "Nieprawidłowy adres e-mail.");
        if (role == OfficeRole.Owner && s.Context.Role != OfficeRole.Owner) throw new AppException(AppErrorKind.Forbidden, "ROLE_NOT_ALLOWED", "Tylko właściciel może zapraszać właścicieli.");
        foreach (var g in grants)
        {
            if (((Permission)g.Permissions & ~RolePermissions.CompanyCeiling(role)) != 0)
                throw AppException.Invalid("GRANT_EXCEEDS_ROLE", "Uprawnienia przekraczają zakres roli.");
            var exists = await s.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM app.companies WHERE tenant_id = app.tenant_id() AND id = @CompanyId AND archived_at IS NULL)", g);
            if (!exists) throw AppException.NotFound("Firma");
        }
        await SubscriptionService.LockPlanLimitsAsync(s);
        await subscriptions.RequireAsync(s, Capability.Write, usersAfterAction: await SubscriptionService.SeatsInUseAsync(s) + 1);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.CreateVersion7();
        var expires = time.GetUtcNow().AddDays(7);
        await s.ExecuteAsync("""
            INSERT INTO app.invitations (tenant_id, id, email, role, company_grants, token_sha256, expires_at, created_by)
            VALUES (app.tenant_id(), @id, @email, @role, @grants::jsonb, @hash, @expires, @u)
            """, new { id, email, role = role.ToString(), grants = DbSession.ToJson(grants.Select(g => new { companyId = g.CompanyId, permissions = g.Permissions })),
                hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)), expires, u = s.Context.UserId });
        await s.AuditAsync("membership.invited", "invitation", id.ToString(), null, new { role = role.ToString(), companies = grants.Count });
        await MarkStepAsync(s, "invite_team");
        return new InvitationCreated(id, token, expires, "Wysyłka e-mail nie jest skonfigurowana w tym środowisku — przekaż link zaproszenia bezpiecznym kanałem.");
    }

    public async Task<IReadOnlyList<InvitationDto>> InvitationsAsync(DbSession s)
    {
        s.Context.RequireOffice(Permission.OfficeMembersManage);
        return (await s.QueryAsync<InvitationDto>("SELECT id, email, role, expires_at, accepted_at, revoked_at FROM app.invitations WHERE tenant_id = app.tenant_id() ORDER BY created_at DESC LIMIT 200")).ToList();
    }

    public async Task RevokeInvitationAsync(DbSession s, Guid id)
    {
        s.Context.RequireOffice(Permission.OfficeMembersManage);
        var n = await s.ExecuteAsync("UPDATE app.invitations SET revoked_at = now() WHERE tenant_id = app.tenant_id() AND id = @id AND accepted_at IS NULL AND revoked_at IS NULL", new { id });
        if (n == 0) throw AppException.NotFound("Zaproszenie");
        await s.AuditAsync("membership.invitation_revoked", "invitation", id.ToString(), null);
    }

    public async Task<Guid> AcceptInvitationAsync(Guid userId, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) throw AppException.Invalid("INVITATION_INVALID", "Zaproszenie jest nieprawidłowe lub wygasło.");
        try
        {
            return await db.RunSystemAsync(async (c, tx) => await c.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "SELECT app.accept_invitation(@hash, @userId)", new { hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)), userId }, tx, cancellationToken: ct)), ct);
        }
        catch (PostgresException e) when (e.MessageText == "INVITATION_EMAIL_MISMATCH")
        {
            throw new AppException(AppErrorKind.Forbidden, e.MessageText, "Zaproszenie wysłano na inny adres e-mail. Zaloguj się kontem, na które przyszło zaproszenie.");
        }
        catch (PostgresException e) when (e.MessageText.StartsWith("INVITATION_", StringComparison.Ordinal))
        {
            throw AppException.Conflict(e.MessageText, e.MessageText == "INVITATION_ALREADY_MEMBER" ? "Jesteś już członkiem tego biura." : "Zaproszenie jest nieprawidłowe lub wygasło.");
        }
    }

    public async Task RevokeMemberAsync(DbSession s, Guid userId)
    {
        s.Context.RequireOffice(Permission.OfficeMembersManage);
        if (userId == s.Context.UserId) throw AppException.Conflict("CANNOT_REVOKE_SELF", "Nie można odebrać dostępu samemu sobie.");
        var role = await s.ExecuteScalarAsync<string>("SELECT role FROM app.memberships WHERE tenant_id = app.tenant_id() AND user_id = @userId AND status = 'ACTIVE'", new { userId });
        if (role is null) throw AppException.NotFound("Członek zespołu");
        if (role == "Owner")
        {
            var owners = await s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.memberships WHERE tenant_id = app.tenant_id() AND role = 'Owner' AND status = 'ACTIVE'");
            if (owners <= 1) throw AppException.Conflict("LAST_OWNER", "Biuro musi mieć co najmniej jednego właściciela.");
            if (s.Context.Role != OfficeRole.Owner) throw new AppException(AppErrorKind.Forbidden, "ROLE_NOT_ALLOWED", "Tylko właściciel może odebrać dostęp właścicielowi.");
        }
        await s.ExecuteAsync("UPDATE app.memberships SET status = 'REVOKED', revoked_at = now(), revoked_by = @u WHERE tenant_id = app.tenant_id() AND user_id = @userId",
            new { userId, u = s.Context.UserId });
        await s.AuditAsync("membership.revoked", "user", userId.ToString(), null, new { role });
    }

    public async Task SetGrantAsync(DbSession s, Guid userId, GrantRequest g)
    {
        s.Context.RequireOffice(Permission.OfficeMembersManage);
        var role = await s.ExecuteScalarAsync<string>("SELECT role FROM app.memberships WHERE tenant_id = app.tenant_id() AND user_id = @userId AND status = 'ACTIVE'", new { userId });
        if (role is null) throw AppException.NotFound("Członek zespołu");
        if (((Permission)g.Permissions & ~RolePermissions.CompanyCeiling(Enum.Parse<OfficeRole>(role))) != 0)
            throw AppException.Invalid("GRANT_EXCEEDS_ROLE", "Uprawnienia przekraczają zakres roli.");
        if (g.Permissions == 0)
        {
            await s.ExecuteAsync("UPDATE app.company_grants SET revoked_at = now(), revoked_by = @u WHERE tenant_id = app.tenant_id() AND company_id = @CompanyId AND user_id = @userId AND revoked_at IS NULL",
                new { g.CompanyId, userId, u = s.Context.UserId });
        }
        else
        {
            await s.ExecuteAsync("""
                INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @CompanyId, @userId, @Permissions, @u)
                ON CONFLICT (tenant_id, company_id, user_id) DO UPDATE SET permissions = excluded.permissions, granted_by = excluded.granted_by, granted_at = now(), revoked_at = NULL, revoked_by = NULL
                """, new { g.CompanyId, userId, g.Permissions, u = s.Context.UserId });
        }
        await s.AuditAsync("membership.grant_changed", "user", userId.ToString(), g.CompanyId, new { permissions = g.Permissions });
    }

    public async Task SetOfficeKillSwitchAsync(DbSession s, bool on, string? reason)
    {
        s.Context.RequireOffice(Permission.OfficeSecurityManage);
        await s.ExecuteAsync("UPDATE app.offices SET kill_switch = @on, kill_switch_reason = @reason WHERE id = app.tenant_id()", new { on, reason = Trim(reason, 300) });
        await s.AuditAsync(on ? "security.office_kill_switch_on" : "security.office_kill_switch_off", "office", s.Context.TenantId.ToString(), null);
    }

    /// <summary>Tenant data-key rotation (runbook §5.3): new objects use a new key; existing objects keep theirs (now decrypt-only).</summary>
    public async Task<DataKeyRotated> RotateDataKeyAsync(DbSession s)
    {
        s.Context.RequireOffice(Permission.OfficeSecurityManage);
        var (wrapped, masterRef) = await keys.NewWrappedKeyAsync(s.Context.TenantId, s.Ct);
        var keyId = await s.ExecuteScalarAsync<Guid>("SELECT app.rotate_tenant_key(@wrapped, @masterRef)", new { wrapped, masterRef });
        var decryptOnly = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.tenant_keys WHERE tenant_id = app.tenant_id() AND status = 'DECRYPT_ONLY'");
        await s.AuditAsync("security.data_key_rotated", "office", s.Context.TenantId.ToString(), null, new { keyId });
        return new DataKeyRotated(keyId, decryptOnly);
    }

    internal static string? Trim(string? v, int max) => v is null ? null : (v.Length > max ? v[..max] : v).Trim();
}

public sealed record DataKeyRotated(Guid ActiveKeyId, int DecryptOnlyKeys);
public sealed record CompanyDto(Guid Id, string Name, string Nip, bool IsDemo, bool KillSwitch, DateTimeOffset CreatedAt, bool Granted, long Permissions,
    int OpenFindings, DateTimeOffset? LastKsefSync, string KsefCoverage);
public sealed record CompanySettingsDto(decimal ReconAmountTolerance, bool ReconRequirePosted, bool AutomationEnabled, decimal AutomationMaxGross,
    string KsefWriteEnvironment, bool ProductionSendsEnabled, string DefaultCurrency, bool AiEnabled, string AiMode, int Version,
    string? SellerAddressLine1, string? SellerAddressLine2, string? SellerBankAccount);
public sealed record SellerProfileUpdate(string AddressLine1, string? AddressLine2, string? BankAccount, int Version);

public sealed class CompanyService(SubscriptionService subscriptions)
{
    public async Task<IReadOnlyList<CompanyDto>> ListAsync(DbSession s)
    {
        var rows = await s.QueryAsync<(Guid Id, string Name, string Nip, bool IsDemo, bool KillSwitch, DateTimeOffset CreatedAt)>(
            "SELECT id, name, nip, is_demo, kill_switch, created_at FROM app.companies WHERE tenant_id = app.tenant_id() AND archived_at IS NULL ORDER BY name, id");
        var granted = s.Context.CompanyIds.ToArray();
        var findings = (await s.QueryAsync<(Guid CompanyId, int N)>(
            "SELECT company_id, count(*)::int FROM app.findings WHERE tenant_id = app.tenant_id() AND company_id = ANY(@granted) AND review_status IN ('OPEN','IN_REVIEW','REOPENED') AND severity <> 'Info' GROUP BY company_id",
            new { granted })).ToDictionary(x => x.CompanyId, x => x.N);
        var sync = (await s.QueryAsync<(Guid CompanyId, DateTimeOffset? Last, DateTimeOffset? Complete)>(
            "SELECT company_id, max(last_run_at), min(complete_up_to) FROM app.ksef_sync_cursors WHERE tenant_id = app.tenant_id() AND company_id = ANY(@granted) GROUP BY company_id",
            new { granted })).ToDictionary(x => x.CompanyId);
        return rows.Select(r =>
        {
            var g = s.Context.Companies.TryGetValue(r.Id, out var p);
            var cov = !g ? "NO_ACCESS" : sync.TryGetValue(r.Id, out var sy) ? (sy.Complete is null ? "INCOMPLETE" : "PARTIAL_UP_TO") : "NOT_CONNECTED";
            return new CompanyDto(r.Id, r.Name, g ? r.Nip : Nip.Mask(r.Nip), r.IsDemo, r.KillSwitch, r.CreatedAt, g, (long)p,
                findings.GetValueOrDefault(r.Id), g && sync.TryGetValue(r.Id, out var s2) ? s2.Last : null, cov);
        }).ToList();
    }

    public async Task<Guid> CreateAsync(DbSession s, string name, string nip, bool demo)
    {
        s.Context.RequireOffice(Permission.OfficeCompaniesManage);
        name = (name ?? "").Trim();
        var n = Nip.Normalize(nip);
        if (name.Length is < 1 or > 300) throw AppException.Invalid("COMPANY_NAME_INVALID", "Nazwa firmy jest wymagana.");
        if (n is null || !Nip.IsValid(n)) throw AppException.Invalid("NIP_INVALID", "Nieprawidłowy NIP (suma kontrolna).");
        var officeDemo = await s.ExecuteScalarAsync<bool>("SELECT is_demo FROM app.offices WHERE id = app.tenant_id()");
        if (officeDemo && !demo) throw AppException.Invalid("DEMO_OFFICE_DEMO_ONLY", "W biurze demonstracyjnym można tworzyć tylko firmy DEMO.");
        await SubscriptionService.LockPlanLimitsAsync(s);
        var active = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.companies WHERE tenant_id = app.tenant_id() AND archived_at IS NULL");
        await subscriptions.RequireAsync(s, Capability.Write, active + 1);
        var id = Guid.CreateVersion7();
        try
        {
            await s.ExecuteAsync("INSERT INTO app.companies (tenant_id, id, name, nip, is_demo, created_by) VALUES (app.tenant_id(), @id, @name, @n, @demo, @u)",
                new { id, name, n, demo, u = s.Context.UserId });
        }
        catch (PostgresException e) when (e.SqlState == "23505")
        {
            throw AppException.Conflict("COMPANY_NIP_EXISTS", "Firma o tym NIP już istnieje w biurze.");
        }
        // The new company joins this transaction's RLS scope (as it will be in the creator's next request context): the creator holds
        // OfficeCompaniesManage, verified above. Without this, company-scoped rows (settings) could not be created atomically.
        await s.ExecuteAsync("SELECT set_config('app.company_ids', array_append(app.company_ids(), @id)::text, true)", new { id });
        await s.ExecuteAsync("INSERT INTO app.company_settings (tenant_id, company_id, updated_by) VALUES (app.tenant_id(), @id, @u)", new { id, u = s.Context.UserId });
        var ceiling = RolePermissions.CompanyCeiling(s.Context.Role ?? OfficeRole.ReadOnly);
        if (ceiling != Permission.None)
            await s.ExecuteAsync("INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), @id, @u, @p, @u)",
                new { id, u = s.Context.UserId, p = (long)ceiling });
        await s.AuditAsync("company.created", "company", id.ToString(), id, new { demo });
        await OfficeService.MarkStepAsync(s, "company");
        return id;
    }

    public async Task<CompanySettingsDto> SettingsAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return await s.QuerySingleOrDefaultAsync<CompanySettingsDto>("""
            SELECT recon_amount_tolerance, recon_require_posted, automation_enabled, automation_max_gross, ksef_write_environment, production_sends_enabled,
                   default_currency, ai_enabled, ai_mode, version, seller_address_line1, seller_address_line2, seller_bank_account
            FROM app.company_settings WHERE company_id = @companyId
            """, new { companyId }) ?? throw AppException.NotFound("Firma");
    }

    public sealed record SettingsUpdate(decimal ReconAmountTolerance, bool ReconRequirePosted, string KsefWriteEnvironment, string DefaultCurrency, bool AiEnabled, int Version);

    /// <summary>Ordinary settings. Automation policy and production sends change only through two-person approvals (Automate module).</summary>
    public async Task UpdateSettingsAsync(DbSession s, Guid companyId, SettingsUpdate u, bool demoAiAvailable, bool privateAiAvailable)
    {
        s.Context.RequireWritable(companyId, Permission.CompanySettings);
        if (u.ReconAmountTolerance is < 0 or > 1) throw AppException.Invalid("TOLERANCE_INVALID", "Tolerancja kwoty musi mieścić się w 0–1,00.");
        if (u.KsefWriteEnvironment is not ("DEMO" or "TEST" or "PROD")) throw AppException.Invalid("ENV_INVALID", "Nieznane środowisko KSeF.");
        if (!CurrencyCode.TryParse(u.DefaultCurrency, out _)) throw AppException.Invalid("CURRENCY_INVALID", "Nieprawidłowa waluta.");
        var isDemo = await s.ExecuteScalarAsync<bool>("SELECT is_demo FROM app.companies WHERE id = @companyId", new { companyId });
        if (isDemo && u.KsefWriteEnvironment != "DEMO") throw AppException.Invalid("DEMO_COMPANY_DEMO_ONLY", "Firma DEMO może używać wyłącznie symulatora DEMO.");
        var aiMode = !u.AiEnabled ? "OFF" : isDemo && demoAiAvailable ? "MOCK_DEMO" : privateAiAvailable ? "PRIVATE" :
            throw AppException.Conflict("AI_UNAVAILABLE", "Prywatny model nie jest skonfigurowany — funkcje AI pozostają wyłączone.");
        var n = await s.ExecuteAsync("""
            UPDATE app.company_settings SET recon_amount_tolerance = @ReconAmountTolerance, recon_require_posted = @ReconRequirePosted,
              ksef_write_environment = @KsefWriteEnvironment, default_currency = @DefaultCurrency, ai_enabled = @AiEnabled, ai_mode = @aiMode,
              production_sends_enabled = CASE WHEN @KsefWriteEnvironment = 'PROD' THEN production_sends_enabled ELSE false END,
              updated_at = now(), updated_by = @user, version = version + 1
            WHERE company_id = @companyId AND version = @Version
            """, new { u.ReconAmountTolerance, u.ReconRequirePosted, u.KsefWriteEnvironment, u.DefaultCurrency, u.AiEnabled, aiMode, user = s.Context.UserId, companyId, u.Version });
        if (n == 0) throw AppException.Conflict("VERSION_CONFLICT", "Ustawienia zmieniły się w międzyczasie — odśwież i spróbuj ponownie.");
        await s.AuditAsync("company.settings_updated", "company", companyId.ToString(), companyId, new { u.KsefWriteEnvironment, aiMode, u.ReconRequirePosted });
    }

    /// <summary>Seller master data used on issued FA(3) invoices (address lines, optional bank account for payment terms).</summary>
    public async Task UpdateSellerAsync(DbSession s, Guid companyId, SellerProfileUpdate u)
    {
        s.Context.RequireWritable(companyId, Permission.CompanySettings);
        var l1 = (u.AddressLine1 ?? "").Trim();
        var l2 = string.IsNullOrWhiteSpace(u.AddressLine2) ? null : u.AddressLine2.Trim();
        if (l1.Length is < 3 or > 512 || l2 is { Length: > 512 }) throw AppException.Invalid("SELLER_ADDRESS_INVALID", "Adres sprzedawcy: linia 1 wymagana (3–512 znaków).");
        var acct = string.IsNullOrWhiteSpace(u.BankAccount) ? null : new string(u.BankAccount.Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();
        if (acct is not null && !BankAccountFormat.IsValid(acct)) throw AppException.Invalid("BANK_ACCOUNT_INVALID", "Nieprawidłowy numer rachunku (NRB lub IBAN, suma kontrolna).");
        var n = await s.ExecuteAsync("""
            UPDATE app.company_settings SET seller_address_line1 = @l1, seller_address_line2 = @l2, seller_bank_account = @acct,
              updated_at = now(), updated_by = @user, version = version + 1
            WHERE company_id = @companyId AND version = @Version
            """, new { l1, l2, acct, user = s.Context.UserId, companyId, u.Version });
        if (n == 0) throw AppException.Conflict("VERSION_CONFLICT", "Ustawienia zmieniły się w międzyczasie — odśwież i spróbuj ponownie.");
        await s.AuditAsync("company.seller_profile_updated", "company", companyId.ToString(), companyId, new { bankAccountSet = acct is not null });
    }

    public async Task SetKillSwitchAsync(DbSession s, Guid companyId, bool on, string? reason)
    {
        // Security admins and owners act office-wide; company managers on their company.
        if (!s.Context.HasOffice(Permission.OfficeSecurityManage)) s.Context.Require(companyId, Permission.CompanySettings);
        var n = await s.ExecuteAsync("UPDATE app.companies SET kill_switch = @on, kill_switch_reason = @reason, kill_switch_at = CASE WHEN @on THEN now() END WHERE tenant_id = app.tenant_id() AND id = @companyId",
            new { on, reason = OfficeService.Trim(reason, 300), companyId });
        if (n == 0) throw AppException.NotFound("Firma");
        var cancelled = on ? await s.ExecuteScalarAsync<int>("SELECT app.cancel_company_jobs(@companyId, 'KILL_SWITCH')", new { companyId }) : 0;
        await s.AuditAsync(on ? "security.company_kill_switch_on" : "security.company_kill_switch_off", "company", companyId.ToString(), companyId, new { cancelledJobs = cancelled });
    }

    public async Task ArchiveAsync(DbSession s, Guid companyId)
    {
        s.Context.RequireOffice(Permission.OfficeCompaniesManage);
        var n = await s.ExecuteAsync("UPDATE app.companies SET archived_at = now() WHERE tenant_id = app.tenant_id() AND id = @companyId AND archived_at IS NULL", new { companyId });
        if (n == 0) throw AppException.NotFound("Firma");
        await s.ExecuteScalarAsync<int>("SELECT app.cancel_company_jobs(@companyId, 'ARCHIVED')", new { companyId });
        await s.AuditAsync("company.archived", "company", companyId.ToString(), companyId);
    }
}

/// <summary>IBAN (ISO 13616 mod-97) and Polish NRB (26 digits, the same mod-97 check with the PL country code).</summary>
public static class BankAccountFormat
{
    public static bool IsValid(string account)
    {
        if (string.IsNullOrEmpty(account)) return false;
        string iban;
        if (account.Length == 26 && account.All(char.IsAsciiDigit)) iban = "PL" + account;
        else if (account.Length is >= 15 and <= 34 && char.IsAsciiLetterUpper(account[0]) && char.IsAsciiLetterUpper(account[1]) && account.All(char.IsAsciiLetterOrDigit)) iban = account;
        else return false;
        var rearranged = iban[4..] + iban[..4];
        var rem = 0;
        foreach (var ch in rearranged)
        {
            if (char.IsAsciiDigit(ch)) rem = (rem * 10 + (ch - '0')) % 97;
            else if (char.IsAsciiLetterUpper(ch)) { var v = ch - 'A' + 10; rem = (rem * 100 + v) % 97; }
            else return false;
        }
        return rem == 1;
    }
}
