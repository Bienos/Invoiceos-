using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Worker;

// Container health check: no host, no database, no configuration files; just the heartbeat written by the running loop.
if (args.Contains("--healthcheck")) return WorkerHealth.Check(Environment.GetEnvironmentVariable, DateTimeOffset.UtcNow);

// Background worker: claims jobs from the transactional queue (fenced leases) and runs the scheduler. One database role: invoiceos_worker.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddInvoiceOsInfrastructure(builder.Configuration, DbRole.Worker);
builder.Services.Configure<WorkerLoopOptions>(builder.Configuration.GetSection("Worker"));
builder.Services.AddHostedService<WorkerLoop>();
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
var host = builder.Build();
ProductionGuards.Enforce(host.Services, builder.Environment, requireAuditAnchor: true); // same production checks as the API
if (args.Length > 0 && args[0] == "--check-storage")
{
    // Post-restore blob/DB consistency check (runbook §3): read-only; exit 0 when consistent, 1 on missing or corrupted objects.
    var sample = 50;
    Guid? tenant = null;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--sample" && i + 1 < args.Length && int.TryParse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 100_000) { sample = n; i++; }
        else if (args[i] == "--tenant" && i + 1 < args.Length && Guid.TryParse(args[i + 1], out var t)) { tenant = t; i++; }
        else { Console.Error.WriteLine("usage: --check-storage [--sample N (0-100000, default 50)] [--tenant <office id>]"); return 2; }
    }
    var report = await host.Services.GetRequiredService<InvoiceOS.Infrastructure.Storage.StorageConsistencyCheck>().RunAsync(sample, tenant, CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
    return report.Ok ? 0 : 1;
}
if (args.Length > 0 && args[0] == "--verify-audit-anchors")
{
    // Compares every anchor in the external sink with the audit chain (runbook §3): read-only; exit 0 when consistent, 1 otherwise.
    Guid? tenant = null;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--tenant" && i + 1 < args.Length && Guid.TryParse(args[i + 1], out var t)) { tenant = t; i++; }
        else { Console.Error.WriteLine("usage: --verify-audit-anchors [--tenant <office id>]"); return 2; }
    }
    var anchors = host.Services.GetService<InvoiceOS.Infrastructure.Audit.AuditAnchorService>();
    if (anchors is null) { Console.Error.WriteLine("No audit anchor sink configured (Platform:AuditAnchorBucket or Platform:AuditAnchorDirectory)."); return 2; }
    var anchorReport = await anchors.VerifyAsync(tenant, CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(anchorReport, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
    return anchorReport.Ok ? 0 : 1;
}
host.Run();
return 0;
