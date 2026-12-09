using System.Globalization;
using System.Text;
using System.Text.Json;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Imports;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Billing;

// ------------------------------------------------------------------------------------------------ master data

public sealed record CustomerDto(Guid Id, string Name, string? Nip, string CountryCode, string AddressLine1, string? AddressLine2, string? Email, string? ExternalRef,
    bool Active, int Version);
public sealed record CustomerInput(string Name, string? Nip, string CountryCode, string AddressLine1, string? AddressLine2, string? Email, string? ExternalRef);

public sealed record CatalogItemDto(Guid Id, string? Sku, string Name, string Unit, decimal UnitNetPrice, string VatRateCode, bool Active, int Version);
public sealed record CatalogItemInput(string? Sku, string Name, string Unit, decimal UnitNetPrice, string VatRateCode);

public sealed record SeriesDto(Guid Id, string Name, string Pattern, string ResetPolicy, string Kind, bool Active, string? Preview);
public sealed record SeriesInput(string Name, string Pattern, string ResetPolicy, string Kind);

public sealed class BillingMasterDataService
{
    public async Task<IReadOnlyList<CustomerDto>> CustomersAsync(DbSession s, Guid companyId, string? search)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim()[..Math.Min(search.Trim().Length, 100)];
        return (await s.QueryAsync<CustomerDto>("""
            SELECT id, name, nip, country_code, address_line1, address_line2, email, external_ref, active, version FROM app.customers
            WHERE company_id = @companyId AND (@q::text IS NULL OR lower(name) LIKE '%' || lower(@q) || '%' OR nip LIKE @q || '%')
            ORDER BY active DESC, lower(name) LIMIT 500
            """, new { companyId, q })).ToList();
    }

    public async Task<Guid> CreateCustomerAsync(DbSession s, Guid companyId, CustomerInput c)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        Validate(c);
        var id = Guid.CreateVersion7();
        try
        {
            await s.ExecuteAsync("""
                INSERT INTO app.customers (tenant_id, company_id, id, name, nip, country_code, address_line1, address_line2, email, external_ref)
                VALUES (app.tenant_id(), @companyId, @id, @Name, @Nip, @CountryCode, @AddressLine1, @AddressLine2, @Email, @ExternalRef)
                """, new { companyId, id, c.Name, Nip = Nip.Normalize(c.Nip), c.CountryCode, c.AddressLine1, c.AddressLine2, c.Email, c.ExternalRef });
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
        {
            throw AppException.Conflict("EXTERNAL_REF_TAKEN", "Kontrahent o tym identyfikatorze zewnętrznym już istnieje.");
        }
        await s.AuditAsync("customer.created", "customer", id.ToString(), companyId);
        return id;
    }

    public async Task UpdateCustomerAsync(DbSession s, Guid companyId, Guid id, CustomerInput c, int version, bool active)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        Validate(c);
        var n = await s.ExecuteAsync("""
            UPDATE app.customers SET name = @Name, nip = @Nip, country_code = @CountryCode, address_line1 = @AddressLine1, address_line2 = @AddressLine2,
              email = @Email, external_ref = @ExternalRef, active = @active, updated_at = now(), version = version + 1
            WHERE company_id = @companyId AND id = @id AND version = @version
            """, new { companyId, id, version, active, c.Name, Nip = Nip.Normalize(c.Nip), c.CountryCode, c.AddressLine1, c.AddressLine2, c.Email, c.ExternalRef });
        if (n == 0) throw AppException.Conflict("VERSION_CONFLICT", "Dane kontrahenta zmieniły się w międzyczasie.");
        await s.AuditAsync("customer.updated", "customer", id.ToString(), companyId);
    }

    private static void Validate(CustomerInput c)
    {
        var issues = new List<ValidationIssue>();
        if (string.IsNullOrWhiteSpace(c.Name) || c.Name.Length > 512) issues.Add(new("NAME_INVALID", "name", "Nazwa: 1–512 znaków."));
        if (c.Nip is { Length: > 0 } && Nip.Normalize(c.Nip) is null) issues.Add(new("NIP_INVALID", "nip", "Nieprawidłowy NIP (suma kontrolna)."));
        if (c.CountryCode is not { Length: 2 } || !c.CountryCode.All(char.IsAsciiLetterUpper)) issues.Add(new("COUNTRY_INVALID", "countryCode", "Kod kraju ISO (2 litery)."));
        if (string.IsNullOrWhiteSpace(c.AddressLine1) || c.AddressLine1.Length > 512) issues.Add(new("ADDRESS_INVALID", "addressLine1", "Adres: 1–512 znaków."));
        if (c.Email is { Length: > 320 }) issues.Add(new("EMAIL_INVALID", "email", "E-mail za długi."));
        if (issues.Count > 0) throw new AppException(AppErrorKind.Validation, "CUSTOMER_INVALID", "Popraw dane kontrahenta.", issues);
    }

    public async Task<IReadOnlyList<CatalogItemDto>> CatalogAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<CatalogItemDto>(
            "SELECT id, sku, name, unit, unit_net_price, vat_rate_code, active, version FROM app.catalog_items WHERE company_id = @companyId ORDER BY active DESC, lower(name) LIMIT 2000",
            new { companyId })).ToList();
    }

    public async Task<Guid> CreateCatalogItemAsync(DbSession s, Guid companyId, CatalogItemInput i)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        ValidateItem(i);
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.catalog_items (tenant_id, company_id, id, sku, name, unit, unit_net_price, vat_rate_code)
            VALUES (app.tenant_id(), @companyId, @id, @Sku, @Name, @Unit, @UnitNetPrice, @VatRateCode)
            """, new { companyId, id, i.Sku, i.Name, i.Unit, i.UnitNetPrice, i.VatRateCode });
        await s.AuditAsync("catalog.created", "catalog_item", id.ToString(), companyId);
        return id;
    }

    public async Task UpdateCatalogItemAsync(DbSession s, Guid companyId, Guid id, CatalogItemInput i, int version, bool active)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        ValidateItem(i);
        var n = await s.ExecuteAsync("""
            UPDATE app.catalog_items SET sku = @Sku, name = @Name, unit = @Unit, unit_net_price = @UnitNetPrice, vat_rate_code = @VatRateCode, active = @active,
              version = version + 1 WHERE company_id = @companyId AND id = @id AND version = @version
            """, new { companyId, id, version, active, i.Sku, i.Name, i.Unit, i.UnitNetPrice, i.VatRateCode });
        if (n == 0) throw AppException.Conflict("VERSION_CONFLICT", "Pozycja zmieniła się w międzyczasie.");
    }

    private static void ValidateItem(CatalogItemInput i)
    {
        if (string.IsNullOrWhiteSpace(i.Name) || i.Name.Length > 512) throw AppException.Invalid("NAME_INVALID", "Nazwa: 1–512 znaków.");
        if (string.IsNullOrWhiteSpace(i.Unit) || i.Unit.Length > 20) throw AppException.Invalid("UNIT_INVALID", "Jednostka: 1–20 znaków.");
        if (i.UnitNetPrice < 0 || decimal.Round(i.UnitNetPrice, 8) != i.UnitNetPrice) throw AppException.Invalid("PRICE_INVALID", "Cena netto ≥ 0, maks. 8 miejsc po przecinku.");
        if (!TaxRuleSet.Current.Rates.TryGetValue(i.VatRateCode, out var rate) || !rate.SupportedForIssuance)
            throw AppException.Invalid("VAT_RATE_UNSUPPORTED", "Ta stawka VAT nie jest obsługiwana przy wystawianiu.");
    }

    public async Task<IReadOnlyList<SeriesDto>> SeriesAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var rows = await s.QueryAsync<SeriesDto>(
            "SELECT id, name, pattern, reset_policy, kind, active, NULL::text AS preview FROM app.number_series WHERE company_id = @companyId ORDER BY name", new { companyId });
        return rows.Select(r => r with { Preview = SafePreview(r.Pattern, r.ResetPolicy) }).ToList();
    }

    private static string? SafePreview(string pattern, string reset)
    {
        try { return new NumberSeriesFormat(pattern, Enum.Parse<SeriesReset>(reset)).Format(1, DateOnly.FromDateTime(DateTime.UtcNow)); }
        catch (DomainException) { return null; }
    }

    public async Task<Guid> CreateSeriesAsync(DbSession s, Guid companyId, SeriesInput i)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        if (i.ResetPolicy is not ("Never" or "Yearly" or "Monthly")) throw AppException.Invalid("RESET_INVALID", "Reset: Never, Yearly lub Monthly.");
        if (i.Kind is not ("Vat" or "Correction")) throw AppException.Invalid("KIND_INVALID", "Rodzaj: Vat lub Correction.");
        try { new NumberSeriesFormat(i.Pattern, Enum.Parse<SeriesReset>(i.ResetPolicy)).Validate(); }
        catch (DomainException ex) { throw AppException.Invalid(ex.Code, "Nieprawidłowy wzorzec numeracji: " + ex.Message); }
        var id = Guid.CreateVersion7();
        try
        {
            await s.ExecuteAsync("""
                INSERT INTO app.number_series (tenant_id, company_id, id, name, pattern, reset_policy, kind) VALUES (app.tenant_id(), @companyId, @id, @Name, @Pattern, @ResetPolicy, @Kind)
                """, new { companyId, id, i.Name, i.Pattern, i.ResetPolicy, i.Kind });
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
        {
            throw AppException.Conflict("SERIES_NAME_TAKEN", "Seria o tej nazwie już istnieje.");
        }
        await s.AuditAsync("series.created", "number_series", id.ToString(), companyId);
        await Organization.OfficeService.MarkStepAsync(s, "billing_series");
        return id;
    }

    public async Task SetSeriesActiveAsync(DbSession s, Guid companyId, Guid id, bool active)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        await s.ExecuteAsync("UPDATE app.number_series SET active = @active WHERE company_id = @companyId AND id = @id", new { companyId, id, active });
    }
}

// ------------------------------------------------------------------------------------------------ invoices

public sealed record InvoiceInput(
    Guid SeriesId,
    Guid CustomerId,
    DateOnly IssueDate,
    DateOnly SaleDate,
    string Currency,
    IReadOnlyList<InvoiceLineInput> Lines,
    DateOnly? PaymentDueDate = null,
    string? BankAccount = null,
    string? ExemptionBasis = null,
    string IssuanceMode = "Online",
    string? IssuePlace = null,
    bool? Annex15Declared = null);

public sealed record CorrectionInput(Guid OriginalInvoiceId, Guid SeriesId, DateOnly IssueDate, string Reason, int CorrectionType, IReadOnlyList<InvoiceLineInput> LinesAfter);

/// <summary>Fully resolved content of one invoice version: everything that goes into the FA(3) XML, snapshot at validation time.</summary>
public sealed record InvoiceContent(
    string Kind,
    InvoiceInput Input,
    string? Number,
    Party? Seller,
    Party? Buyer,
    IReadOnlyList<InvoiceLineInput> LinesBefore,
    CorrectionReference? Correction,
    Guid? CorrectionOf);

public sealed record InvoiceListItem(Guid Id, string Kind, string Status, string? Number, string? CustomerName, DateOnly? IssueDate, string Currency, decimal? GrossTotal,
    string IssuanceMode, DateOnly? OfflineDeadline, string? KsefNumber, string? KsefEnvironment, string Source, DateTimeOffset UpdatedAt, int RowVersion);

public sealed record InvoiceVersionDto(int Version, string Draft, string? Totals, Guid? XmlObjectId, string? XmlSha256, bool? SchemaValid, string ValidationIssues,
    string? TaxRuleVersion, Guid CreatedBy, DateTimeOffset CreatedAt);
public sealed record InvoiceApprovalDto(Guid Id, int Version, string XmlSha256, Guid ApprovedBy, DateTimeOffset ApprovedAt, DateTimeOffset? InvalidatedAt, string? InvalidationReason);
public sealed record SubmissionAttemptDto(Guid Id, int AttemptNo, int Version, string State, string? ElementReference, string? KsefNumber, int? StatusCode,
    string? StatusDescription, bool OutcomeKnown, string? ReconciliationNote, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);
public sealed record InvoiceDetail(InvoiceListItem Invoice, int CurrentVersion, IReadOnlyList<InvoiceVersionDto> Versions, InvoiceApprovalDto? Approval,
    IReadOnlyList<SubmissionAttemptDto> Attempts, Guid? CorrectionOfInvoiceId, Guid? UpoObjectId, string? OfflineBasis, string? VerificationUrl, string? VerificationNote);

public sealed record ValidationResult(bool Valid, IReadOnlyList<ValidationIssue> Issues, string? XmlSha256, int Version);

public sealed record SubmitPayload(Guid InvoiceId, int Version, string XmlSha256, bool Offline);

public static class InvoiceStatus
{
    public const string Draft = "Draft", Validated = "Validated", Approved = "Approved", Queued = "Queued", Submitting = "Submitting", SubmittedUnknown = "SubmittedUnknown",
        Submitted = "Submitted", Accepted = "Accepted", Rejected = "Rejected", Failed = "Failed", Cancelled = "Cancelled", OfflineIssued = "OfflineIssued";
    public static bool Editable(string s) => s is Draft or Validated or Approved or Rejected or Failed;
}

/// <summary>KOD I (invoice verification link) in the format of the official MF client (KSeF.Client v2.11.0, VerificationLinkService:
/// {qrBase}/invoice/{nip}/{dd-MM-yyyy}/{base64url(SHA-256 of the XML)}; hosts from KsefQREnvironmentsUris). Synthetic DEMO data never gets a
/// link to an MF host.</summary>
public static class VerificationLinks
{
    public const string TestHost = "https://qr-test.ksef.mf.gov.pl";
    public const string ProdHost = "https://qr.ksef.mf.gov.pl";

    public static string? InvoiceUrl(string environment, string sellerNip, DateOnly issueDate, byte[] xmlSha256) => environment switch
    {
        "TEST" => Build(TestHost, sellerNip, issueDate, xmlSha256),
        "PROD" => Build(ProdHost, sellerNip, issueDate, xmlSha256),
        _ => null,
    };

    public static string Build(string host, string sellerNip, DateOnly issueDate, byte[] xmlSha256) =>
        $"{host}/invoice/{sellerNip}/{issueDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)}/{Base64Url(xmlSha256)}";

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class InvoiceService(ObjectStorage storage, SubscriptionService subscriptions, TimeProvider time)
{
    public const string SubmitJobKind = "ksef.submit";

    private const string ListColumns = """
        i.id, i.kind, i.status, i.number, c.name AS customer_name, i.issue_date, i.currency, i.gross_total, i.issuance_mode, i.offline_deadline, i.ksef_number,
        i.ksef_environment, i.source, i.updated_at, i.row_version
        """;

    public async Task<Page<InvoiceListItem>> ListAsync(DbSession s, Guid companyId, string? status, string? search, string? cursor, int? size)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var n = Paging.Size(size);
        var cur = Paging.Decode(cursor);
        DateTimeOffset? curAt = cur is { Length: 2 } ? DateTimeOffset.Parse(cur[0], CultureInfo.InvariantCulture) : null;
        Guid? curId = cur is { Length: 2 } ? Guid.Parse(cur[1]) : null;
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = (await s.QueryAsync<InvoiceListItem>($"""
            SELECT {ListColumns}
            FROM app.invoices i LEFT JOIN app.customers c ON c.tenant_id = i.tenant_id AND c.company_id = i.company_id AND c.id = i.customer_id
            WHERE i.tenant_id = app.tenant_id() AND i.company_id = @companyId AND (@status::text IS NULL OR i.status = @status)
              AND (@q::text IS NULL OR i.number ILIKE @q || '%' OR lower(c.name) LIKE '%' || lower(@q) || '%' OR i.ksef_number LIKE upper(@q) || '%')
              AND (@curId::uuid IS NULL OR (i.created_at, i.id) < (@curAt, @curId))
            ORDER BY i.created_at DESC, i.id DESC LIMIT @limit
            """, new { companyId, status, q, curAt, curId, limit = n + 1 })).ToList();
        string? next = null;
        if (rows.Count > n)
        {
            rows = rows.Take(n).ToList();
            var lastCreated = await s.QuerySingleAsync<DateTimeOffset>("SELECT created_at FROM app.invoices WHERE company_id = @companyId AND id = @id", new { companyId, id = rows[^1].Id });
            next = Paging.Encode(lastCreated.ToString("O", CultureInfo.InvariantCulture), rows[^1].Id.ToString());
        }
        return new Page<InvoiceListItem>(rows, next);
    }

    public async Task<InvoiceDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var item = await s.QuerySingleOrDefaultAsync<InvoiceListItem>($"""
            SELECT {ListColumns} FROM app.invoices i LEFT JOIN app.customers c ON c.tenant_id = i.tenant_id AND c.company_id = i.company_id AND c.id = i.customer_id
            WHERE i.company_id = @companyId AND i.id = @id
            """, new { companyId, id }) ?? throw AppException.NotFound("Faktura");
        var meta = await s.QuerySingleAsync<(int Current, Guid? CorrectionOf, Guid? Upo, string? OfflineBasis)>(
            "SELECT current_version, correction_of_invoice_id, upo_object_id, offline_basis FROM app.invoices WHERE company_id = @companyId AND id = @id", new { companyId, id });
        var versions = (await s.QueryAsync<InvoiceVersionDto>("""
            SELECT version, draft::text AS draft, totals::text AS totals, xml_object_id, xml_sha256, schema_valid, validation_issues::text AS validation_issues,
                   tax_rule_version, created_by, created_at
            FROM app.invoice_versions WHERE company_id = @companyId AND invoice_id = @id ORDER BY version DESC
            """, new { companyId, id })).ToList();
        var approval = await s.QuerySingleOrDefaultAsync<InvoiceApprovalDto>("""
            SELECT id, version, xml_sha256, approved_by, approved_at, invalidated_at, invalidation_reason FROM app.invoice_approvals
            WHERE company_id = @companyId AND invoice_id = @id ORDER BY approved_at DESC LIMIT 1
            """, new { companyId, id });
        var attempts = (await s.QueryAsync<SubmissionAttemptDto>("""
            SELECT id, attempt_no, version, state, element_reference, ksef_number, status_code, status_description, outcome_known, reconciliation_note, started_at, finished_at
            FROM app.submission_attempts WHERE company_id = @companyId AND invoice_id = @id ORDER BY attempt_no DESC
            """, new { companyId, id })).ToList();

        string? url = null, note = null;
        var current = versions.FirstOrDefault(v => v.XmlSha256 is not null);
        if (current is not null && item.IssueDate is { } issued && item.Status is InvoiceStatus.Accepted or InvoiceStatus.OfflineIssued or InvoiceStatus.Submitted)
        {
            var nip = await s.QuerySingleAsync<string>("SELECT nip FROM app.companies WHERE id = @companyId", new { companyId });
            var env = item.KsefEnvironment ?? await s.QuerySingleAsync<string>("SELECT ksef_write_environment FROM app.company_settings WHERE company_id = @companyId", new { companyId });
            url = VerificationLinks.InvoiceUrl(env, nip, issued, Convert.FromHexString(current.XmlSha256!));
            note = url is null ? "DEMO: dane syntetyczne — kod weryfikacyjny KSeF nie jest generowany." :
                item.Status == InvoiceStatus.OfflineIssued ? "Faktura offline wymaga dodatkowo KODU II (certyfikat KSeF typu Offline) — niedostępny bez certyfikatu." : null;
        }
        return new InvoiceDetail(item, meta.Current, versions, approval, attempts, meta.CorrectionOf, meta.Upo, meta.OfflineBasis, url, note);
    }

    public async Task<Guid> CreateDraftAsync(DbSession s, Guid companyId, InvoiceInput input, string source = "MANUAL", string? sourceKey = null)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        await CheckRefsAsync(s, companyId, input, "Vat");
        var id = Guid.CreateVersion7();
        var content = new InvoiceContent("Vat", Normalize(input), null, null, null, [], null, null);
        var inserted = await s.ExecuteAsync("""
            INSERT INTO app.invoices (tenant_id, company_id, id, kind, series_id, customer_id, issue_date, currency, issuance_mode, source, source_key, created_by)
            VALUES (app.tenant_id(), @companyId, @id, 'Vat', @series, @customer, @issue, @cur, @mode, @source, @sourceKey, @by)
            ON CONFLICT (tenant_id, company_id, source, source_key) WHERE source_key IS NOT NULL DO NOTHING
            """, new { companyId, id, series = input.SeriesId, customer = input.CustomerId, issue = input.IssueDate, cur = input.Currency, mode = input.IssuanceMode, source, sourceKey,
            by = s.Context.UserId ?? Guid.Empty });
        if (inserted == 0) throw AppException.Conflict("DUPLICATE_SOURCE", "Faktura z tego źródła już istnieje.");
        await InsertVersionAsync(s, companyId, id, 1, content, null);
        await s.AuditAsync("invoice.draft_created", "invoice", id.ToString(), companyId, new { source });
        return id;
    }

    public async Task<Guid> CreateCorrectionAsync(DbSession s, Guid companyId, CorrectionInput c)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        var orig = await s.QuerySingleOrDefaultAsync<(string Status, string? Number, DateOnly? IssueDate, string? Ksef, int Version, Guid? CustomerId, string Currency)?>("""
            SELECT status, number, issue_date, ksef_number, current_version, customer_id, currency FROM app.invoices WHERE company_id = @companyId AND id = @id
            """, new { companyId, id = c.OriginalInvoiceId }) ?? throw AppException.NotFound("Faktura korygowana");
        if (orig.Status != InvoiceStatus.Accepted || orig.Ksef is null)
            throw AppException.Invalid("ORIGINAL_NOT_ACCEPTED", "Korygować można tylko fakturę przyjętą w KSeF (z numerem KSeF).");
        if (c.CorrectionType is < 1 or > 3) throw AppException.Invalid("CORRECTION_TYPE_INVALID", "Typ skutku korekty: 1, 2 lub 3.");
        if (string.IsNullOrWhiteSpace(c.Reason) || c.Reason.Length > 256) throw AppException.Invalid("REASON_REQUIRED", "Podaj przyczynę korekty (do 256 znaków).");
        var origContent = await ContentAsync(s, companyId, c.OriginalInvoiceId, orig.Version);
        var input = origContent.Input with { SeriesId = c.SeriesId, IssueDate = c.IssueDate, SaleDate = origContent.Input.SaleDate, Lines = c.LinesAfter, IssuanceMode = "Online" };
        await CheckRefsAsync(s, companyId, input, "Correction");
        var correction = new CorrectionReference(orig.IssueDate!.Value, orig.Number!, orig.Ksef, c.Reason.Trim(), c.CorrectionType);
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.invoices (tenant_id, company_id, id, kind, series_id, customer_id, issue_date, currency, correction_of_invoice_id, created_by)
            VALUES (app.tenant_id(), @companyId, @id, 'Correction', @series, @customer, @issue, @cur, @orig, app.user_id())
            """, new { companyId, id, series = c.SeriesId, customer = orig.CustomerId, issue = c.IssueDate, cur = orig.Currency, orig = c.OriginalInvoiceId });
        await InsertVersionAsync(s, companyId, id, 1, new InvoiceContent("Correction", input, null, null, null, origContent.Input.Lines, correction, c.OriginalInvoiceId), null);
        await s.AuditAsync("invoice.correction_created", "invoice", id.ToString(), companyId, new { original = c.OriginalInvoiceId });
        return id;
    }

    /// <summary>Every edit creates a new immutable version and invalidates any approval. The assigned number (if any) is kept.</summary>
    public async Task<int> UpdateDraftAsync(DbSession s, Guid companyId, Guid id, InvoiceInput input, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (!InvoiceStatus.Editable(inv.Status)) throw AppException.Conflict("NOT_EDITABLE", "Faktury w tym stanie nie można edytować.");
        var current = await ContentAsync(s, companyId, id, inv.Version);
        await CheckRefsAsync(s, companyId, input, current.Kind);
        if (current.Number is not null && current.Input.SeriesId != input.SeriesId)
            throw AppException.Invalid("SERIES_LOCKED", "Numer został już nadany — nie można zmienić serii.");
        var content = current with { Input = Normalize(input), Seller = null, Buyer = null };
        var next = inv.Version + 1;
        await InsertVersionAsync(s, companyId, id, next, content, null);
        await InvalidateApprovalAsync(s, companyId, id, "EDITED");
        await s.ExecuteAsync("""
            UPDATE app.invoices SET current_version = @next, status = 'Draft', customer_id = @customer, issue_date = @issue, currency = @cur, issuance_mode = @mode,
              gross_total = NULL, updated_at = now(), row_version = row_version + 1
            WHERE company_id = @companyId AND id = @id
            """, new { companyId, id, next, customer = input.CustomerId, issue = input.IssueDate, cur = input.Currency, mode = input.IssuanceMode });
        await s.AuditAsync("invoice.edited", "invoice", id.ToString(), companyId, new { version = next });
        return next;
    }

    /// <summary>Assigns the number (atomic counter in this transaction), resolves seller/buyer snapshots, computes totals with the versioned tax
    /// rules and builds the FA(3) XML validated against the official XSD. Any issue rolls the whole transaction back (no number gap).</summary>
    public async Task<ValidationResult> ValidateAsync(DbSession s, Guid companyId, Guid id, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (inv.Status is not (InvoiceStatus.Draft or InvoiceStatus.Rejected or InvoiceStatus.Failed))
            throw AppException.Conflict("NOT_DRAFT", "Walidować można tylko wersję roboczą.");
        var content = await ContentAsync(s, companyId, id, inv.Version);
        var seller = await SellerAsync(s, companyId);
        var buyer = await BuyerAsync(s, companyId, content.Input.CustomerId);
        var number = content.Number ?? await NextNumberAsync(s, companyId, content.Input.SeriesId, content.Input.IssueDate, content.Kind);
        var resolved = content with { Number = number, Seller = seller, Buyer = buyer };
        var draft = ToDomain(resolved);

        BuiltInvoice built;
        try
        {
            built = Fa3Builder.Build(draft, time.GetUtcNow());
        }
        catch (InvoiceValidationException ex)
        {
            throw new AppException(AppErrorKind.Validation, "INVOICE_INVALID", "Faktura zawiera błędy — popraw je przed zatwierdzeniem.", ex.Issues);
        }
        catch (DomainException ex)
        {
            throw new AppException(AppErrorKind.Validation, ex.Code, ex.Message, [new ValidationIssue(ex.Code, null, ex.Message)]);
        }
        if (!built.SchemaValid)
            throw new AppException(AppErrorKind.Validation, "XSD_INVALID", "Wygenerowany XML nie przechodzi walidacji schematu FA(3).", built.SchemaIssues);

        var obj = await storage.PutBytesAsync(s, companyId, "INVOICE_XML", "application/xml", built.Xml);
        var next = inv.Version + 1;
        await InsertVersionAsync(s, companyId, id, next, resolved, (obj.Id, built.Sha256Hex, built.Totals, built.SchemaIssues));
        await s.ExecuteAsync("""
            UPDATE app.invoices SET current_version = @next, status = 'Validated', number = @number, gross_total = @gross, updated_at = now(), row_version = row_version + 1
            WHERE company_id = @companyId AND id = @id
            """, new { companyId, id, next, number, gross = built.Totals.Gross });
        await s.AuditAsync("invoice.validated", "invoice", id.ToString(), companyId, new { version = next, sha = built.Sha256Hex });
        return new ValidationResult(true, built.SchemaIssues, built.Sha256Hex, next);
    }

    /// <summary>Approval binds to the exact version and XML hash the approver saw. Any later change invalidates it.</summary>
    public async Task ApproveAsync(DbSession s, Guid companyId, Guid id, string xmlSha256, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesApprove);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (inv.Status != InvoiceStatus.Validated) throw AppException.Conflict("NOT_VALIDATED", "Zatwierdzić można tylko zwalidowaną fakturę.");
        var sha = await s.QuerySingleAsync<string?>("SELECT xml_sha256 FROM app.invoice_versions WHERE company_id = @companyId AND invoice_id = @id AND version = @v",
            new { companyId, id, v = inv.Version });
        if (sha is null || !string.Equals(sha, xmlSha256, StringComparison.Ordinal))
            throw AppException.Conflict("HASH_MISMATCH", "Treść faktury różni się od zatwierdzanej. Odśwież i sprawdź ponownie.");
        await InvalidateApprovalAsync(s, companyId, id, "SUPERSEDED");
        await s.ExecuteAsync("""
            INSERT INTO app.invoice_approvals (tenant_id, company_id, invoice_id, version, xml_sha256, approved_by) VALUES (app.tenant_id(), @companyId, @id, @v, @sha, app.user_id())
            """, new { companyId, id, v = inv.Version, sha });
        await s.ExecuteAsync("UPDATE app.invoices SET status = 'Approved', updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id", new { companyId, id });
        await s.AuditAsync("invoice.approved", "invoice", id.ToString(), companyId, new { version = inv.Version, sha });
    }

    /// <summary>Queues the approved version for the write gateway. Requires an active write connection for the company's configured
    /// environment; production additionally requires the two-person grant and the release flag (checked again by the gateway).</summary>
    public async Task<Guid> SubmitAsync(DbSession s, Guid companyId, Guid id, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesApprove);
        await subscriptions.RequireAsync(s, Capability.BillingIssue);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (inv.Status is not (InvoiceStatus.Approved or InvoiceStatus.OfflineIssued)) throw AppException.Conflict("NOT_APPROVED", "Wysłać można tylko zatwierdzoną fakturę.");
        var appr = await s.QuerySingleOrDefaultAsync<(int Version, string Sha)?>(
            "SELECT version, xml_sha256 FROM app.invoice_approvals WHERE company_id = @companyId AND invoice_id = @id AND invalidated_at IS NULL", new { companyId, id })
            ?? throw AppException.Conflict("APPROVAL_MISSING", "Brak ważnego zatwierdzenia.");
        if (appr.Version != inv.Version) throw AppException.Conflict("APPROVAL_STALE", "Zatwierdzenie dotyczy innej wersji.");
        var conn = await WriteConnectionAsync(s, companyId);
        var job = await s.EnqueueAsync(new JobRequest(SubmitJobKind, $"submit:{id:N}:{inv.Version}:{appr.Sha}", companyId,
            new SubmitPayload(id, inv.Version, appr.Sha, inv.Status == InvoiceStatus.OfflineIssued), Priority: 10, MaxAttempts: 1,
            RequestedBy: s.Context.UserId, ConnectionId: conn.Id, ConnectionEpoch: conn.Epoch));
        if (inv.Status == InvoiceStatus.Approved)
            await s.ExecuteAsync("UPDATE app.invoices SET status = 'Queued', ksef_environment = @env, updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id",
                new { companyId, id, env = conn.Environment });
        else
            await s.ExecuteAsync("UPDATE app.invoices SET ksef_environment = @env, updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id",
                new { companyId, id, env = conn.Environment });
        await s.AuditAsync("invoice.submit_queued", "invoice", id.ToString(), companyId, new { job = job.JobId, env = conn.Environment });
        return job.JobId;
    }

    /// <summary>Offline issuance (offline24 / announced unavailability / emergency): the invoice is issued now and must be sent to KSeF by the
    /// computed deadline. Deadline rules: OFFLINE-DEADLINES-2026.1 (requires legal verification before live use).</summary>
    public async Task IssueOfflineAsync(DbSession s, Guid companyId, Guid id, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesApprove);
        await subscriptions.RequireAsync(s, Capability.BillingIssue);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (inv.Status != InvoiceStatus.Approved) throw AppException.Conflict("NOT_APPROVED", "Wystawić offline można tylko zatwierdzoną fakturę.");
        var row = await s.QuerySingleAsync<(string Mode, DateOnly IssueDate)>("SELECT issuance_mode, issue_date FROM app.invoices WHERE company_id = @companyId AND id = @id", new { companyId, id });
        var mode = Enum.Parse<IssuanceMode>(row.Mode);
        if (mode == IssuanceMode.Online) throw AppException.Invalid("MODE_ONLINE", "Faktura ma tryb online — użyj wysyłki do KSeF.");
        var conn = await WriteConnectionAsync(s, companyId);
        var decls = (await s.QueryAsync<(Guid Id, string Mode, DateOnly Start, DateOnly? End, string Ref, bool Total)>(
            "SELECT id, mode, start_date, end_date, official_reference, total_failure FROM app.outage_declarations WHERE environment = @env AND status = 'ACTIVE'", new { env = conn.Environment }))
            .Select(d => new OutageDeclaration(d.Id, Enum.Parse<IssuanceMode>(d.Mode), d.Start, d.End, d.Ref, d.Total)).ToList();
        OfflineDeadline deadline;
        try { deadline = OfflineDeadlineCalculator.Compute(mode, row.IssueDate, decls, PolishBusinessCalendar.Instance); }
        catch (DomainException ex) { throw AppException.Invalid(ex.Code, "Brak ogłoszonej niedostępności/awarii KSeF obejmującej datę wystawienia."); }
        var decl = mode == IssuanceMode.Offline24 ? null : decls.Where(d => d.Mode == mode && d.StartDate <= row.IssueDate).OrderByDescending(d => d.StartDate).FirstOrDefault()?.Id;
        await s.ExecuteAsync("""
            UPDATE app.invoices SET status = 'OfflineIssued', offline_deadline = @deadline, offline_basis = @basis, outage_declaration_id = @decl, ksef_environment = @env,
              updated_at = now(), row_version = row_version + 1
            WHERE company_id = @companyId AND id = @id
            """, new { companyId, id, deadline = deadline.Deadline, basis = deadline.Basis + "|" + OfflineDeadlineCalculator.RuleVersion, decl, env = conn.Environment });
        await s.AuditAsync("invoice.issued_offline", "invoice", id.ToString(), companyId, new { mode = row.Mode, deadline = deadline.Deadline, basis = deadline.Basis });
    }

    public async Task CancelAsync(DbSession s, Guid companyId, Guid id, int rowVersion, string reason)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        if (inv.Status is not (InvoiceStatus.Draft or InvoiceStatus.Validated or InvoiceStatus.Approved or InvoiceStatus.Rejected or InvoiceStatus.Failed))
            throw AppException.Conflict("NOT_CANCELLABLE", "Faktury wysłanej do KSeF nie można anulować — wystaw korektę.");
        var attempted = await s.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM app.submission_attempts WHERE company_id = @companyId AND invoice_id = @id AND state <> 'Rejected' AND state <> 'ProvedAbsent')",
            new { companyId, id });
        if (attempted) throw AppException.Conflict("NOT_CANCELLABLE", "Istnieje próba wysyłki bez potwierdzonego odrzucenia — anulowanie zablokowane.");
        await InvalidateApprovalAsync(s, companyId, id, "CANCELLED");
        await s.ExecuteAsync("UPDATE app.invoices SET status = 'Cancelled', updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id", new { companyId, id });
        await s.AuditAsync("invoice.cancelled", "invoice", id.ToString(), companyId, new { reason = ApprovalReason(reason) });
    }

    public async Task<(StoredObject Meta, string FileName)> DownloadXmlAsync(DbSession s, Guid companyId, Guid id, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var row = await s.QuerySingleOrDefaultAsync<(Guid? Obj, string? Number)?>("""
            SELECT v.xml_object_id, i.number FROM app.invoices i JOIN app.invoice_versions v ON v.tenant_id = i.tenant_id AND v.company_id = i.company_id AND v.invoice_id = i.id
            WHERE i.company_id = @companyId AND i.id = @id AND v.xml_object_id IS NOT NULL ORDER BY v.version DESC LIMIT 1
            """, new { companyId, id });
        if (row?.Obj is null) throw AppException.NotFound("XML faktury");
        var meta = await storage.ReadAsync(s, companyId, row.Value.Obj.Value, output);
        await s.AuditAsync("invoice.xml_downloaded", "invoice", id.ToString(), companyId);
        return (meta, DocumentService.SafeFileName(row.Value.Number ?? id.ToString()) + ".xml");
    }

    public async Task<StoredObject> DownloadUpoAsync(DbSession s, Guid companyId, Guid id, Stream output)
    {
        s.Context.Require(companyId, Permission.DocumentsExport);
        var obj = await s.ExecuteScalarAsync<Guid?>("SELECT upo_object_id FROM app.invoices WHERE company_id = @companyId AND id = @id", new { companyId, id })
            ?? throw AppException.NotFound("UPO");
        var meta = await storage.ReadAsync(s, companyId, obj, output);
        await s.AuditAsync("invoice.upo_downloaded", "invoice", id.ToString(), companyId);
        return meta;
    }

    /// <summary>Human decision after reconciliation proved the invoice absent in KSeF: allows a new attempt of the same approved content.</summary>
    public async Task<Guid> ResubmitAfterProvedAbsentAsync(DbSession s, Guid companyId, Guid id, int rowVersion)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesApprove);
        var inv = await LockAsync(s, companyId, id);
        if (inv.RowVersion != rowVersion) throw AppException.Conflict("VERSION_CONFLICT", "Faktura zmieniła się w międzyczasie. Odśwież widok.");
        var last = await s.QuerySingleOrDefaultAsync<string?>(
            "SELECT state FROM app.submission_attempts WHERE company_id = @companyId AND invoice_id = @id ORDER BY attempt_no DESC LIMIT 1", new { companyId, id });
        if (last != "ProvedAbsent" || inv.Status != InvoiceStatus.Approved)
            throw AppException.Conflict("RESEND_NOT_ALLOWED", "Ponowna wysyłka jest możliwa tylko po potwierdzeniu, że faktury nie ma w KSeF.");
        return await SubmitAsync(s, companyId, id, rowVersion);
    }

    // ---- helpers

    internal sealed record Locked(string Status, int Version, int RowVersion);

    internal static async Task<Locked> LockAsync(DbSession s, Guid companyId, Guid id) =>
        await s.QuerySingleOrDefaultAsync<Locked>(
            "SELECT status, current_version AS version, row_version FROM app.invoices WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id })
        ?? throw AppException.NotFound("Faktura");

    internal static async Task<InvoiceContent> ContentAsync(DbSession s, Guid companyId, Guid id, int version)
    {
        var json = await s.QuerySingleAsync<string>("SELECT draft::text FROM app.invoice_versions WHERE company_id = @companyId AND invoice_id = @id AND version = @version",
            new { companyId, id, version });
        return JsonSerializer.Deserialize<InvoiceContent>(json, DbSession.Json)!;
    }

    private static async Task InsertVersionAsync(DbSession s, Guid companyId, Guid id, int version, InvoiceContent content,
        (Guid Obj, string Sha, InvoiceTotals Totals, IReadOnlyList<ValidationIssue> Issues)? xml)
    {
        await s.ExecuteAsync("""
            INSERT INTO app.invoice_versions (tenant_id, company_id, invoice_id, version, draft, totals, xml_object_id, xml_sha256, schema_valid, validation_issues,
              tax_rule_version, rounding_policy_id, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @version, @draft::jsonb, @totals::jsonb, @obj, @sha, @valid, @issues::jsonb, @tax, @rounding, @by)
            """, new
        {
            companyId, id, version, draft = JsonSerializer.Serialize(content, DbSession.Json),
            totals = xml is null ? null : JsonSerializer.Serialize(new { xml.Value.Totals.Net, xml.Value.Totals.Vat, xml.Value.Totals.Gross, xml.Value.Totals.PerRate }, DbSession.Json),
            obj = xml?.Obj, sha = xml?.Sha, valid = xml is null ? (bool?)null : true,
            issues = JsonSerializer.Serialize(xml?.Issues ?? [], DbSession.Json),
            tax = xml?.Totals.TaxRuleVersion, rounding = xml?.Totals.RoundingPolicyId,
            by = s.Context.UserId ?? Guid.Empty,
        });
    }

    private static Task InvalidateApprovalAsync(DbSession s, Guid companyId, Guid id, string reason) => s.ExecuteAsync("""
        UPDATE app.invoice_approvals SET invalidated_at = now(), invalidation_reason = @reason WHERE company_id = @companyId AND invoice_id = @id AND invalidated_at IS NULL
        """, new { companyId, id, reason });

    private static InvoiceInput Normalize(InvoiceInput i) => i with
    {
        Currency = (i.Currency ?? "PLN").Trim().ToUpperInvariant(),
        BankAccount = string.IsNullOrWhiteSpace(i.BankAccount) ? null : new string(i.BankAccount.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant(),
        ExemptionBasis = string.IsNullOrWhiteSpace(i.ExemptionBasis) ? null : i.ExemptionBasis.Trim(),
        IssuePlace = string.IsNullOrWhiteSpace(i.IssuePlace) ? null : i.IssuePlace.Trim(),
    };

    private static async Task CheckRefsAsync(DbSession s, Guid companyId, InvoiceInput i, string kind)
    {
        if (i.Lines is null || i.Lines.Count is 0 or > 1000) throw AppException.Invalid("LINES_INVALID", "Faktura musi mieć od 1 do 1000 pozycji.");
        if (i.IssuanceMode is not ("Online" or "Offline24" or "OfflineUnavailability" or "Emergency")) throw AppException.Invalid("MODE_INVALID", "Nieznany tryb wystawienia.");
        if (!CurrencyCode.TryParse(i.Currency, out _)) throw AppException.Invalid("CURRENCY_INVALID", "Waluta: kod ISO 4217.");
        var seriesKind = await s.ExecuteScalarAsync<string>("SELECT kind FROM app.number_series WHERE company_id = @companyId AND id = @id AND active", new { companyId, id = i.SeriesId })
            ?? throw AppException.Invalid("SERIES_INVALID", "Wybierz aktywną serię numeracji.");
        if (seriesKind != kind) throw AppException.Invalid("SERIES_KIND_MISMATCH", kind == "Correction" ? "Wybierz serię dla korekt." : "Wybierz serię dla faktur VAT.");
        var customer = await s.ExecuteScalarAsync<bool?>("SELECT active FROM app.customers WHERE company_id = @companyId AND id = @id", new { companyId, id = i.CustomerId })
            ?? throw AppException.Invalid("CUSTOMER_INVALID", "Wybierz kontrahenta.");
        if (customer != true) throw AppException.Invalid("CUSTOMER_INACTIVE", "Kontrahent jest nieaktywny.");
    }

    private static async Task<Party> SellerAsync(DbSession s, Guid companyId)
    {
        var r = await s.QuerySingleAsync<(string Name, string Nip, string? A1, string? A2)>("""
            SELECT c.name, c.nip, st.seller_address_line1, st.seller_address_line2 FROM app.companies c
            JOIN app.company_settings st ON st.tenant_id = c.tenant_id AND st.company_id = c.id WHERE c.id = @companyId
            """, new { companyId });
        if (string.IsNullOrWhiteSpace(r.A1)) throw AppException.Invalid("SELLER_ADDRESS_MISSING", "Uzupełnij adres sprzedawcy w ustawieniach firmy.");
        return new Party(r.Nip, r.Name, "PL", r.A1, r.A2);
    }

    private static async Task<Party> BuyerAsync(DbSession s, Guid companyId, Guid customerId)
    {
        var c = await s.QuerySingleAsync<(string Name, string? Nip, string Country, string A1, string? A2)>(
            "SELECT name, nip, country_code, address_line1, address_line2 FROM app.customers WHERE company_id = @companyId AND id = @customerId", new { companyId, customerId });
        return new Party(c.Nip, c.Name, c.Country, c.A1, c.A2);
    }

    /// <summary>Gap-free numbering: the counter row is locked and incremented in the same transaction that stores the number on the invoice.</summary>
    internal static async Task<string> NextNumberAsync(DbSession s, Guid companyId, Guid seriesId, DateOnly issueDate, string kind)
    {
        var series = await s.QuerySingleAsync<(string Pattern, string Reset)>(
            "SELECT pattern, reset_policy FROM app.number_series WHERE company_id = @companyId AND id = @seriesId", new { companyId, seriesId });
        var fmt = new NumberSeriesFormat(series.Pattern, Enum.Parse<SeriesReset>(series.Reset));
        var key = fmt.PeriodKey(issueDate);
        await s.ExecuteAsync("""
            INSERT INTO app.number_series_counters (tenant_id, company_id, series_id, period_key) VALUES (app.tenant_id(), @companyId, @seriesId, @key)
            ON CONFLICT DO NOTHING
            """, new { companyId, seriesId, key });
        var value = await s.QuerySingleAsync<long>("""
            UPDATE app.number_series_counters SET last_value = last_value + 1 WHERE company_id = @companyId AND series_id = @seriesId AND period_key = @key RETURNING last_value
            """, new { companyId, seriesId, key });
        var number = fmt.Format(value, issueDate);
        var taken = await s.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM app.invoices WHERE company_id = @companyId AND number = @number)", new { companyId, number });
        if (taken) throw AppException.Conflict("NUMBER_TAKEN", $"Numer {number} jest już zajęty — sprawdź wzorzec serii.");
        return number;
    }

    internal static InvoiceDraft ToDomain(InvoiceContent c) => new()
    {
        Kind = c.Kind == "Correction" ? InvoiceKind.Correction : InvoiceKind.Vat,
        Number = c.Number!,
        IssueDate = c.Input.IssueDate,
        SaleDate = c.Input.SaleDate,
        Currency = CurrencyCode.Parse(c.Input.Currency),
        Seller = c.Seller!,
        Buyer = c.Buyer!,
        Lines = c.Input.Lines,
        LinesBeforeCorrection = c.LinesBefore,
        Correction = c.Correction,
        PaymentDueDate = c.Input.PaymentDueDate,
        BankAccount = c.Input.BankAccount,
        ExemptionBasis = c.Input.ExemptionBasis,
        Annex15Declared = c.Input.Annex15Declared,
        IssuePlace = c.Input.IssuePlace,
    };

    internal sealed record WriteConnection(Guid Id, int Epoch, string Environment);

    private static async Task<WriteConnection> WriteConnectionAsync(DbSession s, Guid companyId)
    {
        var env = await s.QuerySingleAsync<(string Env, bool IsDemo)>("""
            SELECT st.ksef_write_environment, c.is_demo FROM app.company_settings st JOIN app.companies c ON c.tenant_id = st.tenant_id AND c.id = st.company_id
            WHERE st.company_id = @companyId
            """, new { companyId });
        if (env.IsDemo && env.Env != "DEMO") throw AppException.Invalid("DEMO_COMPANY", "Firma demonstracyjna może wysyłać tylko do symulatora DEMO.");
        return await s.QuerySingleOrDefaultAsync<WriteConnection>("""
            SELECT id, revocation_epoch AS epoch, environment FROM app.connections
            WHERE company_id = @companyId AND kind = 'KSEF_WRITE' AND environment = @env AND status = 'ACTIVE'
            """, new { companyId, env = env.Env })
            ?? throw new AppException(AppErrorKind.PreconditionFailed, "WRITE_CONNECTION_MISSING", $"Brak aktywnego połączenia KSeF do wysyłki (środowisko {env.Env}).");
    }

    private static string ApprovalReason(string? r) => string.IsNullOrWhiteSpace(r) ? "unspecified" : r.Length > 100 ? r[..100] : r;
}

// ------------------------------------------------------------------------------------------------ recurring + order import

public sealed record RecurringDto(Guid Id, string Name, Guid CustomerId, string? CustomerName, Guid SeriesId, string Frequency, int DayOfMonth, DateOnly StartDate,
    DateOnly? EndDate, bool Active, string Template, DateOnly? LastOccurrence);
public sealed record RecurringInput(string Name, Guid CustomerId, Guid SeriesId, string Frequency, int DayOfMonth, DateOnly StartDate, DateOnly? EndDate,
    IReadOnlyList<InvoiceLineInput> Lines, string Currency, int PaymentDays);

public sealed class RecurringService(InvoiceService invoices, TimeProvider time)
{
    public const string JobKind = "billing.recurring";

    public async Task<IReadOnlyList<RecurringDto>> ListAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<RecurringDto>("""
            SELECT r.id, r.name, r.customer_id, c.name AS customer_name, r.series_id, r.frequency, r.day_of_month, r.start_date, r.end_date, r.active, r.template::text AS template,
                   (SELECT max(o.occurrence_date) FROM app.recurring_occurrences o WHERE o.tenant_id = r.tenant_id AND o.company_id = r.company_id AND o.schedule_id = r.id) AS last_occurrence
            FROM app.recurring_schedules r JOIN app.customers c ON c.tenant_id = r.tenant_id AND c.company_id = r.company_id AND c.id = r.customer_id
            WHERE r.company_id = @companyId ORDER BY r.name
            """, new { companyId })).ToList();
    }

    public async Task<Guid> CreateAsync(DbSession s, Guid companyId, RecurringInput r)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        if (r.Frequency is not ("Monthly" or "Quarterly" or "Yearly")) throw AppException.Invalid("FREQUENCY_INVALID", "Częstotliwość: Monthly, Quarterly, Yearly.");
        if (r.DayOfMonth is < 1 or > 28) throw AppException.Invalid("DAY_INVALID", "Dzień miesiąca 1–28.");
        if (r.PaymentDays is < 0 or > 365) throw AppException.Invalid("PAYMENT_DAYS_INVALID", "Termin płatności 0–365 dni.");
        if (r.Lines.Count is 0 or > 200) throw AppException.Invalid("LINES_INVALID", "Od 1 do 200 pozycji.");
        if (r.EndDate is { } e && e < r.StartDate) throw AppException.Invalid("END_BEFORE_START", "Data końca przed datą początku.");
        var id = Guid.CreateVersion7();
        await s.ExecuteAsync("""
            INSERT INTO app.recurring_schedules (tenant_id, company_id, id, name, customer_id, series_id, frequency, day_of_month, start_date, end_date, template, created_by)
            VALUES (app.tenant_id(), @companyId, @id, @Name, @CustomerId, @SeriesId, @Frequency, @DayOfMonth, @StartDate, @EndDate, @template::jsonb, app.user_id())
            """, new { companyId, id, r.Name, r.CustomerId, r.SeriesId, r.Frequency, r.DayOfMonth, r.StartDate, r.EndDate,
            template = JsonSerializer.Serialize(new { lines = r.Lines, currency = r.Currency, paymentDays = r.PaymentDays }, DbSession.Json) });
        await s.AuditAsync("recurring.created", "recurring_schedule", id.ToString(), companyId);
        return id;
    }

    public async Task SetActiveAsync(DbSession s, Guid companyId, Guid id, bool active)
    {
        s.Context.RequireWritable(companyId, Permission.InvoicesEdit);
        await s.ExecuteAsync("UPDATE app.recurring_schedules SET active = @active WHERE company_id = @companyId AND id = @id", new { companyId, id, active });
        await s.AuditAsync(active ? "recurring.activated" : "recurring.paused", "recurring_schedule", id.ToString(), companyId);
    }

    private sealed record Template(IReadOnlyList<InvoiceLineInput> Lines, string Currency, int PaymentDays);

    /// <summary>Worker: creates draft invoices for due occurrences. Idempotent per (schedule, occurrence date); drafts are never auto-sent.</summary>
    public async Task<int> GenerateDueAsync(DbSession s, ClaimedJob job)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var schedules = (await s.QueryAsync<(Guid Id, Guid CustomerId, Guid SeriesId, string Frequency, int Day, DateOnly Start, DateOnly? End, string Template)>("""
            SELECT id, customer_id, series_id, frequency, day_of_month, start_date, end_date, template::text FROM app.recurring_schedules WHERE company_id = @companyId AND active
            """, new { companyId })).ToList();
        var created = 0;
        foreach (var sc in schedules)
        {
            var schedule = new RecurringSchedule(sc.Id, Enum.Parse<RecurrenceFrequency>(sc.Frequency), sc.Day, sc.Start, sc.End);
            var done = (await s.QueryAsync<DateOnly>("SELECT occurrence_date FROM app.recurring_occurrences WHERE company_id = @companyId AND schedule_id = @id", new { companyId, id = sc.Id }))
                .ToHashSet();
            var t = JsonSerializer.Deserialize<Template>(sc.Template, DbSession.Json)!;
            foreach (var occ in schedule.OccurrencesUpTo(today).Where(o => !done.Contains(o)).Take(24))
            {
                var key = schedule.OccurrenceKey(occ);
                var input = new InvoiceInput(sc.SeriesId, sc.CustomerId, occ, occ, t.Currency, t.Lines, occ.AddDays(t.PaymentDays));
                var invoiceId = await invoices.CreateDraftAsync(s, companyId, input, "RECURRING", key);
                await s.ExecuteAsync("""
                    INSERT INTO app.recurring_occurrences (tenant_id, company_id, schedule_id, occurrence_date, idempotency_key, invoice_id)
                    VALUES (app.tenant_id(), @companyId, @id, @occ, @key, @invoiceId)
                    """, new { companyId, id = sc.Id, occ, key, invoiceId });
                created++;
            }
        }
        return created;
    }
}

/// <summary>Worker: order CSV → draft invoices (one per order id). Format: order_id;customer_ref;issue_date;sale_date;description;unit;quantity;
/// unit_net_price;vat_rate;currency (strict UTF-8, semicolon, decimal comma or dot). customer_ref matches customer external_ref or NIP. Drafts only;
/// an order with any rejected line, inconsistent header values or an unknown customer produces no draft.</summary>
public sealed class OrderImportProcessor(ObjectStorage storage, InvoiceService invoices)
{
    public const int MaxOrders = 5000;

    public async Task ProcessAsync(DbSession s, ClaimedJob job, Guid importId)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var imp = await s.QuerySingleAsync<(string Status, Guid FileObjectId)>(
            "SELECT status, file_object_id FROM app.import_jobs WHERE company_id = @companyId AND id = @importId", new { companyId, importId });
        if (imp.Status is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") return;
        var series = await s.ExecuteScalarAsync<Guid?>("SELECT id FROM app.number_series WHERE company_id = @companyId AND kind = 'Vat' AND active ORDER BY created_at LIMIT 1", new { companyId });
        if (series is null) { await DocumentImportProcessor.FailAsync(s, companyId, importId, "SERIES_REQUIRED"); return; }

        var bytes = await storage.ReadBytesAsync(s, companyId, imp.FileObjectId);
        var rejections = new List<object>();
        var orders = new Dictionary<string, (string Customer, DateOnly Issue, DateOnly Sale, string Currency, List<InvoiceLineInput> Lines, long FirstRow)>(StringComparer.Ordinal);
        // Orders with at least one rejected line produce no draft: a draft built from the remaining lines would be an invoice nobody ordered.
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
        long read = 0;
        try
        {
            using var text = StrictUtf8.OpenReader(new MemoryStream(bytes));
            var reader = new CsvStreamReader(text, ';');
            List<string>? first;
            do first = reader.ReadRecord(); while (first is not null && StrictUtf8.IsBlank(first));
            var header = first?.Select(h => h.Trim().ToLowerInvariant()).ToArray();
            string[] required = ["order_id", "customer_ref", "issue_date", "sale_date", "description", "unit", "quantity", "unit_net_price", "vat_rate", "currency"];
            if (header is null || required.Any(r => !header.Contains(r))) { await DocumentImportProcessor.FailAsync(s, companyId, importId, "ORDER_HEADER_INVALID"); return; }
            int Ix(string n) => Array.IndexOf(header, n);
            long rowNo = 1;
            while (reader.ReadRecord() is { } row)
            {
                rowNo++;
                if (StrictUtf8.IsBlank(row)) continue;
                read++;
                string C(string n) => Ix(n) < row.Count ? row[Ix(n)].Trim() : "";
                var orderId = C("order_id");
                if (orderId.Length is 0 or > 100) { rejections.Add(new { row = rowNo, code = "ORDER_ID_INVALID", column = "order_id" }); continue; }
                void Reject(string code, string? column)
                {
                    rejections.Add(new { row = rowNo, code, column });
                    incomplete.Add(orderId);
                }
                if (!DateOnly.TryParseExact(C("issue_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issue)) { Reject("DATE_INVALID", "issue_date"); continue; }
                if (!DateOnly.TryParseExact(C("sale_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sale)) { Reject("DATE_INVALID", "sale_date"); continue; }
                if (!DecimalText.TryParseStrict(C("quantity").Replace(',', '.'), out var qty) || qty <= 0) { Reject("QUANTITY_INVALID", "quantity"); continue; }
                if (!DecimalText.TryParseStrict(C("unit_net_price").Replace(',', '.'), out var price) || price < 0) { Reject("PRICE_INVALID", "unit_net_price"); continue; }
                var rate = C("vat_rate");
                if (!TaxRuleSet.Current.Rates.TryGetValue(rate, out var tr) || !tr.SupportedForIssuance) { Reject("VAT_RATE_UNSUPPORTED", "vat_rate"); continue; }
                var desc = C("description");
                if (desc.Length is 0 or > 512) { Reject("DESCRIPTION_INVALID", "description"); continue; }
                var unit = C("unit");
                if (unit.Length is 0 or > 20) { Reject("UNIT_INVALID", "unit"); continue; }
                var line = new InvoiceLineInput(desc, unit, qty, price, rate);
                if (!orders.TryGetValue(orderId, out var o))
                {
                    if (orders.Count >= MaxOrders) { await DocumentImportProcessor.FailAsync(s, companyId, importId, "TOO_MANY_ORDERS"); return; }
                    orders[orderId] = (C("customer_ref"), issue, sale, C("currency").ToUpperInvariant(), [line], rowNo);
                }
                else
                {
                    if (o.Issue != issue || o.Sale != sale || o.Customer != C("customer_ref") || !string.Equals(o.Currency, C("currency"), StringComparison.OrdinalIgnoreCase))
                    { Reject("ORDER_HEADER_INCONSISTENT", "order_id"); continue; }
                    o.Lines.Add(line);
                }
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
        foreach (var orderId in incomplete)
            if (orders.Remove(orderId, out var dropped)) rejections.Add(new { row = dropped.FirstRow, code = "ORDER_HAS_REJECTED_LINES", column = "order_id" });
        long accepted = 0;
        foreach (var (orderId, o) in orders)
        {
            var customer = await s.ExecuteScalarAsync<Guid?>("""
                SELECT id FROM app.customers WHERE company_id = @companyId AND active AND (external_ref = @ref OR nip = @ref) ORDER BY (external_ref = @ref) DESC LIMIT 1
                """, new { companyId, @ref = o.Customer });
            if (customer is null) { rejections.Add(new { row = o.FirstRow, code = "CUSTOMER_NOT_FOUND", column = "customer_ref" }); continue; }
            try
            {
                var input = new InvoiceInput(series.Value, customer.Value, o.Issue, o.Sale, o.Currency, o.Lines);
                await invoices.CreateDraftAsync(s, companyId, input, "ORDER_CSV", "order:" + orderId);
                accepted++;
            }
            catch (AppException ex)
            {
                rejections.Add(new { row = o.FirstRow, code = ex.Code, column = (string?)null });
            }
        }
        await DocumentImportProcessor.FinishAsync(s, companyId, importId, null, read, accepted, rejections.Take(1000).ToList(), rejections.Count);
        await s.AuditAsync("orders.imported", "import", importId.ToString(), companyId, new { orders = orders.Count, accepted });
    }
}
