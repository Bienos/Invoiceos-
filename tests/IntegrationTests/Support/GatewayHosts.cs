using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InvoiceOS.KsefContracts;
using InvoiceOS.KsefGateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>
/// The real read and write gateway applications (same code as the deployed hosts) running in-process on TestServer, connected to the test
/// database with their own restricted roles (invoiceos_gw_read / invoiceos_gw_write / invoiceos_sim). Only the DEMO simulator is enabled:
/// these tests never reach an MF environment. Synthetic secrets only.
/// </summary>
public sealed class GatewayHosts : IAsyncDisposable
{
    public const string ReadSecret = "gw-read-hmac-synthetic-test-secret-00001";
    public const string WriteSecret = "gw-write-hmac-synthetic-test-secret-0001";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public required WebApplication Read { get; init; }
    public required WebApplication Write { get; init; }

    /// <summary>Responses of every submit request that passed through the worker's write-gateway client, in order (status, body).</summary>
    public ConcurrentQueue<(int Status, string Body)> SubmitResponses { get; } = new();

    /// <summary>When set, the worker's write-gateway client delivers each submit request twice (same signed bytes), as a retrying proxy or a
    /// replay within the HMAC tolerance would.</summary>
    public bool DuplicateSubmitDelivery { get; set; }

    public static async Task<GatewayHosts> StartAsync(PostgresFixture pg, params string[] environments)
    {
        var envs = environments.Length == 0 ? ["DEMO"] : environments;
        var sim = PostgresFixture.With(pg.AdminConnectionString, pg.DatabaseName, "invoiceos_sim", PostgresFixture.Passwords.Simulator);
        var read = await StartOneAsync(GatewayKind.Read, Settings(
            PostgresFixture.With(pg.AdminConnectionString, pg.DatabaseName, "invoiceos_gw_read", PostgresFixture.Passwords.GatewayRead), sim, ReadSecret, envs));
        var write = await StartOneAsync(GatewayKind.Write, Settings(
            PostgresFixture.With(pg.AdminConnectionString, pg.DatabaseName, "invoiceos_gw_write", PostgresFixture.Passwords.GatewayWrite), sim, WriteSecret, envs));
        return new GatewayHosts { Read = read, Write = write };
    }

    private static Dictionary<string, string?> Settings(string db, string sim, string secret, string[] envs)
    {
        var d = new Dictionary<string, string?>
        {
            ["Gateway:Database"] = db,
            ["Gateway:SimulatorDatabase"] = sim,
            ["Gateway:HmacSecret"] = secret,
            ["Gateway:CredentialKeys:k1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Gateway:ActiveCredentialKeyRef"] = "k1",
        };
        for (var i = 0; i < envs.Length; i++) d[$"Gateway:AllowedEnvironments:{i}"] = envs[i];
        return d;
    }

    private static async Task<WebApplication> StartOneAsync(GatewayKind kind, Dictionary<string, string?> settings)
    {
        var app = GatewayApp.Build(kind, [], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.Sources.Clear();
            b.Configuration.AddInMemoryCollection(settings);
            b.Logging.SetMinimumLevel(LogLevel.Warning);
        });
        await app.StartAsync();
        return app;
    }

    /// <summary>API/worker settings pointing the gateway clients at these hosts.</summary>
    public static Dictionary<string, string?> ApiSettings() => new()
    {
        ["Gateways:ReadBaseUrl"] = "http://gateway-read.test/",
        ["Gateways:WriteBaseUrl"] = "http://gateway-write.test/",
        ["Gateways:ReadSecret"] = ReadSecret,
        ["Gateways:WriteSecret"] = WriteSecret,
        ["Platform:AbsenceProofMinutes"] = "0",
    };

    /// <summary>Routes the API's and worker's named gateway clients to the in-process gateways.</summary>
    public void Route(IServiceCollection services)
    {
        services.AddHttpClient("gateway-read").ConfigurePrimaryHttpMessageHandler(() => Read.GetTestServer().CreateHandler());
        services.AddHttpClient("gateway-write")
            .ConfigurePrimaryHttpMessageHandler(() => Write.GetTestServer().CreateHandler())
            .AddHttpMessageHandler(() => new SubmitObserver(this));
    }

    public HttpClient DirectClient(GatewayKind kind) =>
        new(kind == GatewayKind.Read ? Read.GetTestServer().CreateHandler() : Write.GetTestServer().CreateHandler()) { BaseAddress = new Uri("http://gateway.test") };

    /// <summary>Sends a request signed like the worker does (optionally with another secret or clock, to test rejection).</summary>
    public static async Task<HttpResponseMessage> SignedPostAsync<T>(HttpClient http, string path, T body, string secret, DateTimeOffset? at = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation(GatewayRoutes.AuthHeader, GatewayAuth.Sign(secret, at ?? DateTimeOffset.UtcNow, "POST", path, bytes));
        return await http.SendAsync(req);
    }

    public static async Task<GatewayError> ErrorAsync(HttpResponseMessage res) =>
        (await res.Content.ReadFromJsonAsync<GatewayError>(Json))!;

    public async ValueTask DisposeAsync()
    {
        await Read.DisposeAsync();
        await Write.DisposeAsync();
    }

    private sealed class SubmitObserver(GatewayHosts hosts) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != GatewayRoutes.Submit) return await base.SendAsync(request, cancellationToken);
            if (hosts.DuplicateSubmitDelivery)
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                using var copy = new HttpRequestMessage(HttpMethod.Post, request.RequestUri) { Content = new ByteArrayContent(bytes) };
                copy.Content.Headers.ContentType = request.Content.Headers.ContentType;
                foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
                using var first = await base.SendAsync(copy, cancellationToken);
                hosts.SubmitResponses.Enqueue(((int)first.StatusCode, await first.Content.ReadAsStringAsync(cancellationToken)));
                request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = copy.Content.Headers.ContentType } };
            }
            var res = await base.SendAsync(request, cancellationToken);
            var text = await res.Content.ReadAsStringAsync(cancellationToken);
            hosts.SubmitResponses.Enqueue(((int)res.StatusCode, text));
            var replay = new HttpResponseMessage(res.StatusCode) { Content = new StringContent(text) };
            replay.Content.Headers.ContentType = res.Content.Headers.ContentType;
            foreach (var h in res.Headers) replay.Headers.TryAddWithoutValidation(h.Key, h.Value);
            res.Dispose();
            return replay;
        }
    }
}
