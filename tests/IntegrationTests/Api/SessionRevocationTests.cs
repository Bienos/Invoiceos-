using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>Server-side session revocation (threat model F-10): a cookie copied before logout, a session revoked by
/// "log out everywhere" and a session of a disabled account are all refused, although the cookie itself is still
/// cryptographically valid and unexpired.</summary>
public sealed class SessionRevocationTests(PostgresFixture pg)
{
    private sealed class Jar
    {
        public Dictionary<string, string> Cookies { get; } = new();
        public Jar Copy() { var j = new Jar(); foreach (var kv in Cookies) j.Cookies[kv.Key] = kv.Value; return j; }
        public string Header => string.Join("; ", Cookies.Where(kv => kv.Value.Length > 0).Select(kv => kv.Key + "=" + kv.Value));
        public void Remember(HttpResponseMessage res)
        {
            if (!res.Headers.TryGetValues("Set-Cookie", out var values)) return;
            foreach (var v in values)
            {
                var pair = v.Split(';', 2)[0].Split('=', 2);
                Cookies[pair[0]] = pair[1];
            }
        }
    }

    private static HttpClient Raw(ApiHost host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost") });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient c, Jar jar, HttpMethod m, string url, object? body = null, string? csrf = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (jar.Header.Length > 0) req.Headers.Add("Cookie", jar.Header);
        if (csrf is not null) req.Headers.Add("X-XSRF-TOKEN", csrf);
        var res = await c.SendAsync(req);
        jar.Remember(res);
        return res;
    }

    private static async Task<string> CsrfAsync(HttpClient c, Jar jar)
    {
        using var res = await SendAsync(c, jar, HttpMethod.Get, "/api/auth/csrf");
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private static async Task<(Jar Jar, string Csrf)> LoginAsync(HttpClient c, string email)
    {
        var jar = new Jar();
        var t = await CsrfAsync(c, jar);
        using (var res = await SendAsync(c, jar, HttpMethod.Post, "/api/auth/dev-login", new { email, name = email }, t))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (jar, await CsrfAsync(c, jar));
    }

    private static async Task<HttpStatusCode> MeAsync(HttpClient c, Jar jar)
    {
        using var res = await SendAsync(c, jar, HttpMethod.Get, "/api/me");
        return res.StatusCode;
    }

    [Fact]
    public async Task Cookie_copied_before_logout_is_refused_afterwards()
    {
        using var host = new ApiHost(pg);
        using var c = Raw(host);
        var (jar, csrf) = await LoginAsync(c, "sess-copy@example.test");
        var stolen = jar.Copy();
        Assert.Equal(HttpStatusCode.OK, await MeAsync(c, stolen));

        using (var res = await SendAsync(c, jar, HttpMethod.Post, "/api/auth/logout", new { }, csrf))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(c, stolen));
        // A second API instance (no shared memory) refuses it too: revocation lives in the database.
        using var host2 = new ApiHost(pg);
        using var c2 = Raw(host2);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(c2, stolen.Copy()));
    }

    [Fact]
    public async Task Logout_all_revokes_every_session_of_the_user_only()
    {
        using var host = new ApiHost(pg);
        using var c = Raw(host);
        var (laptop, laptopCsrf) = await LoginAsync(c, "sess-all@example.test");
        var (phone, _) = await LoginAsync(c, "sess-all@example.test");
        var (other, _) = await LoginAsync(c, "sess-bystander@example.test");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(c, phone));

        using (var res = await SendAsync(c, laptop, HttpMethod.Post, "/api/auth/logout-all", new { }, laptopCsrf))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var revoked = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revoked").GetInt32();
            Assert.True(revoked >= 2, $"revoked {revoked}");
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(c, phone));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(c, laptop));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(c, other)); // another user's session is untouched
    }

    [Fact]
    public async Task Logout_all_requires_csrf()
    {
        using var host = new ApiHost(pg);
        using var c = Raw(host);
        var (jar, _) = await LoginAsync(c, "sess-csrf@example.test");
        using (var res = await SendAsync(c, jar, HttpMethod.Post, "/api/auth/logout-all", new { }, "forged"))
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(c, jar));
    }

    [Fact]
    public async Task Disabling_the_account_ends_live_sessions_and_blocks_new_ones()
    {
        using var host = new ApiHost(pg);
        using var c = Raw(host);
        const string email = "sess-disabled@example.test";
        var (jar, _) = await LoginAsync(c, email);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(c, jar));

        await using (var conn = new NpgsqlConnection(pg.AdminDbConnectionString))
            Assert.Equal(1, await conn.ExecuteAsync("UPDATE app.users SET disabled_at = now() WHERE email = @email", new { email }));

        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(c, jar));
        var fresh = new Jar();
        var t = await CsrfAsync(c, fresh);
        using var res = await SendAsync(c, fresh, HttpMethod.Post, "/api/auth/dev-login", new { email, name = email }, t);
        Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Session_rows_are_not_readable_or_writable_by_the_app_role_directly()
    {
        await using var conn = new NpgsqlConnection(pg.AppConnectionString);
        await conn.OpenAsync();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteScalarAsync<long>("SELECT count(*) FROM app.user_sessions"));
        Assert.Equal("42501", ex.SqlState); // insufficient_privilege: only the SECURITY DEFINER functions touch the table
    }
}
