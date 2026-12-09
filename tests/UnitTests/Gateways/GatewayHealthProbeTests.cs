using System.Net;
using System.Net.Sockets;
using InvoiceOS.KsefGateway;
using Xunit;

namespace InvoiceOS.UnitTests.Gateways;

public class GatewayHealthProbeTests
{
    [Theory]
    [InlineData(null, 8080)]
    [InlineData("", 8080)]
    [InlineData("8080", 8080)]
    [InlineData("9001;8080", 9001)]
    [InlineData(" 7000 , 8080", 7000)]
    [InlineData("abc", 8080)]
    [InlineData("70000", 8080)]
    public void Port_comes_from_aspnetcore_http_ports(string? value, int expected) =>
        Assert.Equal(expected, GatewayHealthProbe.PortFrom(value));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<int> ProbeAgainstAsync(HttpStatusCode status)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.StatusCode = ctx.Request.Url!.AbsolutePath == "/health/live" ? (int)status : 404;
            ctx.Response.Close();
        });
        var code = await GatewayHealthProbe.CheckAsync(port, TimeSpan.FromSeconds(5));
        await serve;
        return code;
    }

    [Fact]
    public async Task Healthy_only_when_liveness_answers_200()
    {
        Assert.Equal(0, await ProbeAgainstAsync(HttpStatusCode.OK));
        Assert.Equal(1, await ProbeAgainstAsync(HttpStatusCode.ServiceUnavailable));
    }

    [Fact]
    public async Task Unhealthy_when_nothing_listens()
    {
        Assert.Equal(1, await GatewayHealthProbe.CheckAsync(FreePort(), TimeSpan.FromSeconds(2)));
    }
}
