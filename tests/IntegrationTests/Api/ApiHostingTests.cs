using System.Net;
using InvoiceOS.Api.Security;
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
}
