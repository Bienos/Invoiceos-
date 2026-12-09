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
ProductionGuards.Enforce(host.Services, builder.Environment); // same production checks as the API
host.Run();
return 0;
