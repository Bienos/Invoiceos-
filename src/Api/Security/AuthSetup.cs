using System.Security.Claims;
using System.Threading.RateLimiting;
using InvoiceOS.Api.Http;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Features.Organization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace InvoiceOS.Api.Security;

public sealed class AuthOptions
{
    /// <summary>"Oidc" (managed provider, default) or "Dev" (local development/testing only; refused in any other environment).</summary>
    public string Mode { get; set; } = "Oidc";
    public string? Authority { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public bool RequireHttpsMetadata { get; set; } = true;
    /// <summary>Require a multi-factor authentication method reference (amr) from the identity provider.</summary>
    public bool RequireMfa { get; set; } = true;
    public string[] MfaAmrValues { get; set; } = ["otp", "mfa", "hwk", "swk", "webauthn"];
    /// <summary>Secure cookies with the __Host- prefix. Only local HTTP development may turn this off.</summary>
    public bool SecureCookies { get; set; } = true;
    public int SessionHours { get; set; } = 10;
    /// <summary>Public origin of the SPA/BFF (scheme://host[:port]); unsafe requests from other origins are rejected.</summary>
    public string? PublicOrigin { get; set; }
}

public static class AuthSetup
{
    public const string Cookie = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string Oidc = OpenIdConnectDefaults.AuthenticationScheme;

    public static AuthOptions AddInvoiceOsAuth(this WebApplicationBuilder b)
    {
        var o = b.Configuration.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
        var devAllowed = b.Environment.IsDevelopment() || b.Environment.IsEnvironment("Testing");
        if (o.Mode == "Dev" && !devAllowed) throw new InvalidOperationException("Auth:Mode=Dev is only allowed in Development/Testing.");
        if (!o.SecureCookies && !devAllowed) throw new InvalidOperationException("Insecure cookies are only allowed in Development/Testing.");
        if (o.Mode != "Dev" && (string.IsNullOrWhiteSpace(o.Authority) || string.IsNullOrWhiteSpace(o.ClientId)))
            throw new InvalidOperationException("Auth:Authority and Auth:ClientId are required for OIDC.");
        if (!devAllowed && !o.RequireMfa) throw new InvalidOperationException("MFA may only be disabled in Development/Testing.");
        b.Services.AddSingleton(o);

        var auth = b.Services.AddAuthentication(x =>
        {
            x.DefaultScheme = Cookie;
            x.DefaultChallengeScheme = o.Mode == "Dev" ? Cookie : Oidc;
        });
        auth.AddCookie(Cookie, c =>
        {
            c.Cookie.Name = o.SecureCookies ? "__Host-ios" : "ios";
            c.Cookie.HttpOnly = true;
            c.Cookie.SecurePolicy = o.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            c.Cookie.SameSite = SameSiteMode.Lax; // Lax is required for the OIDC code-flow redirect back to the BFF
            c.Cookie.Path = "/";
            c.ExpireTimeSpan = TimeSpan.FromHours(SessionHoursOf(o));
            c.SlidingExpiration = false;
            c.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
            // Server-side session check (migration 0021) on every API request: a revoked, expired or disabled-user session is
            // rejected even if the cookie itself is still valid (copied cookie after logout). Static SPA files carry no data.
            c.Events.OnValidatePrincipal = async ctx =>
            {
                if (!ctx.Request.Path.StartsWithSegments("/api")) return;
                var p = ctx.Principal;
                if (!Guid.TryParse(p?.FindFirstValue(ClaimNames.SessionId), out var sid) || !Guid.TryParse(p?.FindFirstValue(ClaimNames.UserId), out var uid)
                    || !await ctx.HttpContext.RequestServices.GetRequiredService<IdentityService>().SessionActiveAsync(sid, uid, ctx.HttpContext.RequestAborted))
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(Cookie);
                }
            };
            c.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        if (o.Mode != "Dev")
        {
            auth.AddOpenIdConnect(Oidc, x =>
            {
                x.Authority = o.Authority;
                x.ClientId = o.ClientId;
                x.ClientSecret = o.ClientSecret;
                x.RequireHttpsMetadata = o.RequireHttpsMetadata;
                x.ResponseType = OpenIdConnectResponseType.Code;
                x.UsePkce = true;
                x.SaveTokens = false;
                x.GetClaimsFromUserInfoEndpoint = false;
                x.MapInboundClaims = false;
                x.CallbackPath = "/api/auth/callback";
                x.SignedOutCallbackPath = "/api/auth/signout-callback";
                x.Scope.Clear();
                x.Scope.Add("openid");
                x.Scope.Add("profile");
                x.Scope.Add("email");
                x.CorrelationCookie.SecurePolicy = o.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                x.NonceCookie.SecurePolicy = o.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                if (!o.SecureCookies)
                {
                    // Development/Testing over plain HTTP only (enforced above). The handler's default SameSite=None (needed for a
                    // cross-site form_post callback) requires Secure, so browsers drop these cookies over HTTP and the callback fails
                    // with "Correlation failed". The local IdP and BFF are same-site (localhost), so Lax still reaches the callback.
                    // With secure cookies (every other environment) the defaults stay: SameSite=None; Secure.
                    x.CorrelationCookie.SameSite = SameSiteMode.Lax;
                    x.NonceCookie.SameSite = SameSiteMode.Lax;
                }
                x.Events.OnTokenValidated = async ctx =>
                {
                    var p = ctx.Principal!;
                    var iss = p.FindFirstValue("iss") ?? o.Authority!;
                    var sub = p.FindFirstValue("sub");
                    var amr = p.FindAll("amr").Select(c => c.Value).ToList();
                    var mfa = amr.Any(a => o.MfaAmrValues.Contains(a, StringComparer.OrdinalIgnoreCase));
                    if (o.RequireMfa && !mfa) { ctx.Fail("MFA_REQUIRED"); return; }
                    if (string.IsNullOrEmpty(sub)) { ctx.Fail("IDENTITY_INVALID"); return; }
                    // Invitations are bound to an e-mail address, so only provider-verified addresses are accepted.
                    if (!string.Equals(p.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(p.FindFirstValue("email")))
                    { ctx.Fail("EMAIL_NOT_VERIFIED"); return; }
                    var identity = ctx.HttpContext.RequestServices.GetRequiredService<IdentityService>();
                    var (uid, disabled) = await identity.EnsureUserAsync(iss, sub, p.FindFirstValue("email") ?? "", p.FindFirstValue("name") ?? "", ctx.HttpContext.RequestAborted);
                    if (disabled) { ctx.Fail("USER_DISABLED"); return; }
                    var sid = await identity.OpenSessionAsync(uid, SessionHoursOf(o), ctx.HttpContext.RequestAborted);
                    if (sid is null) { ctx.Fail("USER_DISABLED"); return; }
                    ctx.Principal = BuildPrincipal(uid, iss, sub, p.FindFirstValue("name") ?? p.FindFirstValue("email") ?? "", mfa, Oidc, sid.Value);
                };
                x.Events.OnRemoteFailure = ctx =>
                {
                    ctx.HandleResponse();
                    var code = ctx.Failure?.Message is "MFA_REQUIRED" or "USER_DISABLED" or "EMAIL_NOT_VERIFIED" ? ctx.Failure.Message : "LOGIN_FAILED";
                    ctx.Response.Redirect("/login?error=" + code);
                    return Task.CompletedTask;
                };
            });
        }

        b.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(Cookie).RequireAuthenticatedUser().RequireClaim(ClaimNames.UserId).Build());

        b.Services.AddAntiforgery(a =>
        {
            a.HeaderName = "X-XSRF-TOKEN";
            a.Cookie.Name = o.SecureCookies ? "__Host-ios-af" : "ios-af";
            a.Cookie.SecurePolicy = o.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            a.Cookie.SameSite = SameSiteMode.Strict;
            a.Cookie.HttpOnly = true;
        });

        b.Services.AddRateLimiter(r =>
        {
            r.RejectionStatusCode = 429;
            r.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                if (!ctx.Request.Path.StartsWithSegments("/api")) return RateLimitPartition.GetNoLimiter("static");
                var key = ctx.User.FindFirstValue(ClaimNames.UserId) ?? "ip:" + ctx.Connection.RemoteIpAddress;
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
            r.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter("auth:" + ctx.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            r.AddPolicy("upload", ctx => RateLimitPartition.GetFixedWindowLimiter("up:" + (ctx.User.FindFirstValue(ClaimNames.UserId) ?? ctx.Connection.RemoteIpAddress?.ToString()),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            r.AddPolicy("webhook", ctx => RateLimitPartition.GetFixedWindowLimiter("wh:" + ctx.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return o;
    }

    public static int SessionHoursOf(AuthOptions o) => Math.Clamp(o.SessionHours, 1, 24);

    public static ClaimsPrincipal BuildPrincipal(Guid userId, string issuer, string subject, string name, bool mfa, string authType, Guid sessionId)
    {
        var id = new ClaimsIdentity(
        [
            new Claim(ClaimNames.UserId, userId.ToString()),
            new Claim(ClaimNames.Issuer, issuer),
            new Claim(ClaimNames.Subject, subject),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, name.Length > 200 ? name[..200] : name),
            new Claim(ClaimNames.Mfa, mfa ? "1" : "0"),
            new Claim(ClaimNames.SessionId, sessionId.ToString()),
        ], authType, ClaimTypes.Name, ClaimTypes.Role);
        return new ClaimsPrincipal(id);
    }

    /// <summary>CSRF and origin checks for every state-changing /api request (signed webhooks excepted), plus API cache/security headers.</summary>
    /// <summary>Strict same-origin Content-Security-Policy for the SPA: no inline script or style, no data: URLs, no framing.</summary>
    public const string ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; " +
                                                "manifest-src 'self'; worker-src 'none'; frame-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    /// <summary>Security headers on every response (static SPA files, API results and error responses). Registered first and applied
    /// when the response starts, so neither the static file middleware nor the exception handler can produce a response without them.</summary>
    public static IApplicationBuilder UseInvoiceOsSecurityHeaders(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        ctx.Response.OnStarting(static state =>
        {
            var c = (HttpContext)state;
            var h = c.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h.XFrameOptions = "DENY";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            h.ContentSecurityPolicy = ContentSecurityPolicy;
            if (c.Request.Path.StartsWithSegments("/api")) h.CacheControl = "no-store";
            return Task.CompletedTask;
        }, ctx);
        await next();
    });

    public static IApplicationBuilder UseInvoiceOsRequestProtection(this IApplicationBuilder app, AuthOptions o) => app.Use(async (ctx, next) =>
    {
        var req = ctx.Request;
        if (req.Path.StartsWithSegments("/api"))
        {
            var unsafeMethod = !(HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method) || HttpMethods.IsOptions(req.Method));
            if (unsafeMethod && !req.Path.StartsWithSegments("/api/webhooks"))
            {
                var origin = req.Headers.Origin.ToString();
                var expected = o.PublicOrigin ?? $"{req.Scheme}://{req.Host}";
                if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase))
                    throw new AppException(AppErrorKind.Forbidden, "ORIGIN_REJECTED", "Żądanie z niedozwolonego źródła.");
                if (req.Path.StartsWithSegments("/api/auth/callback")) { await next(); return; }
                await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx);
            }
        }
        await next();
    });

    public static void MapAuthEndpoints(this WebApplication app, AuthOptions o)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth").RequireRateLimiting("auth");

        g.MapGet("/csrf", (HttpContext ctx, IAntiforgery af) => new CsrfToken(af.GetAndStoreTokens(ctx).RequestToken!)).AllowAnonymous();

        g.MapGet("/login", (string? returnUrl) =>
        {
            var target = returnUrl is { Length: > 0 and < 500 } && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal) && !returnUrl.Contains('\\')
                ? returnUrl : "/";
            return o.Mode == "Dev" ? Results.Redirect("/login?dev=1") : Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [Oidc]);
        }).AllowAnonymous().ExcludeFromDescription();

        g.MapPost("/logout", async (HttpContext ctx, IdentityService identity, CancellationToken ct) =>
        {
            if (Guid.TryParse(ctx.User.FindFirstValue(ClaimNames.SessionId), out var sid) && Guid.TryParse(ctx.User.FindFirstValue(ClaimNames.UserId), out var uid))
                await identity.RevokeSessionAsync(sid, uid, ct);
            await ctx.SignOutAsync(Cookie);
            return new Ack();
        }).AllowAnonymous();

        // Ends every session of the signed-in user (all browsers/devices), e.g. after a lost laptop or a suspected cookie theft.
        g.MapPost("/logout-all", async (HttpContext ctx, IdentityService identity, CancellationToken ct) =>
        {
            var uid = Guid.Parse(ctx.User.FindFirstValue(ClaimNames.UserId)!);
            var revoked = await identity.RevokeAllSessionsAsync(uid, "LOGOUT_ALL", ct);
            await ctx.SignOutAsync(Cookie);
            return new RevokedSessions(revoked);
        });

        g.MapGet("/session", (HttpContext ctx) => new SessionInfo(ctx.User.Identity?.IsAuthenticated == true && ctx.User.HasClaim(c => c.Type == ClaimNames.UserId),
            o.Mode, ctx.User.FindFirstValue(ClaimTypes.Name), ctx.User.FindFirstValue(ClaimNames.Mfa) == "1")).AllowAnonymous();

        if (o.Mode == "Dev")
        {
            // Local development and automated tests only (refused at startup elsewhere). Synthetic identities, no password.
            g.MapPost("/dev-login", async (DevLogin req, HttpContext ctx, IdentityService identity, CancellationToken ct) =>
            {
                var email = (req.Email ?? "").Trim().ToLowerInvariant();
                if (email.Length is < 3 or > 200 || !email.Contains('@', StringComparison.Ordinal)) throw AppException.Invalid("EMAIL_INVALID", "Podaj adres e-mail.");
                var (uid, disabled) = await identity.EnsureUserAsync("dev-local", email, email, req.Name ?? email, ct);
                if (disabled) throw new AppException(AppErrorKind.Forbidden, "USER_DISABLED", "Konto jest zablokowane.");
                var sid = await identity.OpenSessionAsync(uid, SessionHoursOf(o), ct)
                    ?? throw new AppException(AppErrorKind.Forbidden, "USER_DISABLED", "Konto jest zablokowane.");
                await ctx.SignInAsync(Cookie, BuildPrincipal(uid, "dev-local", email, req.Name ?? email, mfa: false, "Dev", sid));
                return new IdResponse(uid);
            }).AllowAnonymous();
        }
    }
}

public sealed record CsrfToken(string Token);
public sealed record SessionInfo(bool Authenticated, string Mode, string? Name, bool Mfa);
public sealed record DevLogin(string? Email, string? Name);
public sealed record RevokedSessions(int Revoked);
