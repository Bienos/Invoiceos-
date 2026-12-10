using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using InvoiceOS.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>SPA hosting by the API: security headers on every kind of response, deep-link fallback and cache rules.</summary>
public sealed class ApiHostingTests(PostgresFixture pg)
{
    private static string WebRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "invoiceos-webroot-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        File.WriteAllText(Path.Combine(root, "index.html"), "<!doctype html><html lang=\"pl\"><body><div id=\"root\"></div><script type=\"module\" src=\"/assets/app-3f2a.js\"></script></body></html>");
        File.WriteAllText(Path.Combine(root, "assets", "app-3f2a.js"), "export {};");
        return root;
    }

    private static void AssertSecurityHeaders(HttpResponseMessage r)
    {
        Assert.Equal(AuthSetup.ContentSecurityPolicy, string.Join(",", r.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("DENY", string.Join(",", r.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", string.Join(",", r.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", string.Join(",", r.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("same-origin", string.Join(",", r.Headers.GetValues("Cross-Origin-Opener-Policy")));
        Assert.False(r.Headers.Contains("Server"));
    }

    [Fact]
    public async Task Spa_static_files_api_results_and_errors_all_carry_security_headers()
    {
        var root = WebRoot();
        try
        {
            using var host = new ApiHost(pg, new() { ["webroot"] = root });
            using var c = host.NewClient();

            foreach (var path in new[] { "/", "/o/0190a7a0-0000-7000-8000-000000000000/today" })
            {
                var page = await c.Http.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Contains("id=\"root\"", await page.Content.ReadAsStringAsync());
                Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
                Assert.True(page.Headers.CacheControl?.NoCache, $"{path} must be revalidated");
                AssertSecurityHeaders(page);
            }

            var asset = await c.Http.GetAsync("/assets/app-3f2a.js");
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.True(asset.Headers.CacheControl?.Public);
            Assert.Equal(TimeSpan.FromDays(365), asset.Headers.CacheControl?.MaxAge);
            AssertSecurityHeaders(asset);

            var json = await c.Http.GetAsync("/api/auth/csrf");
            Assert.Equal(HttpStatusCode.OK, json.StatusCode);
            Assert.True(json.Headers.CacheControl?.NoStore);
            AssertSecurityHeaders(json);

            var missing = await c.Http.GetAsync("/api/no-such-endpoint"); // anonymous: unknown API paths require authentication too
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            Assert.True(missing.Headers.CacheControl?.NoStore);
            AssertSecurityHeaders(missing);

            // Exception-handler path: a state-changing request without the antiforgery token.
            var rejected = await c.SendAsync(HttpMethod.Post, "/api/auth/logout", csrf: false);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("CSRF_INVALID", ApiClient.Code(System.Text.Json.JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement));
            AssertSecurityHeaders(rejected);

            // API paths never fall back to the SPA.
            await c.LoginAsync("hosting@example.test");
            var unknown = await c.Http.GetAsync("/api/no-such-endpoint");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.NotEqual("text/html", unknown.Content.Headers.ContentType?.MediaType);
            AssertSecurityHeaders(unknown);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Invitations_respect_the_plan_user_limit_counting_open_invitations()
    {
        using var host = new ApiHost(pg);
        using var owner = host.NewClient();
        var (o, _, _) = await ApiWorkflowTests.SetupAsync(owner, "seats-owner@example.test");
        var sub = await owner.GetAsync($"/api/o/{o}/subscription");
        var max = sub.GetProperty("maxUsers").GetInt32();
        Assert.InRange(max, 2, 50);
        Assert.Equal(1, sub.GetProperty("users").GetInt32());

        var ids = new List<Guid>();
        for (var i = 1; i < max; i++) // the owner holds one seat
            ids.Add((await owner.PostAsync($"/api/o/{o}/invitations", new { email = $"seat{i}@example.test", role = "ReadOnly", grants = Array.Empty<object>() })).GetProperty("invitationId").GetGuid());

        var over = await owner.PostAsync($"/api/o/{o}/invitations", new { email = "one-too-many@example.test", role = "ReadOnly", grants = Array.Empty<object>() }, HttpStatusCode.PaymentRequired);
        Assert.Equal("PLAN_USER_LIMIT", ApiClient.Code(over));
        Assert.Equal(max - 1, (await owner.GetAsync($"/api/o/{o}/invitations")).GetArrayLength());

        // Revoking an open invitation frees its seat.
        await owner.PostAsync($"/api/o/{o}/invitations/{ids[0]}", method: HttpMethod.Delete);
        await owner.PostAsync($"/api/o/{o}/invitations", new { email = "one-too-many@example.test", role = "ReadOnly", grants = Array.Empty<object>() });
    }

    private static HttpClient RawClient(ApiHost host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost") });

    private static void Remember(Dictionary<string, string> jar, HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("Set-Cookie", out var values)) return;
        foreach (var v in values)
        {
            var pair = v.Split(';', 2)[0].Split('=', 2);
            jar[pair[0]] = pair[1];
        }
    }

    private static string CookieHeader(Dictionary<string, string> jar) => string.Join("; ", jar.Select(kv => kv.Key + "=" + kv.Value));

    private static async Task<string> CsrfAsync(HttpClient c, Dictionary<string, string> jar)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/csrf");
        if (jar.Count > 0) req.Headers.Add("Cookie", CookieHeader(jar));
        using var res = await c.SendAsync(req);
        Remember(jar, res);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Revoking_all_data_protection_keys_invalidates_existing_cookies_and_new_logins_work()
    {
        using var hostA = new ApiHost(pg);
        using var a = RawClient(hostA);
        var jar = new Dictionary<string, string>();
        var token = await CsrfAsync(a, jar);
        using (var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/dev-login") { Content = JsonContent.Create(new { email = "dp-revoke@example.test", name = "DP" }) })
        {
            login.Headers.Add("Cookie", CookieHeader(jar));
            login.Headers.Add("X-XSRF-TOKEN", token);
            using var res = await a.SendAsync(login);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Remember(jar, res);
        }
        var before = await CountRevocationsAsync();

        Assert.Throws<ArgumentException>(() => DataProtectionMaintenance.RevokeAll(hostA.Services, " ", TimeProvider.System));
        var newKey = DataProtectionMaintenance.RevokeAll(hostA.Services, "IT: suspected key exposure (synthetic)", TimeProvider.System);
        Assert.NotEqual(Guid.Empty, newKey);
        Assert.Equal(before + 1, await CountRevocationsAsync());   // recorded in the append-only ring with its reason

        // A freshly started instance (as after the runbook's restart) refuses the old session cookie ...
        using var hostB = new ApiHost(pg);
        using var b = RawClient(hostB);
        using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/me"))
        {
            me.Headers.Add("Cookie", CookieHeader(jar));
            using var res = await b.SendAsync(me);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
        // ... and a new sign-in works with the new key.
        var jar2 = new Dictionary<string, string>();
        var t2 = await CsrfAsync(b, jar2);
        using (var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/dev-login") { Content = JsonContent.Create(new { email = "dp-revoke@example.test", name = "DP" }) })
        {
            login.Headers.Add("Cookie", CookieHeader(jar2));
            login.Headers.Add("X-XSRF-TOKEN", t2);
            using var res = await b.SendAsync(login);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Remember(jar2, res);
        }
        using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/me"))
        {
            me.Headers.Add("Cookie", CookieHeader(jar2));
            using var res = await b.SendAsync(me);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
    }

    private async Task<long> CountRevocationsAsync()
    {
        await using var conn = new NpgsqlConnection(pg.AdminDbConnectionString);
        return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM app.dataprotection_keys WHERE xml LIKE '<revocation%'");
    }

    [Fact]
    public async Task Session_and_antiforgery_survive_across_api_instances_with_encrypted_key_ring()
    {
        // Two independent API processes (separate DI containers, no shared memory) over the same database.
        using var hostA = new ApiHost(pg);
        using var hostB = new ApiHost(pg);
        using var a = RawClient(hostA);
        using var b = RawClient(hostB);
        var jar = new Dictionary<string, string>();

        var token = await CsrfAsync(a, jar);
        using (var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/dev-login") { Content = JsonContent.Create(new { email = "dp-shared@example.test", name = "DP" }) })
        {
            login.Headers.Add("Cookie", CookieHeader(jar));
            login.Headers.Add("X-XSRF-TOKEN", token);
            using var res = await a.SendAsync(login);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Remember(jar, res);
        }
        token = await CsrfAsync(a, jar); // identity-bound antiforgery token issued by instance A

        // Instance B reads the session cookie issued by A ...
        using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/me"))
        {
            me.Headers.Add("Cookie", CookieHeader(jar));
            using var res = await b.SendAsync(me);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("dp-shared@example.test", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString());
        }
        // ... and accepts A's antiforgery token, while a forged token is still refused.
        using (var forged = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            forged.Headers.Add("Cookie", CookieHeader(jar));
            forged.Headers.Add("X-XSRF-TOKEN", "forged");
            using var res = await b.SendAsync(forged);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logout.Headers.Add("Cookie", CookieHeader(jar));
            logout.Headers.Add("X-XSRF-TOKEN", token);
            using var res = await b.SendAsync(logout);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // The key ring is stored wrapped by the master key: no plaintext key material in the database.
        await using var conn = new NpgsqlConnection(pg.AdminDbConnectionString);
        var rows = (await conn.QueryAsync<string>("SELECT xml FROM app.dataprotection_keys")).ToList();
        var keyRows = rows.Where(x => x.StartsWith("<key ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(keyRows);
        Assert.All(keyRows, x => Assert.Contains("<invoiceosEncryptedKey", x, StringComparison.Ordinal));
        // Revocation records (no key material) are the only other element kind.
        Assert.All(rows.Except(keyRows), x => Assert.StartsWith("<revocation ", x, StringComparison.Ordinal));
        Assert.All(rows, x => Assert.DoesNotContain("<value>", x, StringComparison.Ordinal));
        // The application role can append but never rewrite or delete keys.
        await using var app = new NpgsqlConnection(pg.AppConnectionString);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteAsync("DELETE FROM app.dataprotection_keys"));
        Assert.Equal("42501", ex.SqlState);
    }
}
