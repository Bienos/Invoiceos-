namespace InvoiceOS.KsefContracts;

// Internal wire contracts between the Worker/API and the separately deployed KSeF gateways.
// Every request names tenant/company/connection and the connection revocation epoch it was authorized under; the gateway
// re-validates them against the database before touching credentials or the network.

public sealed record ConnectionRef(Guid TenantId, Guid CompanyId, Guid ConnectionId, int Epoch);

public enum CredentialType
{
    KsefToken = 1,
    CertificatePkcs12 = 2,
}

public sealed record StoreCredentialRequest(ConnectionRef Connection, string Purpose, CredentialType Type, string SecretBase64, string? Password);

public sealed record StoreCredentialResponse(string Fingerprint, DateTimeOffset? ExpiresAt);

public sealed record GatewayError(string Code, string Message, bool Retryable, int? RetryAfterSeconds);

// ---------------------------------------------------------------- read gateway (incremental export / HWM)

public sealed record StartExportRequest(ConnectionRef Connection, string SubjectType, DateTimeOffset From, DateTimeOffset? To, bool RestrictToHwm);

public sealed record StartExportResponse(string ReferenceNumber);

public sealed record ExportStatusRequest(ConnectionRef Connection, string ReferenceNumber);

public sealed record ExportStatusResponse(
    string Status,                // PROCESSING | READY | FAILED
    int? StatusCode,
    string? StatusDescription,
    bool? IsTruncated,
    DateTimeOffset? LastPermanentStorageDate,
    DateTimeOffset? PermanentStorageHwmDate,
    int? InvoiceCount,
    int PartCount);

public sealed record ExportPartRequest(ConnectionRef Connection, string ReferenceNumber, int PartIndex);

public sealed record ExportedInvoice(string KsefNumber, string XmlBase64, string Sha256Hex, DateTimeOffset? PermanentStorageDate, string? InvoiceHashBase64);

public sealed record ExportPartResponse(int PartIndex, IReadOnlyList<ExportedInvoice> Invoices, IReadOnlyList<string> MetadataKsefNumbers, IReadOnlyList<string> Issues);

// ---------------------------------------------------------------- write gateway (sessions, send, status, UPO, reconciliation)

public sealed record SubmitInvoiceRequest(
    ConnectionRef Connection,
    Guid InvoiceId,
    Guid AttemptId,
    long FencingToken,
    string XmlBase64,
    string XmlSha256Hex,
    bool Offline,
    string IdempotencyKey);

public sealed record SubmitInvoiceResponse(
    string Outcome,               // SENT | REJECTED | UNKNOWN
    string? SessionReference,
    string? ElementReference,
    int? StatusCode,
    string? StatusDescription);

public sealed record SubmissionStatusRequest(ConnectionRef Connection, string SessionReference, string ElementReference);

public sealed record SubmissionStatusResponse(
    string Status,                // PROCESSING | ACCEPTED | REJECTED | UNKNOWN
    int? StatusCode,
    string? StatusDescription,
    string? KsefNumber,
    DateTimeOffset? AcquisitionDate,
    string? UpoXmlBase64);

/// <summary>Unknown-outcome reconciliation: look the invoice up by its content hash in KSeF before any resend is permitted.</summary>
public sealed record LookupByHashRequest(ConnectionRef Connection, string XmlSha256Hex, DateTimeOffset IssuedFrom, DateTimeOffset IssuedTo, string SellerNip);

public sealed record LookupByHashResponse(bool Found, bool Conclusive, string? KsefNumber, string? Reason);

public static class GatewayRoutes
{
    public const string Credentials = "/internal/v1/credentials";
    public const string Exports = "/internal/v1/exports";
    public const string ExportStatus = "/internal/v1/exports/status";
    public const string ExportPart = "/internal/v1/exports/part";
    public const string Submit = "/internal/v1/submissions";
    public const string SubmissionStatus = "/internal/v1/submissions/status";
    public const string LookupByHash = "/internal/v1/submissions/lookup";
    public const string Health = "/health/ready";
    public const string AuthHeader = "X-Gateway-Auth";
}
