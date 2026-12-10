using System.Text.Json.Serialization;
using InvoiceOS.Api.Endpoints;
using InvoiceOS.Api.Http;
using InvoiceOS.Api.Security;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Database;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 2 * 1024 * 1024; // default for JSON; upload endpoints raise it explicitly
});
builder.Services.Configure<FormOptions>(f =>
{
    f.MultipartBodyLengthLimit = 210L * 1024 * 1024;
    f.ValueCountLimit = 64;
});

builder.Services.AddInvoiceOsInfrastructure(builder.Configuration, DbRole.App);
builder.Services.AddInvoiceOsDataProtection(); // shared, master-key-encrypted key ring for cookies and antiforgery
var auth = builder.AddInvoiceOsAuth();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<RequestScope>();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ErrorHandler>();
builder.Services.ConfigureHttpJsonOptions(j =>
{
    j.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    j.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    j.SerializerOptions.MaxDepth = 32;
});
builder.Services.AddOpenApi("v1", o =>
{
    o.AddDocumentTransformer((doc, _, _) =>
    {
        doc.Info.Title = "InvoiceOS API";
        doc.Info.Version = "drop-one";
        doc.Info.Description = "Same-origin BFF API. Cookie session + X-XSRF-TOKEN header for state-changing requests. Monetary values are JSON numbers " +
            "with an exact decimal representation (format: decimal); clients display them and send them back verbatim and never compute money with floating point.";
        return Task.CompletedTask;
    });
    o.AddSchemaTransformer((schema, ctx, _) =>
    {
        var t = ctx.JsonTypeInfo.Type;
        if (t == typeof(decimal) || t == typeof(decimal?)) schema.Format = "decimal";
        return Task.CompletedTask;
    });
});
builder.Services.Configure<ForwardedHeadersOptions>(f =>
{
    f.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Trusted proxies are configured per environment (ALB subnets in AWS); none are trusted by default.
    f.KnownIPNetworks.Clear();
    f.KnownProxies.Clear();
    foreach (var cidr in builder.Configuration.GetSection("Http:TrustedProxyNetworks").Get<string[]>() ?? [])
        f.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
});

builder.Services.Configure<StaticFileOptions>(o => o.OnPrepareResponse = f =>
{
    // index.html must be revalidated so a deploy takes effect; Vite's content-hashed assets are immutable.
    if (f.File.Name.Equals("index.html", StringComparison.Ordinal)) f.Context.Response.Headers.CacheControl = "no-cache";
    else if (f.Context.Request.Path.StartsWithSegments("/assets")) f.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
});

var app = builder.Build();

// Production refuses development-grade key material (envelope keys must be wrapped by a KMS-backed provider) and test-only timing.
ProductionGuards.Enforce(app.Services, app.Environment);
if (args.Length > 0 && args[0] == DataProtectionMaintenance.RevokeCommand)
{
    if (args.Length != 2) { Console.Error.WriteLine($"usage: {DataProtectionMaintenance.RevokeCommand} \"reason\""); return 2; }
    var keyId = DataProtectionMaintenance.RevokeAll(app.Services, args[1], TimeProvider.System);
    Console.WriteLine($"All Data Protection keys revoked; new key {keyId}. Restart every API instance now.");
    return 0;
}

app.UseForwardedHeaders();
app.UseInvoiceOsSecurityHeaders();
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment() && auth.SecureCookies) app.UseHsts();
app.UseDefaultFiles();
app.UseStaticFiles(); // options registered in DI so MapFallbackToFile (SPA deep links) uses the same caching rules
app.UseAuthentication();
app.UseInvoiceOsRequestProtection(auth);
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).AllowAnonymous().ExcludeFromDescription();
app.MapGet("/health/ready", async (Db db, CancellationToken ct) =>
{
    try
    {
        await db.RunSystemAsync(async (c, tx) => await Dapper.SqlMapper.ExecuteScalarAsync<int>(c, new Dapper.CommandDefinition("SELECT 1", null, tx, cancellationToken: ct)), ct);
        return Results.Ok(new { status = "ready" });
    }
    catch (Npgsql.NpgsqlException)
    {
        return Results.Json(new { status = "database_unavailable" }, statusCode: 503);
    }
}).AllowAnonymous().ExcludeFromDescription();

if (!app.Environment.IsProduction() || app.Configuration.GetValue<bool>("Http:ExposeOpenApi"))
    app.MapOpenApi("/api/openapi/{documentName}.json").AllowAnonymous();

app.MapAuthEndpoints(auth);
app.MapOfficeEndpoints();
app.MapConnectEndpoints();
app.MapGuardEndpoints();
app.MapAutomateEndpoints();
app.MapBillingEndpoints();
app.MapPlatformEndpoints();
app.Map("/api/{**rest}", () => Results.Problem(statusCode: 404, title: "Nie znaleziono.")).ExcludeFromDescription();
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();
return 0;

public partial class Program;
