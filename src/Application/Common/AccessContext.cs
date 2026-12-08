using InvoiceOS.Domain.Security;

namespace InvoiceOS.Application.Common;

public enum ActorKind
{
    User = 1,
    Worker = 2,
    System = 3,
    Webhook = 4,
}

/// <summary>
/// Verified scope of one unit of work. Built from fresh membership/grant data (never from client input) and applied to the
/// database as transaction-local settings that drive row-level security.
/// </summary>
public sealed record AccessContext
{
    public required Guid TenantId { get; init; }
    public Guid? UserId { get; init; }
    public required ActorKind Actor { get; init; }
    public OfficeRole? Role { get; init; }
    /// <summary>Company id → effective permissions (grant ∩ role ceiling).</summary>
    public IReadOnlyDictionary<Guid, Permission> Companies { get; init; } = new Dictionary<Guid, Permission>();
    /// <summary>Office-level permissions (members, companies, billing, security, audit).</summary>
    public Permission OfficePermissions { get; init; }
    public bool OfficeKillSwitch { get; init; }
    public IReadOnlySet<Guid> KilledCompanies { get; init; } = new HashSet<Guid>();

    public bool OfficeScope => OfficePermissions != Permission.None;

    public IReadOnlyList<Guid> CompanyIds => Companies.Keys.OrderBy(x => x).ToList();

    public bool Has(Guid companyId, Permission permission) =>
        Companies.TryGetValue(companyId, out var p) && (p & permission) == permission;

    public bool HasOffice(Permission permission) => (OfficePermissions & permission) == permission;

    /// <summary>Throws unless the principal holds <paramref name="permission"/> on <paramref name="companyId"/>. Not-granted and
    /// non-existent companies produce the same error so existence is not disclosed; a visible company with a missing permission is a 403.</summary>
    public void Require(Guid companyId, Permission permission)
    {
        if (Has(companyId, permission)) return;
        if (Companies.ContainsKey(companyId))
            throw new AppException(AppErrorKind.Forbidden, "PERMISSION_DENIED", "Nie masz uprawnienia do tej operacji w tej firmie.");
        throw new AppException(AppErrorKind.NotFoundOrForbidden, "COMPANY_ACCESS_DENIED", "Brak dostępu do firmy lub operacji.");
    }

    public void RequireWritable(Guid companyId, Permission permission)
    {
        Require(companyId, permission);
        if (OfficeKillSwitch || KilledCompanies.Contains(companyId))
            throw new AppException(AppErrorKind.Conflict, "KILL_SWITCH_ACTIVE", "Operacje zapisu są wstrzymane wyłącznikiem awaryjnym.");
    }

    public void RequireOffice(Permission permission)
    {
        if (!HasOffice(permission)) throw new AppException(AppErrorKind.Forbidden, "OFFICE_PERMISSION_DENIED", "Brak uprawnień na poziomie biura.");
    }

    /// <summary>Narrowed context for a single company (worker jobs, company-scoped requests).</summary>
    public AccessContext ForCompany(Guid companyId) => this with
    {
        Companies = Companies.TryGetValue(companyId, out var p) ? new Dictionary<Guid, Permission> { [companyId] = p } : new Dictionary<Guid, Permission>(),
    };

    public static AccessContext System(Guid tenantId, Guid? companyId, ActorKind actor = ActorKind.System) => new()
    {
        TenantId = tenantId,
        Actor = actor,
        Companies = companyId is null ? new Dictionary<Guid, Permission>() : new Dictionary<Guid, Permission> { [companyId.Value] = RolePermissions.CompanyAll },
    };
}
