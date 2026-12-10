using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Hosts the real API (Testing environment, Dev auth, real PostgreSQL) plus a worker service provider sharing storage and keys.</summary>
public sealed class ApiHost : WebApplicationFactory<Program>
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _services;
    public ServiceProvider WorkerServices { get; }

    /// <param name="services">Extra service configuration applied to both the API host and the worker provider (e.g. routing the gateway
    /// HTTP clients to in-process gateways).</param>
    public ApiHost(PostgresFixture pg, Dictionary<string, string?>? extra = null, Action<IServiceCollection>? services = null)
    {
        _services = services;
        var root = Path.Combine(pg.BlobRoot, "api-" + Guid.NewGuid().ToString("N")[..8]);
        _settings = new Dictionary<string, string?>
        {
            ["Database:App"] = pg.AppConnectionString,
            ["Database:Worker"] = pg.WorkerConnectionString,
            ["Platform:StorageRoot"] = root,
            ["Platform:LocalMasterKey"] = pg.HostMasterKey,
            ["Platform:LocalMasterKeyRef"] = "local:it",
            ["Platform:DemoPaymentSecret"] = "whsec_synthetic_local_test_only",
            ["Auth:Mode"] = "Dev",
            ["Auth:SecureCookies"] = "false",
            ["Auth:RequireMfa"] = "false",
        };
        foreach (var kv in extra ?? []) _settings[kv.Key] = kv.Value;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddInvoiceOsInfrastructure(cfg, DbRole.Worker);
        services?.Invoke(sc);
        WorkerServices = sc.BuildServiceProvider();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        foreach (var kv in _settings) builder.UseSetting(kv.Key, kv.Value);
        if (_services is not null) builder.ConfigureTestServices(_services);
    }

    public ApiClient NewClient() => new(CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost") }));

    /// <summary>Runs queued jobs until none are claimable (bounded).</summary>
    public async Task<int> DrainJobsAsync(int maxRounds = 20)
    {
        var runner = WorkerServices.GetRequiredService<JobRunner>();
        var total = 0;
        for (var i = 0; i < maxRounds; i++)
        {
            var n = await runner.RunOnceAsync("it-worker", 20, CancellationToken.None);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) WorkerServices.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}

/// <summary>Cookie session + CSRF header, like the SPA.</summary>
public sealed class ApiClient(HttpClient http) : IDisposable
{
    private string? _csrf;
    public HttpClient Http => http;

    public async Task LoginAsync(string email, string? name = null)
    {
        await RefreshCsrfAsync();
        var res = await SendAsync(HttpMethod.Post, "/api/auth/dev-login", new { email, name = name ?? email });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await RefreshCsrfAsync(); // antiforgery tokens are bound to the signed-in identity
    }

    public async Task RefreshCsrfAsync()
    {
        var t = await http.GetFromJsonAsync<JsonElement>("/api/auth/csrf", ApiHost.Json);
        _csrf = t.GetProperty("token").GetString();
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, bool csrf = true, Action<HttpRequestMessage>? configure = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is HttpContent content) req.Content = content;
        else if (body is not null) req.Content = JsonContent.Create(body, options: ApiHost.Json);
        if (csrf && _csrf is not null && method != HttpMethod.Get) req.Headers.Add("X-XSRF-TOKEN", _csrf);
        configure?.Invoke(req);
        return await http.SendAsync(req);
    }

    public async Task<JsonElement> GetAsync(string url, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var res = await http.GetAsync(url);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expected, $"GET {url} → {(int)res.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<JsonElement> PostAsync(string url, object? body = null, HttpStatusCode expected = HttpStatusCode.OK, HttpMethod? method = null, string? idempotencyKey = null)
    {
        var res = await SendAsync(method ?? HttpMethod.Post, url, body ?? new { }, configure: idempotencyKey is null ? null : r => r.Headers.Add("Idempotency-Key", idempotencyKey));
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expected, $"{method ?? HttpMethod.Post} {url} → {(int)res.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public Task<JsonElement> PutAsync(string url, object body, HttpStatusCode expected = HttpStatusCode.OK) => PostAsync(url, body, expected, HttpMethod.Put);

    public static string Code(JsonElement problem) => problem.GetProperty("code").GetString()!;

    public async Task<Guid> UploadAsync(string url, string kind, string fileName, byte[] file, byte[]? manifest = null)
    {
        using var res = await UploadResponseAsync(url, kind, fileName, file, manifest);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"upload {kind} → {(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    public async Task<HttpResponseMessage> UploadResponseAsync(string url, string kind, string fileName, byte[] file, byte[]? manifest = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(kind), "kind");
        var f = new ByteArrayContent(file);
        f.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(f, "file", fileName);
        if (manifest is not null)
        {
            var m = new ByteArrayContent(manifest);
            m.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            form.Add(m, "manifest", "manifest.json");
        }
        return await SendAsync(HttpMethod.Post, url, form);
    }

    public void Dispose() => http.Dispose();
}
