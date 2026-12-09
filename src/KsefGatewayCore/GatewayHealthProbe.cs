using System.Globalization;

namespace InvoiceOS.KsefGateway;

/// <summary>Container health check for the gateways (<c>dotnet InvoiceOS.Ksef*Gateway.dll --healthcheck</c>): the runtime image has no
/// curl/wget, so the process probes its own liveness endpoint over loopback. Liveness only: a database outage makes the gateway
/// not-ready (/health/ready) but must not get the container replaced.</summary>
public static class GatewayHealthProbe
{
    /// <summary>Port from ASPNETCORE_HTTP_PORTS (first entry; the image sets 8080).</summary>
    public static int PortFrom(string? httpPorts) =>
        int.TryParse((httpPorts ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim(),
            NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : 8080;

    /// <summary>0 when GET /health/live answers 200 within the timeout, 1 otherwise. Never uses a proxy.</summary>
    public static async Task<int> CheckAsync(int port, TimeSpan timeout)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = timeout };
        try
        {
            using var res = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health/live"));
            return res.StatusCode == System.Net.HttpStatusCode.OK ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return 1; }
    }
}
