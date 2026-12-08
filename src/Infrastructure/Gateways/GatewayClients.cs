using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InvoiceOS.KsefContracts;

namespace InvoiceOS.Infrastructure.Gateways;

public sealed class GatewayOptions
{
    public string? ReadBaseUrl { get; set; }
    public string? WriteBaseUrl { get; set; }
    public string? ReadSecret { get; set; }
    public string? WriteSecret { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>Gateway call failure. <see cref="OutcomeUnknown"/> is true when the request may have reached KSeF (timeouts, connection loss after
/// sending): callers must treat such failures as an unknown outcome, never as a failure that permits resending.</summary>
public sealed class GatewayException : Exception
{
    public GatewayException(string code, bool retryable, int? retryAfterSeconds, bool outcomeUnknown, string? message = null) : base(message ?? code)
    {
        Code = code; Retryable = retryable; RetryAfterSeconds = retryAfterSeconds; OutcomeUnknown = outcomeUnknown;
    }

    public GatewayException() : this("GATEWAY_ERROR", false, null, false) { }
    public GatewayException(string message) : this("GATEWAY_ERROR", false, null, false, message) { }
    public GatewayException(string message, Exception inner) : base(message, inner) { Code = "GATEWAY_ERROR"; }

    public string Code { get; } = "GATEWAY_ERROR";
    public bool Retryable { get; }
    public int? RetryAfterSeconds { get; }
    public bool OutcomeUnknown { get; }
}

public interface IGatewayCredentialClient
{
    bool Configured { get; }
    Task<StoreCredentialResponse> StoreAsync(StoreCredentialRequest request, CancellationToken ct);
}

public interface IKsefReadGatewayClient
{
    bool Configured { get; }
    Task<StartExportResponse> StartExportAsync(StartExportRequest request, CancellationToken ct);
    Task<ExportStatusResponse> ExportStatusAsync(ExportStatusRequest request, CancellationToken ct);
    Task<ExportPartResponse> ExportPartAsync(ExportPartRequest request, CancellationToken ct);
}

public interface IKsefWriteGatewayClient
{
    bool Configured { get; }
    Task<SubmitInvoiceResponse> SubmitAsync(SubmitInvoiceRequest request, CancellationToken ct);
    Task<SubmissionStatusResponse> StatusAsync(SubmissionStatusRequest request, CancellationToken ct);
    Task<LookupByHashResponse> LookupByHashAsync(LookupByHashRequest request, CancellationToken ct);
}

/// <summary>Signed JSON-over-HTTP client for one gateway. No payloads or secrets are logged.</summary>
public sealed class GatewayHttp(HttpClient http, string? baseUrl, string? secret, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Configured => !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(secret);

    public async Task<TRes> PostAsync<TReq, TRes>(string path, TReq body, bool sendsToKsef, CancellationToken ct)
    {
        if (!Configured) throw new GatewayException("GATEWAY_NOT_CONFIGURED", false, null, false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(baseUrl!), path)) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation(GatewayRoutes.AuthHeader, GatewayAuth.Sign(secret!, time.GetUtcNow(), "POST", path, bytes));
        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (HttpRequestException ex)
        {
            // Connection refused before sending is safe; anything else may have reached the gateway.
            var beforeSend = ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError;
            throw new GatewayException("GATEWAY_UNREACHABLE", true, null, sendsToKsef && !beforeSend, "Gateway request failed: " + ex.HttpRequestError);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GatewayException("GATEWAY_TIMEOUT", true, null, sendsToKsef);
        }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode) return JsonSerializer.Deserialize<TRes>(text, Json) ?? throw new GatewayException("GATEWAY_EMPTY_RESPONSE", true, null, sendsToKsef);
            GatewayError? err = null;
            try { err = JsonSerializer.Deserialize<GatewayError>(text, Json); } catch (JsonException) { }
            var retryAfter = err?.RetryAfterSeconds ?? (res.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : null);
            var unknown = sendsToKsef && (res.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway || err?.Code == "KSEF_OUTCOME_UNKNOWN");
            throw new GatewayException(err?.Code ?? "GATEWAY_HTTP_" + (int)res.StatusCode, err?.Retryable ?? (int)res.StatusCode >= 500, retryAfter, unknown, err?.Message);
        }
    }
}

public sealed class HttpKsefReadGateway(GatewayHttp http) : IKsefReadGatewayClient, IGatewayCredentialClient
{
    public bool Configured => http.Configured;
    public Task<StoreCredentialResponse> StoreAsync(StoreCredentialRequest request, CancellationToken ct) => http.PostAsync<StoreCredentialRequest, StoreCredentialResponse>(GatewayRoutes.Credentials, request, false, ct);
    public Task<StartExportResponse> StartExportAsync(StartExportRequest request, CancellationToken ct) => http.PostAsync<StartExportRequest, StartExportResponse>(GatewayRoutes.Exports, request, false, ct);
    public Task<ExportStatusResponse> ExportStatusAsync(ExportStatusRequest request, CancellationToken ct) => http.PostAsync<ExportStatusRequest, ExportStatusResponse>(GatewayRoutes.ExportStatus, request, false, ct);
    public Task<ExportPartResponse> ExportPartAsync(ExportPartRequest request, CancellationToken ct) => http.PostAsync<ExportPartRequest, ExportPartResponse>(GatewayRoutes.ExportPart, request, false, ct);
}

public sealed class HttpKsefWriteGateway(GatewayHttp http) : IKsefWriteGatewayClient, IGatewayCredentialClient
{
    public bool Configured => http.Configured;
    public Task<StoreCredentialResponse> StoreAsync(StoreCredentialRequest request, CancellationToken ct) => http.PostAsync<StoreCredentialRequest, StoreCredentialResponse>(GatewayRoutes.Credentials, request, false, ct);
    public Task<SubmitInvoiceResponse> SubmitAsync(SubmitInvoiceRequest request, CancellationToken ct) => http.PostAsync<SubmitInvoiceRequest, SubmitInvoiceResponse>(GatewayRoutes.Submit, request, true, ct);
    public Task<SubmissionStatusResponse> StatusAsync(SubmissionStatusRequest request, CancellationToken ct) => http.PostAsync<SubmissionStatusRequest, SubmissionStatusResponse>(GatewayRoutes.SubmissionStatus, request, false, ct);
    public Task<LookupByHashResponse> LookupByHashAsync(LookupByHashRequest request, CancellationToken ct) => http.PostAsync<LookupByHashRequest, LookupByHashResponse>(GatewayRoutes.LookupByHash, request, false, ct);
}

/// <summary>Routes credential storage to the gateway that owns the connection purpose.</summary>
public sealed class GatewayCredentialRouter(HttpKsefReadGateway read, HttpKsefWriteGateway write)
{
    public IGatewayCredentialClient For(string purpose) => purpose == "KSEF_WRITE" ? write : read;

    public static string Encode(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
}
