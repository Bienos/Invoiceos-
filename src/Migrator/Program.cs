using InvoiceOS.Infrastructure.Database;
using System.Globalization;
using Microsoft.Extensions.Configuration;

// Deployment-time database tool. Runs as a one-shot task in the deploy pipeline (never inside the API/Worker processes):
//   bootstrap-roles  creates/updates the runtime roles (administrative identity; once per environment or on password rotation)
//   migrate          applies embedded, checksummed migrations as invoiceos_owner (idempotent; refuses modified migrations)
// Configuration comes from environment variables (populated from the secret manager), e.g. Database__Owner, Bootstrap__AdminConnectionString,
// Bootstrap__Passwords__App. Nothing is read from the repository and no secret or connection string is printed.
var command = args.FirstOrDefault();
var cfg = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args.Skip(1).ToArray()).Build();
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));

try
{
    switch (command)
    {
        case "bootstrap-roles":
        {
            var admin = Required(cfg, "Bootstrap:AdminConnectionString");
            var p = cfg.GetSection("Bootstrap:Passwords");
            var pw = new RolePasswords(Pw(p, "Owner"), Pw(p, "App"), Pw(p, "Worker"), Pw(p, "GatewayRead"), Pw(p, "GatewayWrite"), Pw(p, "Simulator"));
            await RoleBootstrapper.BootstrapAsync(admin, pw, cts.Token);
            Console.WriteLine("Roles bootstrapped: invoiceos_owner, invoiceos_app, invoiceos_worker, invoiceos_gw_read, invoiceos_gw_write, invoiceos_sim.");
            return 0;
        }
        case "migrate":
        {
            var applied = await MigrationRunner.MigrateAsync(Required(cfg, "Database:Owner"), cts.Token);
            foreach (var m in applied) Console.WriteLine($"{(m.AppliedNow ? "applied " : "present ")} {m.Name} sha256={m.Sha256[..12]}");
            Console.WriteLine($"Migrations: {applied.Count(m => m.AppliedNow)} applied, {applied.Count(m => !m.AppliedNow)} already present.");
            return 0;
        }
        // KSeF outage declarations (runbook §7): four-eyes, the database refuses a decision by the proposer.
        case "outage-propose":
        {
            var id = await OutageOperations.ProposeAsync(Required(cfg, "Database:Owner"), Required(cfg, "mode"), DateOnly.Parse(Required(cfg, "start"), CultureInfo.InvariantCulture),
                cfg["end"] is { Length: > 0 } e ? DateOnly.Parse(e, CultureInfo.InvariantCulture) : null, cfg["total-failure"] == "true",
                Required(cfg, "reference"), Required(cfg, "environment"), Required(cfg, "operator"), cts.Token);
            Console.WriteLine($"Proposed outage declaration {id} (PENDING). A second operator must run: outage-approve --id {id} --operator <name>");
            return 0;
        }
        case "outage-approve":
        case "outage-reject":
        {
            var status = await OutageOperations.DecideAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")), Required(cfg, "operator"),
                command == "outage-approve", cts.Token);
            Console.WriteLine($"Outage declaration {cfg["id"]}: {status}.");
            return 0;
        }
        case "outage-close":
        {
            await OutageOperations.CloseAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")),
                DateOnly.Parse(Required(cfg, "end"), CultureInfo.InvariantCulture), Required(cfg, "operator"), cts.Token);
            Console.WriteLine($"Outage declaration {cfg["id"]} closed on {cfg["end"]}.");
            return 0;
        }
        case "outage-list":
        {
            foreach (var o in await OutageOperations.ListAsync(Required(cfg, "Database:Owner"), cts.Token))
                Console.WriteLine($"{o.Id} {o.Status,-8} {o.Environment,-4} {o.Mode,-21} {o.StartDate:yyyy-MM-dd}..{(o.EndDate is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "open"),-10} by {o.EnteredBy}/{o.ApprovedBy ?? "-"} {o.OfficialReference}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Usage: InvoiceOS.Migrator bootstrap-roles | migrate | outage-propose --mode M --start YYYY-MM-DD [--end D] [--total-failure true] --reference URL --environment E --operator NAME | outage-approve|outage-reject --id ID --operator NAME | outage-close --id ID --end D --operator NAME | outage-list");
            return 2;
    }
}
catch (Exception ex) when (ex is InvalidOperationException or FormatException or Npgsql.NpgsqlException)
{
    // Message only: Npgsql messages do not contain passwords; connection strings are never printed.
    Console.Error.WriteLine($"{command} failed: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static string Required(IConfiguration cfg, string key) =>
    cfg[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is not configured.");

static string Pw(IConfigurationSection s, string role) =>
    s[role] is { Length: >= 16 } v ? v : throw new InvalidOperationException($"Bootstrap:Passwords:{role} is missing or shorter than 16 characters.");
