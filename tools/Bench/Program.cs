using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using Npgsql;

// InvoiceOS benchmark harness. Runs the real API and worker (Release builds, separate processes) against a dedicated
// PostgreSQL database and drives them only through the public HTTP API, with synthetic DEMO data:
//   1. neutral ERP import throughput at several sizes (default 1k / 10k / 100k records);
//   2. 100k FA(3) XML documents seeded through the manual XML import (ZIP, 10k per archive) - XML import throughput;
//   3. reconciliation of the 100k documents against 100k ERP records;
//   4. list latency with N concurrent sessions (default 20) over the 100k-document company: p50/p95/p99, throughput, errors;
// sampling API/worker RSS and CPU time. Results: JSON + Markdown.
// Usage: dotnet run -c Release --project tools/Bench -- --admin "<postgres admin cs>" --api <InvoiceOS.Api.dll> --worker <InvoiceOS.Worker.dll>
//        [--erp-sizes 1000,10000,100000] [--docs 100000] [--sessions 20] [--duration 60] [--warmup 10] [--out docs/perf]

var opt = Options.Parse(args);
var report = new Report { StartedUtc = DateTimeOffset.UtcNow, Machine = Machine.Describe() };
var work = Path.Combine(Path.GetTempPath(), "invoiceos-bench-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
Directory.CreateDirectory(work);

// ---------------------------------------------------------------- database
var dbName = "ios_bench_" + Guid.NewGuid().ToString("N")[..10];
var pw = new RolePasswords(Secret(), Secret(), Secret(), Secret(), Secret(), Secret());
await using (var c = new NpgsqlConnection(opt.Admin))
{
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand($"CREATE DATABASE {dbName}", c);
    await cmd.ExecuteNonQueryAsync();
    await using var v = new NpgsqlCommand("SHOW server_version", c);
    report.PostgresVersion = (string?)await v.ExecuteScalarAsync();
}
string With(string? user, string? pass)
{
    var b = new NpgsqlConnectionStringBuilder(opt.Admin) { Database = dbName, GssEncryptionMode = GssEncryptionMode.Disable };
    if (user is not null) { b.Username = user; b.Password = pass; }
    return b.ConnectionString;
}
await RoleBootstrapper.BootstrapAsync(With(null, null), pw);
await MigrationRunner.MigrateAsync(With("invoiceos_owner", pw.Owner));
Log($"database {dbName} ready");

// ---------------------------------------------------------------- processes
var masterKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
var blobs = Path.Combine(work, "blobs");
Directory.CreateDirectory(blobs);
var common = new Dictionary<string, string>
{
    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
    ["Platform__LocalMasterKey"] = masterKey,
    ["Platform__LocalMasterKeyRef"] = "local:bench",
    ["Platform__StorageRoot"] = blobs,
    ["Logging__LogLevel__Default"] = "Warning",
    ["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information",
};
var apiUrl = $"http://127.0.0.1:{opt.Port}";
// A stale API from an aborted run on the same port would answer health checks against another database: refuse to start.
using (var probe = new System.Net.Sockets.TcpClient())
{
    try { probe.Connect("127.0.0.1", opt.Port); throw new InvalidOperationException($"Port {opt.Port} is already in use; stop the previous run first."); }
    catch (System.Net.Sockets.SocketException) { }
}
using var api = Proc.Start("api", opt.Api, work, new(common)
{
    ["ASPNETCORE_ENVIRONMENT"] = "Development", // Dev sign-in (synthetic identities) is refused outside Development/Testing
    ["ASPNETCORE_URLS"] = apiUrl,
    ["Database__App"] = With("invoiceos_app", pw.App),
    ["Auth__Mode"] = "Dev",
    ["Auth__SecureCookies"] = "false",
    ["Auth__RequireMfa"] = "false",
});
using var worker = Proc.Start("worker", opt.Worker, work, new(common)
{
    ["DOTNET_ENVIRONMENT"] = "Development",
    ["Database__Worker"] = With("invoiceos_worker", pw.Worker),
});
using var sampler = new Sampler(api, worker);
AppDomain.CurrentDomain.UnhandledException += (_, _) => { api.Dispose(); worker.Dispose(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => { api.Dispose(); worker.Dispose(); };
await WaitReadyAsync(apiUrl);
Log("api and worker running");

try
{
    var owner = await Session.LoginAsync(apiUrl, "bench-owner@example.test");
    var office = (await owner.PostJsonAsync("/api/offices", new { name = "Biuro DEMO benchmark", nip = (string?)null, demo = true, planCode = "PRO" })).GetProperty("id").GetGuid();
    var companySeed = 9000;
    async Task<(Guid Id, string Nip)> NewCompanyAsync(string name)
    {
        var nip = Nip.Synthetic(companySeed++);
        var id = (await owner.PostJsonAsync($"/api/o/{office}/companies", new { name, nip, demo = true })).GetProperty("id").GetGuid();
        return (id, nip);
    }

    // ------------------------------------------------------------ 1. ERP neutral import throughput
    foreach (var n in opt.ErpSizes)
    {
        var (co, _) = await NewCompanyAsync($"Firma DEMO ERP {n}");
        var (csv, manifest) = Data.ErpPackage(n, matchPrefix: null, buyerNip: null);
        var r = await ImportAsync(owner, office, co, "ERP_NEUTRAL", "erp.csv", csv, manifest, $"erp_{n}");
        r.Records = n;
        report.Imports.Add(r);
    }

    // ------------------------------------------------------------ 2. 100k documents through the XML import (ZIP archives)
    var (docCo, docNip) = await NewCompanyAsync("Firma DEMO dokumenty");
    const int perZip = 10_000;
    for (var start = 0; start < opt.Docs; start += perZip)
    {
        var count = Math.Min(perZip, opt.Docs - start);
        var zip = Data.XmlZip(docNip, start, count);
        var r = await ImportAsync(owner, office, docCo, "MANUAL_XML", "faktury.zip", zip, null, $"xml_zip_{start / perZip + 1}");
        r.Records = count;
        report.Imports.Add(r);
    }

    // ------------------------------------------------------------ 3. reconciliation of 100k documents against 100k ERP records
    if (opt.Docs > 0)
    {
        var (csv, manifest) = Data.ErpPackage(opt.Docs, matchPrefix: "FV/XML/", buyerNip: docNip);
        var r = await ImportAsync(owner, office, docCo, "ERP_NEUTRAL", "erp.csv", csv, manifest, "erp_for_recon");
        r.Records = opt.Docs;
        report.Imports.Add(r);
        report.Recon = await ReconAsync(owner, office, docCo);
    }

    // ------------------------------------------------------------ 4. list latency, N concurrent sessions
    report.Latency = await LatencyAsync(apiUrl, owner, office, docCo, opt);
    report.DatabaseSize = await DbSizeAsync(With("invoiceos_owner", pw.Owner));
}
finally
{
    report.FinishedUtc = DateTimeOffset.UtcNow;
    report.Api = sampler.Summary(api);
    report.Worker = sampler.Summary(worker);
    Directory.CreateDirectory(opt.Out);
    var stamp = report.StartedUtc.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
    var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    await File.WriteAllTextAsync(Path.Combine(opt.Out, $"benchmark-{stamp}.json"), json);
    await File.WriteAllTextAsync(Path.Combine(opt.Out, $"benchmark-{stamp}.md"), Markdown.Render(report, opt));
    Log($"results written to {opt.Out}/benchmark-{stamp}.*");
    if (api.Exited || worker.Exited) Log("WARNING: a process exited during the run; see logs in " + work);
}
// A run with failed requests measures error paths, not the product: report it loudly and fail so it is never published as a result.
if (report.Latency is { Errors: > 0 } l)
{
    Log($"INVALID RUN: {l.Errors} failed requests during the latency phase (see status counts); do not use these numbers.");
    return 2;
}
return 0;

static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
static void Log(string m) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {m}");

static async Task WaitReadyAsync(string url)
{
    using var h = new HttpClient();
    for (var i = 0; i < 120; i++)
    {
        try { if ((await h.GetAsync(url + "/health/ready")).IsSuccessStatusCode) return; } catch (HttpRequestException) { }
        await Task.Delay(500);
    }
    throw new InvalidOperationException("API did not become ready.");
}

async Task<ImportResult> ImportAsync(Session s, Guid office, Guid co, string kind, string fileName, byte[] file, byte[]? manifest, string label)
{
    // The benchmark deliberately loads more documents into one office than any plan allows in a month (311k vs the PRO hard cap of
    // 108k). It measures capacity, not plan enforcement (covered by DocumentAllowance unit tests and integration tests), so the
    // synthetic benchmark office's monthly usage counter is reset before each import through the admin connection. Outside this tool
    // nothing resets the counter.
    await using (var admin = new NpgsqlConnection(With(null, null)))
    {
        await admin.OpenAsync();
        await using var reset = new NpgsqlCommand("UPDATE app.usage_monthly SET documents_ingested = 0 WHERE tenant_id = @t", admin);
        reset.Parameters.AddWithValue("t", office);
        await reset.ExecuteNonQueryAsync();
    }
    sampler.BeginPhase(label);
    var sw = Stopwatch.StartNew();
    var id = await s.UploadAsync($"/api/o/{office}/c/{co}/imports", kind, fileName, file, manifest);
    var uploadMs = sw.Elapsed.TotalMilliseconds;
    JsonElement imp;
    while (true)
    {
        imp = (await s.GetJsonAsync($"/api/o/{office}/c/{co}/imports")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        var st = imp.GetProperty("status").GetString();
        if (st is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") break;
        if (sw.Elapsed > TimeSpan.FromMinutes(60)) throw new TimeoutException($"{label} did not finish in 60 minutes");
        await Task.Delay(250);
    }
    sw.Stop();
    var phase = sampler.EndPhase(label);
    var result = new ImportResult
    {
        Label = label, Kind = kind, FileBytes = file.LongLength, Status = imp.GetProperty("status").GetString()!,
        ErrorCode = imp.TryGetProperty("errorCode", out var e) ? e.GetString() : null,
        RowsAccepted = imp.TryGetProperty("rowsAccepted", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt64() : null,
        RowsRejected = imp.TryGetProperty("rowsRejected", out var rj) && rj.ValueKind == JsonValueKind.Number ? rj.GetInt64() : null,
        UploadMs = Math.Round(uploadMs), TotalSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2), Phase = phase,
    };
    Log($"{label}: {result.Status} accepted={result.RowsAccepted} rejected={result.RowsRejected} in {result.TotalSeconds:0.0}s (worker peak RSS {phase.WorkerPeakRssMb} MB)");
    return result;
}

async Task<ReconResult> ReconAsync(Session s, Guid office, Guid co)
{
    sampler.BeginPhase("recon");
    var sw = Stopwatch.StartNew();
    var run = await s.PostJsonAsync($"/api/o/{office}/c/{co}/recon-runs", new { periodFrom = Data.PeriodFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), periodTo = Data.PeriodTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
        idempotencyKey: "bench-recon");
    _ = run.GetProperty("id").GetGuid(); // job id: the run row is written by the worker when the run finishes
    JsonElement r;
    while (true)
    {
        var runs = (await s.GetJsonAsync($"/api/o/{office}/c/{co}/recon-runs")).EnumerateArray().ToList();
        if (runs.Count > 0) { r = runs[0]; break; }
        if (sw.Elapsed > TimeSpan.FromMinutes(60)) throw new TimeoutException("reconciliation did not finish in 60 minutes");
        await Task.Delay(500);
    }
    sw.Stop();
    var result = new ReconResult { Status = r.GetProperty("status").GetString()!, Findings = r.GetProperty("findingsCount").GetInt32(), TotalSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2), Phase = sampler.EndPhase("recon") };
    Log($"recon: {result.Status} findings={result.Findings} in {result.TotalSeconds:0.0}s");
    return result;
}

async Task<LatencyResult> LatencyAsync(string url, Session owner, Guid office, Guid co, Options o)
{
    // Each session is a distinct office member (Accountant, granted read + findings review on the measured company), added through
    // the product's own invitation flow, so per-user rate limits and authorization apply exactly as for real users.
    var sessions = new List<Session>();
    const long grant = (long)(Permission.DocumentsRead | Permission.FindingsReview);
    for (var i = 0; i < o.Sessions; i++)
    {
        var email = $"bench-user-{i:00}@example.test";
        var token = (await owner.PostJsonAsync($"/api/o/{office}/invitations",
            new { email, role = "Accountant", grants = new[] { new { companyId = co, permissions = grant } } })).GetProperty("token").GetString()!;
        var member = await Session.LoginAsync(url, email);
        await member.PostJsonAsync("/api/invitations/accept", new { token });
        sessions.Add(member);
    }
    Log($"{o.Sessions} distinct users signed in");
    var basePath = $"/api/o/{office}/c/{co}";
    // Request mix of the screens people keep open: first pages, filters, search, deep cursor paging, exceptions queue.
    var mix = new (string Name, Func<Session, Random, Task<(HttpStatusCode, string?)>> Run)[]
    {
        ("documents_first_page", (s, _) => s.TimedGetAsync($"{basePath}/documents?size=50")),
        ("documents_filtered", (s, rnd) => s.TimedGetAsync($"{basePath}/documents?size=50&direction=INCOMING&from=2026-11-{rnd.Next(1, 15):00}&to=2026-11-{rnd.Next(15, 31):00}")),
        ("documents_search", (s, rnd) => s.TimedGetAsync($"{basePath}/documents?size=50&search=" + Uri.EscapeDataString($"FV/XML/{rnd.Next(0, 99_999)}"))),
        ("documents_deep_page", async (s, rnd) =>
        {
            string? cursor = null;
            (HttpStatusCode, string?) last = default;
            for (var p = 0; p < 1 + rnd.Next(1, 6); p++)
            {
                last = await s.TimedGetAsync($"{basePath}/documents?size=50" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
                cursor = last.Item2;
                if (cursor is null) break;
            }
            return last;
        }),
        ("findings_queue", (s, _) => s.TimedGetAsync($"/api/o/{office}/findings?companyId={co}&size=50")),
        ("today", (s, _) => s.TimedGetAsync($"/api/o/{office}/today")),
    };
    sampler.BeginPhase("latency");
    var samples = new System.Collections.Concurrent.ConcurrentBag<(string Name, double Ms, int Status, bool Warmup)>();
    var started = Stopwatch.StartNew();
    var total = TimeSpan.FromSeconds(o.Warmup + o.Duration);
    var tasks = sessions.Select((s, i) => Task.Run(async () =>
    {
        var rnd = new Random(1000 + i);
        while (started.Elapsed < total)
        {
            var (name, run) = mix[rnd.Next(mix.Length)];
            var warm = started.Elapsed.TotalSeconds < o.Warmup;
            s.Timings.Clear();
            int status;
            try { status = (int)(await run(s, rnd)).Item1; }
            catch (HttpRequestException) { status = 0; }
            catch (TaskCanceledException) { status = 0; }
            foreach (var ms in s.Timings) samples.Add((name, ms, status, warm));
            await Task.Delay(rnd.Next(50, 250)); // think time between interactions
        }
    })).ToArray();
    await Task.WhenAll(tasks);
    var phase = sampler.EndPhase("latency");
    var measured = samples.Where(x => !x.Warmup).ToList();
    var result = new LatencyResult
    {
        Sessions = o.Sessions, DurationSeconds = o.Duration, WarmupSeconds = o.Warmup, Requests = measured.Count,
        Errors = measured.Count(x => x.Status is < 200 or >= 300),
        StatusCounts = measured.GroupBy(x => x.Status).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.Count()),
        ThroughputPerSecond = Math.Round(measured.Count / (double)o.Duration, 1),
        Overall = Stats.Of(measured.Select(x => x.Ms)),
        ByRequest = measured.GroupBy(x => x.Name).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Stats.Of(g.Select(x => x.Ms))),
        Phase = phase,
    };
    Log($"latency: {result.Requests} requests, p50 {result.Overall.P50} ms, p95 {result.Overall.P95} ms, p99 {result.Overall.P99} ms, errors {result.Errors} (status: {string.Join(", ", result.StatusCounts.Select(kv => kv.Key + "×" + kv.Value))})");
    foreach (var s in sessions) s.Dispose();
    return result;
}

static async Task<string> DbSizeAsync(string ownerCs)
{
    await using var c = new NpgsqlConnection(ownerCs);
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT pg_size_pretty(pg_database_size(current_database()))", c);
    return (string)(await cmd.ExecuteScalarAsync())!;
}

// =====================================================================================================================

sealed class Options
{
    public string Admin { get; private set; } = "";
    public string Api { get; private set; } = "";
    public string Worker { get; private set; } = "";
    public int[] ErpSizes { get; private set; } = [1_000, 10_000, 100_000];
    public int Docs { get; private set; } = 100_000;
    public int Sessions { get; private set; } = 20;
    public int Duration { get; private set; } = 60;
    public int Warmup { get; private set; } = 10;
    public int Port { get; private set; } = 5199;
    public string Out { get; private set; } = "docs/perf";

    public static Options Parse(string[] a)
    {
        var o = new Options();
        for (var i = 0; i + 1 < a.Length; i += 2)
        {
            var v = a[i + 1];
            switch (a[i])
            {
                case "--admin": o.Admin = v; break;
                case "--api": o.Api = v; break;
                case "--worker": o.Worker = v; break;
                case "--erp-sizes": o.ErpSizes = v.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray(); break;
                case "--docs": o.Docs = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--sessions": o.Sessions = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--duration": o.Duration = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--warmup": o.Warmup = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--port": o.Port = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--out": o.Out = v; break;
                default: throw new ArgumentException("Unknown option " + a[i]);
            }
        }
        if (o.Admin.Length == 0 || !File.Exists(o.Api) || !File.Exists(o.Worker)) throw new ArgumentException("--admin, --api <dll> and --worker <dll> are required.");
        return o;
    }
}

/// <summary>Synthetic DEMO data. Amounts at scale 2, all records inside the declared period, direction and posting states.</summary>
static class Data
{
    public static readonly DateOnly PeriodFrom = new(2026, 11, 1);
    public static readonly DateOnly PeriodTo = new(2026, 11, 30);

    public static decimal Net(int i) => 100m + (i % 9_000) + (i % 100) / 100m;

    public static (byte[] Csv, byte[] Manifest) ErpPackage(int n, string? matchPrefix, string? buyerNip)
    {
        var sb = new StringBuilder("id;nip;nr;waluta;brutto;data;status\n", n * 64);
        for (var i = 0; i < n; i++)
        {
            // With matchPrefix the records mirror the XML documents: 90 % identical, 5 % with a different gross amount, 5 % ERP-only.
            string number; decimal gross; string nip;
            if (matchPrefix is not null)
            {
                nip = Nip.Synthetic(20_000 + i % 500);
                number = i % 20 == 19 ? $"ERP-ONLY/{i}" : matchPrefix + i.ToString(CultureInfo.InvariantCulture);
                gross = Math.Round(Net(i) * 1.23m, 2) + (i % 20 == 18 ? 1.00m : 0m);
            }
            else
            {
                nip = Nip.Synthetic(30_000 + i % 500);
                number = $"FV/ERP/{i}";
                gross = Math.Round(Net(i) * 1.23m, 2);
            }
            var day = PeriodFrom.AddDays(i % 30);
            sb.Append('E').Append(i.ToString(CultureInfo.InvariantCulture)).Append(';').Append(nip).Append(';').Append(number).Append(";PLN;")
              .Append(gross.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',')).Append(';').Append(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
              .Append(';').Append(i % 3 == 0 ? "B" : "Z").Append('\n');
        }
        var csv = Encoding.UTF8.GetBytes(sb.ToString());
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["format"] = "invoiceos.erp-neutral/1", ["sourceSystem"] = "bench-demo-erp",
            ["periodFrom"] = PeriodFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["periodTo"] = PeriodTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["direction"] = "incoming", ["postingStates"] = new[] { "buffer", "posted" }, ["completeness"] = "complete", ["recordCount"] = n,
            ["file"] = new Dictionary<string, string> { ["sha256"] = Convert.ToHexString(SHA256.HashData(csv)).ToLowerInvariant(), ["encoding"] = "utf-8", ["delimiter"] = ";", ["decimalSeparator"] = "," },
            ["columns"] = new Dictionary<string, string> { ["externalId"] = "id", ["issuerNip"] = "nip", ["invoiceNumber"] = "nr", ["currency"] = "waluta", ["grossTotal"] = "brutto", ["issueDate"] = "data", ["postingState"] = "status" },
            ["valueMaps"] = new Dictionary<string, object> { ["postingState"] = new Dictionary<string, string> { ["B"] = "buffer", ["Z"] = "posted" } },
        });
        return (csv, manifest);
    }

    public static byte[] XmlZip(string buyerNip, int start, int count)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = start; i < start + count; i++)
            {
                var issue = PeriodFrom.AddDays(i % 30);
                var xml = Fa3Builder.Build(new InvoiceDraft
                {
                    Kind = InvoiceKind.Vat, Number = "FV/XML/" + i.ToString(CultureInfo.InvariantCulture), IssueDate = issue, SaleDate = issue, Currency = CurrencyCode.Pln,
                    Seller = new Party(Nip.Synthetic(20_000 + i % 500), "DEMO Dostawca " + (i % 500).ToString(CultureInfo.InvariantCulture), "PL", "ul. Syntetyczna 1, 00-001 Warszawa", null),
                    Buyer = new Party(buyerNip, "Firma DEMO dokumenty", "PL", "ul. Testowa 2, 30-001 Kraków", null),
                    Lines = [new InvoiceLineInput("Usługa DEMO " + (i % 37).ToString(CultureInfo.InvariantCulture), "szt.", 1m, Net(i), "23")],
                }, new DateTimeOffset(issue.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero)).Xml;
                var entry = zip.CreateEntry($"fv-{i:000000}.xml", CompressionLevel.Fastest);
                using var es = entry.Open();
                es.Write(xml);
            }
        }
        return ms.ToArray();
    }
}

sealed class Session : IDisposable
{
    private readonly HttpClient _http;
    private string? _csrf;
    public List<double> Timings { get; } = [];

    private Session(string baseUrl) =>
        _http = new HttpClient(new SocketsHttpHandler { CookieContainer = new CookieContainer(), UseCookies = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>Signs in like the SPA. The auth endpoints are rate limited per client IP (all sessions here share one IP), so a 429 is
    /// honoured by waiting for Retry-After instead of being bypassed; login time is not part of any measurement.</summary>
    public static async Task<Session> LoginAsync(string baseUrl, string email)
    {
        var s = new Session(baseUrl);
        await s.RefreshCsrfAsync();
        while (true)
        {
            using var res = await s.SendAsync(HttpMethod.Post, "/api/auth/dev-login", JsonContent.Create(new { email, name = "Benchmark DEMO" }));
            if (res.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(RetryAfter(res)); continue; }
            res.EnsureSuccessStatusCode();
            break;
        }
        await s.RefreshCsrfAsync();
        return s;
    }

    private static TimeSpan RetryAfter(HttpResponseMessage res) => res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);

    private async Task RefreshCsrfAsync()
    {
        while (true)
        {
            using var res = await _http.GetAsync("/api/auth/csrf");
            if (res.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(RetryAfter(res)); continue; }
            res.EnsureSuccessStatusCode();
            _csrf = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            return;
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod m, string url, HttpContent? content, string? idempotencyKey = null)
    {
        var req = new HttpRequestMessage(m, url) { Content = content };
        if (m != HttpMethod.Get && _csrf is not null) req.Headers.Add("X-XSRF-TOKEN", _csrf);
        if (idempotencyKey is not null) req.Headers.Add("Idempotency-Key", idempotencyKey);
        return _http.SendAsync(req);
    }

    public async Task<JsonElement> PostJsonAsync(string url, object body, string? idempotencyKey = null)
    {
        var res = await SendAsync(HttpMethod.Post, url, JsonContent.Create(body), idempotencyKey);
        while (res.StatusCode == HttpStatusCode.TooManyRequests) // only setup calls reach here; measured requests never retry
        {
            var wait = RetryAfter(res);
            res.Dispose();
            await Task.Delay(wait);
            res = await SendAsync(HttpMethod.Post, url, JsonContent.Create(body), idempotencyKey);
        }
        using var _ = res;
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"POST {url} → {(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<JsonElement> GetJsonAsync(string url)
    {
        using var res = await _http.GetAsync(url);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"GET {url} → {(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Timed GET; returns status and, for paged lists, the next cursor. The body is read fully (as a browser would).</summary>
    public async Task<(HttpStatusCode, string?)> TimedGetAsync(string url)
    {
        var sw = Stopwatch.StartNew();
        using var res = await _http.GetAsync(url);
        var body = await res.Content.ReadAsByteArrayAsync();
        sw.Stop();
        Timings.Add(sw.Elapsed.TotalMilliseconds);
        string? next = null;
        if (res.IsSuccessStatusCode && body.Length > 0 && body[0] == (byte)'{')
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("nextCursor", out var c) && c.ValueKind == JsonValueKind.String) next = c.GetString();
        }
        return (res.StatusCode, next);
    }

    public async Task<Guid> UploadAsync(string url, string kind, string fileName, byte[] file, byte[]? manifest)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(kind), "kind");
        var f = new ByteArrayContent(file);
        f.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(f, "file", fileName);
        if (manifest is not null)
        {
            var m = new ByteArrayContent(manifest);
            m.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            form.Add(m, "manifest", "manifest.json");
        }
        using var res = await SendAsync(HttpMethod.Post, url, form);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"upload {kind} → {(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    public void Dispose() => _http.Dispose();
}

sealed class Proc : IDisposable
{
    public Process P { get; }
    public string Name { get; }
    public bool Exited => P.HasExited;

    private Proc(string name, Process p) { Name = name; P = p; }

    public static Proc Start(string name, string dll, string work, Dictionary<string, string> env)
    {
        var psi = new ProcessStartInfo("dotnet", [dll]) { WorkingDirectory = Path.GetDirectoryName(dll)!, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        var p = Process.Start(psi)!;
        var log = new StreamWriter(Path.Combine(work, name + ".log")) { AutoFlush = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.WriteLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.WriteLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return new Proc(name, p);
    }

    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return; // called from both normal cleanup and ProcessExit
        try
        {
            if (!P.HasExited) { P.Kill(entireProcessTree: true); P.WaitForExit(10_000); }
        }
        catch (InvalidOperationException) { /* process already gone */ }
        P.Dispose();
    }
}

/// <summary>Samples RSS (VmRSS) and CPU time (utime+stime) of the API and worker every 250 ms from /proc.</summary>
sealed class Sampler : IDisposable
{
    private readonly Proc[] _procs;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private readonly Dictionary<int, long> _peakAll = [];
    private readonly Dictionary<int, long> _peakPhase = [];
    private readonly Dictionary<int, double> _cpuAtPhaseStart = [];
    private DateTimeOffset _phaseStart;

    public Sampler(params Proc[] procs)
    {
        _procs = procs;
        _timer = new Timer(_ => Sample(), null, 0, 250);
    }

    private void Sample()
    {
        lock (_gate)
            foreach (var p in _procs)
            {
                var rss = RssKb(p.P.Id);
                if (rss <= 0) continue;
                _peakAll[p.P.Id] = Math.Max(_peakAll.GetValueOrDefault(p.P.Id), rss);
                _peakPhase[p.P.Id] = Math.Max(_peakPhase.GetValueOrDefault(p.P.Id), rss);
            }
    }

    public void BeginPhase(string _)
    {
        lock (_gate)
        {
            _peakPhase.Clear();
            foreach (var p in _procs) _cpuAtPhaseStart[p.P.Id] = CpuSeconds(p.P.Id);
            _phaseStart = DateTimeOffset.UtcNow;
        }
    }

    public PhaseStats EndPhase(string _)
    {
        Sample();
        lock (_gate)
        {
            var api = _procs[0].P.Id;
            var wrk = _procs[1].P.Id;
            var wall = (DateTimeOffset.UtcNow - _phaseStart).TotalSeconds;
            return new PhaseStats
            {
                ApiPeakRssMb = _peakPhase.GetValueOrDefault(api) / 1024, WorkerPeakRssMb = _peakPhase.GetValueOrDefault(wrk) / 1024,
                ApiCpuSeconds = Math.Round(CpuSeconds(api) - _cpuAtPhaseStart.GetValueOrDefault(api), 1),
                WorkerCpuSeconds = Math.Round(CpuSeconds(wrk) - _cpuAtPhaseStart.GetValueOrDefault(wrk), 1),
                WallSeconds = Math.Round(wall, 1),
            };
        }
    }

    public ProcessSummary Summary(Proc p)
    {
        lock (_gate) return new ProcessSummary { PeakRssMb = _peakAll.GetValueOrDefault(p.P.Id) / 1024, CpuSeconds = Math.Round(CpuSeconds(p.P.Id), 1) };
    }

    private static long RssKb(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);
        }
        catch (IOException) { }
        return 0;
    }

    private static double CpuSeconds(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var f = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return (long.Parse(f[11], CultureInfo.InvariantCulture) + long.Parse(f[12], CultureInfo.InvariantCulture)) / 100.0; // clock ticks (USER_HZ = 100)
        }
        catch (IOException) { return 0; }
    }

    public void Dispose() => _timer.Dispose();
}

static class Machine
{
    public static Dictionary<string, string> Describe()
    {
        var d = new Dictionary<string, string>
        {
            ["cpus"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ["dotnet"] = Environment.Version.ToString(),
        };
        try
        {
            var model = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
            if (model is not null) d["cpuModel"] = model.Split(':', 2)[1].Trim();
            var mem = File.ReadLines("/proc/meminfo").First(l => l.StartsWith("MemTotal", StringComparison.Ordinal));
            d["memoryMb"] = (long.Parse(mem.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024).ToString(CultureInfo.InvariantCulture);
        }
        catch (IOException) { }
        return d;
    }
}

sealed class Report
{
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset FinishedUtc { get; set; }
    public Dictionary<string, string> Machine { get; set; } = [];
    public string? PostgresVersion { get; set; }
    public List<ImportResult> Imports { get; } = [];
    public ReconResult? Recon { get; set; }
    public LatencyResult? Latency { get; set; }
    public string? DatabaseSize { get; set; }
    public ProcessSummary? Api { get; set; }
    public ProcessSummary? Worker { get; set; }
}

sealed class ImportResult
{
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Records { get; set; }
    public long FileBytes { get; set; }
    public string Status { get; set; } = "";
    public string? ErrorCode { get; set; }
    public long? RowsAccepted { get; set; }
    public long? RowsRejected { get; set; }
    public double UploadMs { get; set; }
    public double TotalSeconds { get; set; }
    public double RecordsPerSecond => TotalSeconds > 0 ? Math.Round(Records / TotalSeconds, 0) : 0;
    public PhaseStats Phase { get; set; } = new();
}

sealed class ReconResult
{
    public string Status { get; set; } = "";
    public int Findings { get; set; }
    public double TotalSeconds { get; set; }
    public PhaseStats Phase { get; set; } = new();
}

sealed class LatencyResult
{
    public int Sessions { get; set; }
    public int DurationSeconds { get; set; }
    public int WarmupSeconds { get; set; }
    public int Requests { get; set; }
    public int Errors { get; set; }
    public Dictionary<string, int> StatusCounts { get; set; } = [];
    public double ThroughputPerSecond { get; set; }
    public Stats Overall { get; set; } = new();
    public Dictionary<string, Stats> ByRequest { get; set; } = [];
    public PhaseStats Phase { get; set; } = new();
}

sealed class PhaseStats
{
    public long ApiPeakRssMb { get; set; }
    public long WorkerPeakRssMb { get; set; }
    public double ApiCpuSeconds { get; set; }
    public double WorkerCpuSeconds { get; set; }
    public double WallSeconds { get; set; }
}

sealed class ProcessSummary
{
    public long PeakRssMb { get; set; }
    public double CpuSeconds { get; set; }
}

sealed class Stats
{
    public int Count { get; set; }
    public double P50 { get; set; }
    public double P95 { get; set; }
    public double P99 { get; set; }
    public double Max { get; set; }
    public double Mean { get; set; }

    public static Stats Of(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        if (v.Length == 0) return new Stats();
        double Pct(double p) => v[Math.Clamp((int)Math.Ceiling(p * v.Length) - 1, 0, v.Length - 1)]; // nearest-rank
        return new Stats { Count = v.Length, P50 = Math.Round(Pct(0.50), 1), P95 = Math.Round(Pct(0.95), 1), P99 = Math.Round(Pct(0.99), 1), Max = Math.Round(v[^1], 1), Mean = Math.Round(v.Average(), 1) };
    }
}

static class Markdown
{
    public static string Render(Report r, Options o)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine(inv, $"# InvoiceOS benchmark — {r.StartedUtc:yyyy-MM-dd HH:mm} UTC").AppendLine();
        sb.AppendLine("Generated by `tools/Bench` (synthetic DEMO data only). The API and worker run as separate Release processes on the same machine as PostgreSQL;");
        sb.AppendLine("all load goes through the public HTTP API with cookie sessions and CSRF, exactly like the web app.").AppendLine();
        sb.AppendLine("| Machine | Value |").AppendLine("|---|---|");
        foreach (var kv in r.Machine) sb.AppendLine(inv, $"| {kv.Key} | {kv.Value} |");
        sb.AppendLine(inv, $"| PostgreSQL | {r.PostgresVersion} |").AppendLine(inv, $"| Database size after run | {r.DatabaseSize} |").AppendLine();
        sb.AppendLine("## Imports (upload → terminal status)").AppendLine();
        sb.AppendLine("| Import | Records | File | Status | Accepted | Rejected | Seconds | Records/s | Worker peak RSS MB | Worker CPU s | API peak RSS MB |");
        sb.AppendLine("|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var i in r.Imports)
            sb.AppendLine(inv, $"| {i.Label} | {i.Records:N0} | {i.FileBytes / 1024.0 / 1024.0:0.0} MB | {i.Status}{(i.ErrorCode is null ? "" : " " + i.ErrorCode)} | {i.RowsAccepted:N0} | {i.RowsRejected:N0} | {i.TotalSeconds:0.0} | {i.RecordsPerSecond:N0} | {i.Phase.WorkerPeakRssMb} | {i.Phase.WorkerCpuSeconds:0.0} | {i.Phase.ApiPeakRssMb} |");
        if (r.Recon is { } rc)
        {
            sb.AppendLine().AppendLine("## Reconciliation").AppendLine();
            sb.AppendLine(inv, $"{rc.Status}: {rc.Findings:N0} findings in {rc.TotalSeconds:0.0} s (worker peak RSS {rc.Phase.WorkerPeakRssMb} MB, worker CPU {rc.Phase.WorkerCpuSeconds:0.0} s).");
        }
        if (r.Latency is { } l)
        {
            sb.AppendLine().AppendLine(inv, $"## List latency — {l.Sessions} concurrent sessions, {l.DurationSeconds} s measured after {l.WarmupSeconds} s warm-up").AppendLine();
            if (l.Errors > 0) sb.AppendLine("> **INVALID RUN — requests failed during measurement; these latencies are not product results.**").AppendLine();
        sb.AppendLine(inv, $"{l.Requests:N0} requests, {l.ThroughputPerSecond:0.0} req/s, {l.Errors} errors (HTTP status counts: {string.Join(", ", l.StatusCounts.Select(kv => kv.Key + " × " + kv.Value))}). API peak RSS {l.Phase.ApiPeakRssMb} MB, API CPU {l.Phase.ApiCpuSeconds:0.0} s over {l.Phase.WallSeconds:0} s.").AppendLine();
            sb.AppendLine("| Request | Count | p50 ms | p95 ms | p99 ms | max ms | mean ms |").AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            foreach (var (k, s) in l.ByRequest) sb.AppendLine(inv, $"| {k} | {s.Count:N0} | {s.P50} | {s.P95} | {s.P99} | {s.Max} | {s.Mean} |");
            sb.AppendLine(inv, $"| **all** | {l.Overall.Count:N0} | {l.Overall.P50} | {l.Overall.P95} | {l.Overall.P99} | {l.Overall.Max} | {l.Overall.Mean} |");
        }
        sb.AppendLine().AppendLine("## Processes (whole run)").AppendLine();
        sb.AppendLine(inv, $"- API: peak RSS {r.Api?.PeakRssMb} MB, CPU {r.Api?.CpuSeconds:0.0} s").AppendLine(inv, $"- Worker: peak RSS {r.Worker?.PeakRssMb} MB, CPU {r.Worker?.CpuSeconds:0.0} s");
        sb.AppendLine().AppendLine(inv, $"Run: {r.StartedUtc:u} → {r.FinishedUtc:u}. Options: ERP sizes {string.Join('/', o.ErpSizes)}, documents {o.Docs:N0}, sessions {o.Sessions}.");
        return sb.ToString();
    }
}
