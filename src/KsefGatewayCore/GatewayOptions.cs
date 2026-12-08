using System.Security.Cryptography;

namespace InvoiceOS.KsefGateway;

public enum GatewayKind
{
    Read = 1,
    Write = 2,
}

/// <summary>Configuration of one gateway process (section "Gateway"). Secrets are injected by the deployment (environment variables populated
/// from the secret manager), never committed. Missing settings make the gateway fail closed.</summary>
public sealed class GatewayHostOptions
{
    /// <summary>Connection string for invoiceos_gw_read (read gateway) or invoiceos_gw_write (write gateway).</summary>
    public string? Database { get; set; }

    /// <summary>Connection string for invoiceos_sim. Only needed when DEMO is an allowed environment.</summary>
    public string? SimulatorDatabase { get; set; }

    /// <summary>Shared HMAC secret for requests from the API/Worker (≥ 32 characters).</summary>
    public string? HmacSecret { get; set; }

    /// <summary>Credential sealing keys: key reference → base64 256-bit key. Old keys stay listed for decryption during rotation.</summary>
    public Dictionary<string, string> CredentialKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Key reference used for new seals.</summary>
    public string? ActiveCredentialKeyRef { get; set; }

    /// <summary>Environments this deployment may serve (required; no default). The configuration binder appends configured array items to an
    /// initialized default, so a non-empty default here would silently widen what a deployment allows. PROD must be listed explicitly.</summary>
    public string[] AllowedEnvironments { get; set; } = [];

    /// <summary>Release-level production gate for invoice sends (independent of each customer's grant). Default false.</summary>
    public bool ReleaseAllowsProductionSends { get; set; }

    /// <summary>Upper bound for a single invoice XML accepted for sending (bytes).</summary>
    public int MaxInvoiceBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Hours an unpacked export stays available for paging before it is purged.</summary>
    public int ExportRetentionHours { get; set; } = 24;

    /// <summary>Close online sessions idle for this many seconds.</summary>
    public int SessionIdleSeconds { get; set; } = 600;

    public void Validate(GatewayKind kind)
    {
        if (string.IsNullOrWhiteSpace(Database)) throw new InvalidOperationException("Gateway:Database is not configured.");
        if (string.IsNullOrWhiteSpace(HmacSecret) || HmacSecret.Length < 32) throw new InvalidOperationException("Gateway:HmacSecret must be at least 32 characters.");
        if (string.IsNullOrWhiteSpace(ActiveCredentialKeyRef) || !CredentialKeys.ContainsKey(ActiveCredentialKeyRef))
            throw new InvalidOperationException("Gateway:ActiveCredentialKeyRef must name a key in Gateway:CredentialKeys.");
        foreach (var (keyRef, b64) in CredentialKeys)
        {
            byte[] key;
            try { key = Convert.FromBase64String(b64); }
            catch (FormatException) { throw new InvalidOperationException($"Gateway:CredentialKeys:{keyRef} is not base64."); }
            if (key.Length != 32) throw new InvalidOperationException($"Gateway:CredentialKeys:{keyRef} must be 256 bits.");
            CryptographicOperations.ZeroMemory(key);
        }
        if (AllowedEnvironments.Length == 0) throw new InvalidOperationException("Gateway:AllowedEnvironments must list at least one of DEMO, TEST, PROD.");
        foreach (var env in AllowedEnvironments)
            if (env is not ("DEMO" or "TEST" or "PROD")) throw new InvalidOperationException("Gateway:AllowedEnvironments accepts DEMO, TEST, PROD.");
        if (AllowedEnvironments.Contains("DEMO") && string.IsNullOrWhiteSpace(SimulatorDatabase))
            throw new InvalidOperationException("Gateway:SimulatorDatabase is required when DEMO is allowed.");
        if (kind == GatewayKind.Read && ReleaseAllowsProductionSends)
            throw new InvalidOperationException("ReleaseAllowsProductionSends is a write-gateway setting.");
    }

    public bool Allows(string environment) => AllowedEnvironments.Contains(environment, StringComparer.Ordinal);
}

/// <summary>Failure returned to the caller as a <see cref="InvoiceOS.KsefContracts.GatewayError"/>. Messages never contain payloads or secrets.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1710", Justification = "Domain term: a fault reported over the wire, mirrored by GatewayError.")]
public sealed class GatewayFault : Exception
{
    public GatewayFault(int status, string code, string message, bool retryable = false, int? retryAfterSeconds = null) : base(message)
    {
        Status = status; Code = code; Retryable = retryable; RetryAfterSeconds = retryAfterSeconds;
    }

    public GatewayFault() : this(500, "GATEWAY_INTERNAL", "Gateway error.") { }
    public GatewayFault(string message) : this(500, "GATEWAY_INTERNAL", message) { }
    public GatewayFault(string message, Exception inner) : base(message, inner) { Status = 500; Code = "GATEWAY_INTERNAL"; }

    public int Status { get; }
    public string Code { get; }
    public bool Retryable { get; }
    public int? RetryAfterSeconds { get; }

    /// <summary>The request may have reached KSeF and its effect is not known. The caller must reconcile, never resend.</summary>
    public static GatewayFault OutcomeUnknown(string detail) => new(502, "KSEF_OUTCOME_UNKNOWN", "Outcome unknown: " + detail, retryable: false);

    public static GatewayFault Refused(string reason) => new(409, reason, "Refused: " + reason, retryable: false);

    public static GatewayFault Invalid(string code, string message) => new(400, code, message, retryable: false);

    public static GatewayFault Unavailable(string code, string message, int? retryAfter = null) => new(503, code, message, retryable: true, retryAfter);
}
