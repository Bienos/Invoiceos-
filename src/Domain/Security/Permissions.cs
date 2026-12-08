namespace InvoiceOS.Domain.Security;

/// <summary>Office-level roles. Company access is granted separately per company (deny by default).</summary>
public enum OfficeRole
{
    Owner = 1,          // manages office, members, plan; full company data access only via explicit company grants
    Accountant = 2,     // works on granted companies
    Reviewer = 3,       // read + review/approve on granted companies (second person for two-person approvals)
    ReadOnly = 4,       // read granted companies
    SecurityAdmin = 5,  // security settings, audit, kill switch; no document visibility by default
    BillingAdmin = 6,   // subscription/payment administration; no document visibility
}

[Flags]
public enum Permission : long
{
    None = 0,
    DocumentsRead = 1 << 0,
    DocumentsImport = 1 << 1,
    DocumentsExport = 1 << 2,
    FindingsReview = 1 << 3,
    ReconciliationRun = 1 << 4,
    RulesEdit = 1 << 5,
    RulesApprove = 1 << 6,
    PostingsApprove = 1 << 7,
    InvoicesEdit = 1 << 8,
    InvoicesApprove = 1 << 9,
    ConnectionsManage = 1 << 10,
    CompanySettings = 1 << 11,
    BankImport = 1 << 12,
    AiUse = 1 << 13,
    // office-level
    OfficeMembersManage = 1 << 20,
    OfficeCompaniesManage = 1 << 21,
    OfficeBillingManage = 1 << 22,
    OfficeSecurityManage = 1 << 23,
    OfficeAuditRead = 1 << 24,
}

public static class RolePermissions
{
    public const Permission CompanyAll = Permission.DocumentsRead | Permission.DocumentsImport | Permission.DocumentsExport | Permission.FindingsReview |
        Permission.ReconciliationRun | Permission.RulesEdit | Permission.RulesApprove | Permission.PostingsApprove | Permission.InvoicesEdit |
        Permission.InvoicesApprove | Permission.ConnectionsManage | Permission.CompanySettings | Permission.BankImport | Permission.AiUse;

    /// <summary>Office-level permissions by role (do not grant company data access).</summary>
    public static Permission Office(OfficeRole role) => role switch
    {
        OfficeRole.Owner => Permission.OfficeMembersManage | Permission.OfficeCompaniesManage | Permission.OfficeBillingManage | Permission.OfficeSecurityManage | Permission.OfficeAuditRead,
        OfficeRole.SecurityAdmin => Permission.OfficeSecurityManage | Permission.OfficeAuditRead,
        OfficeRole.BillingAdmin => Permission.OfficeBillingManage,
        _ => Permission.None,
    };

    /// <summary>Maximum company permissions a role may hold through a company grant. The grant itself may narrow further.</summary>
    public static Permission CompanyCeiling(OfficeRole role) => role switch
    {
        OfficeRole.Owner => CompanyAll,
        OfficeRole.Accountant => CompanyAll & ~Permission.ConnectionsManage,
        OfficeRole.Reviewer => Permission.DocumentsRead | Permission.DocumentsExport | Permission.FindingsReview | Permission.RulesApprove | Permission.PostingsApprove | Permission.InvoicesApprove,
        OfficeRole.ReadOnly => Permission.DocumentsRead,
        _ => Permission.None, // SecurityAdmin and BillingAdmin: no document visibility by default
    };
}
