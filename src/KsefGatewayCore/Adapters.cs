using InvoiceOS.KsefContracts;

namespace InvoiceOS.KsefGateway;

/// <summary>One authorized gateway call: the connection was re-validated against the database (state, epoch, kill switches, expiry) and the
/// credential, when needed, is loaded through the same checks.</summary>
public sealed record GatewayCall(ConnectionRef Connection, ConnectionContext Context, Func<CancellationToken, Task<KsefCredential>> LoadCredential);

/// <summary>KSeF operations behind the gateways. Implementations: <see cref="SdkKsefAdapter"/> (official MF SDK, TEST/PROD) and
/// <see cref="DemoKsefSimulator"/> (synthetic, DEMO companies only). There is no silent fallback between them.</summary>
public interface IKsefAdapter
{
    Task<StartExportResponse> StartExportAsync(GatewayCall call, StartExportRequest r, CancellationToken ct);
    Task<ExportStatusResponse> ExportStatusAsync(GatewayCall call, string reference, CancellationToken ct);
    Task<ExportPartResponse> ExportPartAsync(GatewayCall call, string reference, int partIndex, CancellationToken ct);

    /// <summary>Sends one invoice. Throws <see cref="GatewayFault"/> 502 KSEF_OUTCOME_UNKNOWN when the request may have reached KSeF without
    /// a known result; any other fault means it was not accepted for processing.</summary>
    Task<SubmitInvoiceResponse> SubmitAsync(GatewayCall call, SubmitInvoiceRequest r, byte[] xml, CancellationToken ct);
    Task<SubmissionStatusResponse> StatusAsync(GatewayCall call, SubmissionStatusRequest r, CancellationToken ct);
    Task<LookupByHashResponse> LookupByHashAsync(GatewayCall call, LookupByHashRequest r, CancellationToken ct);
    Task CloseSessionAsync(GatewayCall call, string sessionReference, CancellationToken ct);
}

/// <summary>Chooses the adapter for a connection's environment. DEMO → simulator (demo companies only, enforced again in the database);
/// TEST/PROD → official SDK. Environments not allowed by this deployment fail closed.</summary>
public sealed class AdapterRouter(GatewayHostOptions options, IServiceProvider services)
{
    public IKsefAdapter For(ConnectionContext ctx)
    {
        if (!options.Allows(ctx.Environment)) throw GatewayFault.Refused("ENVIRONMENT_NOT_ENABLED_IN_DEPLOYMENT");
        return ctx.Environment switch
        {
            "DEMO" when ctx.IsDemo => (IKsefAdapter?)services.GetService(typeof(DemoKsefSimulator)) ?? throw GatewayFault.Unavailable("DEMO_SIMULATOR_NOT_CONFIGURED", "Simulator is not configured."),
            "TEST" or "PROD" when !ctx.IsDemo => (IKsefAdapter)services.GetService(typeof(SdkKsefAdapter))!,
            _ => throw GatewayFault.Refused("DEMO_ENVIRONMENT_MISMATCH"),
        };
    }
}

public static class KsefStatusMapping
{
    // Codes are the documented constants of the official SDK (KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse).
    public static string SessionInvoiceStatus(int code) => code switch
    {
        KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse.AcceptedForProcessing => "PROCESSING",
        KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse.Processing => "PROCESSING",
        KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse.Success => "ACCEPTED",
        // Duplicate: an invoice with this content is already in KSeF — resolve by content-hash lookup, never by resending.
        KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse.DuplicateInvoice => "UNKNOWN",
        KSeF.Client.Core.Models.ApiResponses.InvoiceInSessionStatusCodeResponse.UnknownError => "UNKNOWN",
        >= 400 => "REJECTED",
        _ => "UNKNOWN",
    };
}
