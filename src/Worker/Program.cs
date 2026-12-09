using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Worker;

// Background worker: claims jobs from the transactional queue (fenced leases) and runs the scheduler. One database role: invoiceos_worker.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddInvoiceOsInfrastructure(builder.Configuration, DbRole.Worker);
builder.Services.Configure<WorkerLoopOptions>(builder.Configuration.GetSection("Worker"));
builder.Services.AddHostedService<WorkerLoop>();
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
var host = builder.Build();
ProductionGuards.Enforce(host.Services, builder.Environment); // same production checks as the API
host.Run();
