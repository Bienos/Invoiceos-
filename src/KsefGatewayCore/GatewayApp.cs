using Dapper;
using InvoiceOS.KsefContracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InvoiceOS.KsefGateway;

/// <summary>Builds a gateway process. Read and write gateways share this code but run as separate deployments with separate database roles,
/// HMAC secrets, sealing keys and network policies.</summary>
public static class GatewayApp
{
    public static WebApplication Build(GatewayKind kind, string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var options = builder.Configuration.GetSection("Gateway").Get<GatewayHostOptions>() ?? new GatewayHostOptions();
        options.Validate(kind);
        GatewayDapper.Ensure();

        // Never log request URIs of package downloads (pre-signed) or SDK payloads.
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.Logging.AddFilter("KSeF", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

        var s = builder.Services;
        s.AddSingleton(options);
        s.AddSingleton(new GatewayIdentity(kind));
        s.TryAddSingleton(TimeProvider.System);
        s.AddSingleton(_ => new SealingKeyRing(options.CredentialKeys, options.ActiveCredentialKeyRef!));
        s.AddSingleton(_ => new ScopedDb(NpgsqlDataSource.Create(options.Database!), "gw"));
        s.AddSingleton(sp => new GatewayDb(sp.GetRequiredService<ScopedDb>()));
        s.AddSingleton<CredentialVault>();
        s.AddSingleton<AdapterRouter>();
        s.AddHttpClient(SdkKsefAdapter.DownloadClientName, c => c.Timeout = TimeSpan.FromMinutes(5));
        s.AddSingleton<SdkKsefAdapter>();
        if (options.Allows("DEMO"))
            s.AddSingleton(sp => new DemoKsefSimulator(new ScopedDb(NpgsqlDataSource.Create(options.SimulatorDatabase!), "sim"), sp.GetRequiredService<TimeProvider>()));
        if (kind == GatewayKind.Write) s.AddHostedService<SessionCloser>();
        else s.AddHostedService<ExportPurger>();
        s.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNameCaseInsensitive = true);

        var app = builder.Build();
        app.UseGatewayPipeline(kind);
        return app;
    }
}

/// <summary>Write gateway: closes idle or near-expiry online sessions (closing lets KSeF produce the session UPO). A connection that was
/// revoked meanwhile cannot authenticate; its session is marked closed locally and left to expire in KSeF.</summary>
public sealed class SessionCloser(GatewayDb db, GatewayHostOptions options, AdapterRouter router, CredentialVault vault, ILogger<SessionCloser> log) : BackgroundService
{
    private sealed record Due(Guid TenantId, Guid CompanyId, Guid ConnectionId, int ConnectionEpoch, string ReferenceNumber, string Environment);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var due = (await db.Scoped.WithoutScopeAsync(conn => conn.QueryAsync<Due>(new CommandDefinition(
                    "SELECT tenant_id, company_id, connection_id, connection_epoch, reference_number, environment FROM gw.sessions_due_for_close(@idle, 50)",
                    new { idle = options.SessionIdleSeconds }, cancellationToken: stoppingToken)), stoppingToken)).ToList();
                foreach (var d in due)
                {
                    var c = new ConnectionRef(d.TenantId, d.CompanyId, d.ConnectionId, d.ConnectionEpoch);
                    try
                    {
                        var ctx = await db.RequireConnectionAsync(c, "KSEF_WRITE", stoppingToken);
                        await router.For(ctx).CloseSessionAsync(new GatewayCall(c, ctx, t => vault.LoadAsync(c, "KSEF_WRITE", t)), d.ReferenceNumber, stoppingToken);
                    }
                    catch (GatewayFault f) when (f.Status == 409)
                    {
                        await db.Scoped.InScopeAsync(d.TenantId, d.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE gw.write_sessions SET closed_at = now(), close_error = left(@code, 100) WHERE connection_id = @conn AND reference_number = @ref",
                            new { code = f.Code, conn = d.ConnectionId, @ref = d.ReferenceNumber }, tx)), stoppingToken);
                    }
                    catch (GatewayFault f)
                    {
                        log.LogWarning("Closing session failed with {Code}; will retry", f.Code);
                    }
                }
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException)
            {
                log.LogWarning("Session sweep skipped: {Type}", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}

/// <summary>Read gateway: deletes unpacked export payloads after their retention period.</summary>
public sealed class ExportPurger(GatewayDb db, ILogger<ExportPurger> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var n = await db.Scoped.WithoutScopeAsync(conn => conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT gw.purge_expired_exports()", cancellationToken: stoppingToken)), stoppingToken);
                if (n > 0) log.LogInformation("Purged {Count} expired export operations", n);
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException)
            {
                log.LogWarning("Export purge skipped: {Type}", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
