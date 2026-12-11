using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Organization;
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
            var pw = new RolePasswords(Pw(p, "Owner"), Pw(p, "App"), Pw(p, "Worker"), Pw(p, "GatewayRead"), Pw(p, "GatewayWrite"), Pw(p, "Simulator"),
                p["Backup"] is { Length: > 0 } ? Pw(p, "Backup") : null);
            await RoleBootstrapper.BootstrapAsync(admin, pw, cts.Token);
            Console.WriteLine("Roles bootstrapped: invoiceos_owner, invoiceos_app, invoiceos_worker, invoiceos_gw_read, invoiceos_gw_write, invoiceos_sim" +
                (pw.Backup is null ? "." : ", invoiceos_backup (read-only, BYPASSRLS)."));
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
        // Office erasure (runbook §9): four-eyes; approval freezes the office; the worker executes after the configured grace period.
        case "erasure-propose":
        {
            var id = await TenantErasureOperations.ProposeAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "office")),
                Required(cfg, "reason"), Required(cfg, "ticket"), Required(cfg, "operator"), cts.Token);
            Console.WriteLine($"Proposed erasure {id} (PENDING). A second operator must run: erasure-approve --id {id} --operator <name>");
            return 0;
        }
        case "erasure-approve":
        case "erasure-reject":
        {
            var status = await TenantErasureOperations.DecideAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")), Required(cfg, "operator"),
                command == "erasure-approve", cts.Token);
            Console.WriteLine(status == "APPROVED"
                ? $"Erasure {cfg["id"]}: APPROVED. The office is frozen now; the worker erases it after Platform:TenantErasureGraceDays (disabled while unset)."
                : $"Erasure {cfg["id"]}: {status}.");
            return 0;
        }
        case "erasure-cancel":
        {
            await TenantErasureOperations.CancelAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")), Required(cfg, "operator"), cts.Token);
            Console.WriteLine($"Erasure {cfg["id"]} cancelled. If it had been approved, the office stays frozen (kill switch) and members must be invited again.");
            return 0;
        }
        case "erasure-list":
        {
            foreach (var e in await TenantErasureOperations.ListAsync(Required(cfg, "Database:Owner"), cts.Token))
                Console.WriteLine($"{e.Id} {e.Status,-18} office={e.TenantId} {e.Reason,-16} ticket={e.Ticket} by {e.ProposedBy}/{e.DecidedBy ?? "-"} executed={(e.ExecutedAt is { } x ? x.ToString("u", CultureInfo.InvariantCulture) : "-")} blobs={e.BlobsErased?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
            return 0;
        }
        case "support-list":
        {
            foreach (var r in await SupportOperations.ListAsync(Required(cfg, "Database:Owner"), cfg["status"] is { Length: > 0 } st ? st : "OPEN", cts.Token))
                Console.WriteLine($"{r.Id} {r.Status,-8} {r.CreatedAt.ToString("u", CultureInfo.InvariantCulture)} office={r.TenantId} {r.Category,-14} read={(r.ReadByOperator ? "yes" : "no")} \"{r.Subject}\"");
            return 0;
        }
        case "support-open":
        {
            var r = await SupportOperations.OpenAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")), Required(cfg, "operator"), cts.Token);
            Console.WriteLine($"{r.Id} {r.Status} office={r.TenantId} {r.Category} {r.CreatedAt.ToString("u", CultureInfo.InvariantCulture)}");
            Console.WriteLine($"Subject: {r.Subject}");
            Console.WriteLine(r.Message);
            if (r.Answer is not null) Console.WriteLine($"--- answer ---{Environment.NewLine}{r.Answer}");
            Console.WriteLine("(This read was recorded in the office's audit log.)");
            return 0;
        }
        case "support-answer":
        {
            await SupportOperations.AnswerAsync(Required(cfg, "Database:Owner"), Guid.Parse(Required(cfg, "id")), Required(cfg, "operator"), Required(cfg, "answer"),
                bool.Parse(cfg["close"] ?? "false"), cts.Token);
            Console.WriteLine($"Support request {cfg["id"]} answered{(bool.Parse(cfg["close"] ?? "false") ? " and closed" : "")}.");
            return 0;
        }
        case "telemetry-report":
        {
            var days = int.Parse(cfg["days"] ?? "30", CultureInfo.InvariantCulture);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var lines = await TelemetryReport.BuildAsync(Required(cfg, "Database:Owner"), days, today, cts.Token);
            Console.WriteLine($"Aggregate product telemetry, {days} days to {today:yyyy-MM-dd} (counts only; no office, user or amount data)");
            foreach (var l in lines)
                Console.WriteLine($"  {l.Metric,-24} {l.Value,8}{(l.Gauge ? "  (latest value)" : "")}{(l.LastDay is { } d ? $"  last {d:yyyy-MM-dd}" : "")}");
            static string Pct(decimal? v) => v is { } x ? $"{x.ToString("0.0", CultureInfo.InvariantCulture)} %" : "n/a (no denominator)";
            Console.WriteLine("Same-window ratios (not cohorts):");
            Console.WriteLine($"  first_sync / office_created            {Pct(TelemetryReport.Ratio(lines, "first_sync", "office_created"))}");
            Console.WriteLine($"  first_recon / office_created           {Pct(TelemetryReport.Ratio(lines, "first_recon", "office_created"))}");
            Console.WriteLine($"  first_invoice / office_created         {Pct(TelemetryReport.Ratio(lines, "first_invoice", "office_created"))}");
            Console.WriteLine($"  subscription_activated / trial_started {Pct(TelemetryReport.Ratio(lines, "subscription_activated", "trial_started"))}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Usage: InvoiceOS.Migrator bootstrap-roles | migrate | erasure-propose --office ID --reason CONTRACT_ENDED|CUSTOMER_REQUEST --ticket REF --operator NAME | erasure-approve|erasure-reject|erasure-cancel --id ID --operator NAME | erasure-list | outage-propose --mode M --start YYYY-MM-DD [--end D] [--total-failure true] --reference URL --environment E --operator NAME | outage-approve|outage-reject --id ID --operator NAME | outage-close --id ID --end D --operator NAME | outage-list | telemetry-report [--days N] | support-list [--status OPEN|ANSWERED|CLOSED] | support-open --id ID --operator NAME | support-answer --id ID --operator NAME --answer TEXT [--close true]");
            return 2;
    }
}
catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentOutOfRangeException or Npgsql.NpgsqlException)
{
    // Message only: Npgsql messages do not contain passwords; connection strings are never printed.
    Console.Error.WriteLine($"{command} failed: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static string Required(IConfiguration cfg, string key) =>
    cfg[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is not configured.");

static string Pw(IConfigurationSection s, string role) =>
    s[role] is { Length: >= 16 } v ? v : throw new InvalidOperationException($"Bootstrap:Passwords:{role} is missing or shorter than 16 characters.");
