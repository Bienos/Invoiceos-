using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Commercial;
using InvoiceOS.Infrastructure.Database;
using Dapper;
using Npgsql;

namespace InvoiceOS.Infrastructure.Features.Commercial;

public sealed record SubscriptionDto(string PlanCode, string PlanName, decimal MonthlyNetPln, string Status, DateTimeOffset? TrialEndsAt, DateTimeOffset? CurrentPeriodEnd,
    string Provider, int ActiveCompanies, int MaxActiveCompanies, long DocumentsThisMonth, int IncludedDocuments, int Users, int MaxUsers,
    bool WritesAllowed, string WritesReason, string PlanCatalogVersion, long DocumentImportCap, string DocumentVolumeLevel);

public sealed record UsageMonth(string Month, long DocumentsIngested, long InvoicesIssued, long ReconRuns, int ActiveCompanies);

public sealed class SubscriptionService(TimeProvider time, DocumentVolumePolicy? volume = null)
{
    private readonly int _tolerance = (volume ?? new DocumentVolumePolicy()).TolerancePercent;

    public static string MonthKey(DateTimeOffset now) => now.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static async Task<long> DocumentsThisMonthAsync(DbSession s, DateTimeOffset now) =>
        await s.ExecuteScalarAsync<long?>("SELECT documents_ingested FROM app.usage_monthly WHERE tenant_id = app.tenant_id() AND month = @m",
            new { m = MonthKey(now) }) ?? 0;

    /// <summary>All-or-nothing volume check for a bulk import adding <paramref name="adding"/> documents (see DocumentAllowance).
    /// Serialised per tenant with the plan-limit lock, so two concurrent imports cannot both fit under the cap. Call inside the
    /// transaction that records the usage.</summary>
    public static async Task RequireDocumentVolumeAsync(DbSession s, DateTimeOffset now, long adding, int tolerancePercent)
    {
        await LockPlanLimitsAsync(s);
        var plan = await s.ExecuteScalarAsync<string>("SELECT plan_code FROM app.subscriptions WHERE tenant_id = app.tenant_id()") ?? "START";
        var used = await DocumentsThisMonthAsync(s, now);
        var d = DocumentAllowance.CheckImport(PlanCatalog.Get(plan), used, adding, tolerancePercent);
        if (!d.Allowed)
            throw new AppException(AppErrorKind.PaymentRequired, d.Reason,
                "Import przekroczyłby miesięczny limit dokumentów planu. Synchronizacja KSeF, odczyt i eksport działają dalej; zmień plan lub zaczekaj do nowego miesiąca.");
    }

    public Task RequireDocumentVolumeAsync(DbSession s, long adding) => RequireDocumentVolumeAsync(s, time.GetUtcNow(), adding, _tolerance);

    public async Task<SubscriptionState> StateAsync(DbSession s)
    {
        var r = await s.QuerySingleOrDefaultAsync<(string PlanCode, string Status, DateTimeOffset? TrialEndsAt, DateTimeOffset? CurrentPeriodEnd)>(
            "SELECT plan_code, status, trial_ends_at, current_period_end FROM app.subscriptions WHERE tenant_id = app.tenant_id()");
        if (r.PlanCode is null) return new SubscriptionState(SubscriptionStatus.Expired, "START", null, null);
        return new SubscriptionState(Enum.Parse<SubscriptionStatus>(r.Status), r.PlanCode, r.TrialEndsAt, r.CurrentPeriodEnd);
    }

    public async Task RequireAsync(DbSession s, Capability cap, int companiesAfterAction = -1, int usersAfterAction = -1)
    {
        var state = await StateAsync(s);
        var active = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.companies WHERE tenant_id = app.tenant_id() AND archived_at IS NULL");
        var d = Entitlements.Check(state, cap, time.GetUtcNow(), active, companiesAfterAction, usersAfterAction);
        if (!d.Allowed)
            throw new AppException(AppErrorKind.PaymentRequired, d.Reason, d.Reason switch
            {
                "SUBSCRIPTION_NOT_ACTIVE" => "Subskrypcja nie jest aktywna — odczyt i eksport danych pozostają dostępne.",
                "PLAN_COMPANY_LIMIT" => "Osiągnięto limit firm w planie.",
                "PLAN_USER_LIMIT" => "Osiągnięto limit użytkowników w planie (otwarte zaproszenia też zajmują miejsce).",
                "PLAN_EXCLUDES_AUTOMATION" => "Plan nie obejmuje modułu automatyzacji.",
                "PLAN_EXCLUDES_BILLING" => "Plan nie obejmuje modułu fakturowania.",
                _ => "Operacja niedostępna w bieżącym planie.",
            });
    }

    /// <summary>Serialises plan-limit checks of one tenant until the transaction ends, so concurrent requests cannot both pass a count
    /// check and exceed the limit. Advisory locks need no table privileges and are released at commit or rollback.</summary>
    public static Task LockPlanLimitsAsync(DbSession s) =>
        s.ExecuteScalarAsync<object>("SELECT pg_advisory_xact_lock(hashtextextended('invoiceos.plan_limits:' || app.tenant_id()::text, 0))");

    /// <summary>Seats in use: active members plus open (not accepted, not revoked, not expired) invitations.</summary>
    public static Task<int> SeatsInUseAsync(DbSession s) => s.ExecuteScalarAsync<int>("""
        SELECT (SELECT count(*) FROM app.memberships WHERE tenant_id = app.tenant_id() AND status = 'ACTIVE')::int
             + (SELECT count(*) FROM app.invitations WHERE tenant_id = app.tenant_id() AND accepted_at IS NULL AND revoked_at IS NULL AND expires_at > now())::int
        """);

    public async Task<SubscriptionDto> GetAsync(DbSession s)
    {
        var state = await StateAsync(s);
        var plan = PlanCatalog.Get(state.PlanCode);
        var provider = await s.ExecuteScalarAsync<string>("SELECT provider FROM app.subscriptions WHERE tenant_id = app.tenant_id()") ?? "NONE";
        var active = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.companies WHERE tenant_id = app.tenant_id() AND archived_at IS NULL");
        var users = await s.ExecuteScalarAsync<int>("SELECT count(*)::int FROM app.memberships WHERE tenant_id = app.tenant_id() AND status = 'ACTIVE'");
        var docs = await DocumentsThisMonthAsync(s, time.GetUtcNow());
        var d = Entitlements.Check(state, Capability.Write, time.GetUtcNow(), active);
        return new SubscriptionDto(plan.Code, plan.Name, plan.MonthlyNetPln, state.Status.ToString(), state.TrialEndsAt, state.CurrentPeriodEnd, provider,
            active, plan.MaxActiveCompanies, docs, plan.IncludedDocumentsPerMonth, users, plan.MaxUsers, d.Allowed, d.Reason, PlanCatalog.Version,
            DocumentAllowance.HardCap(plan, _tolerance), DocumentAllowance.Level(plan, docs, _tolerance));
    }

    public async Task<IReadOnlyList<UsageMonth>> UsageAsync(DbSession s) =>
        (await s.QueryAsync<UsageMonth>("SELECT month, documents_ingested, invoices_issued, recon_runs, active_companies FROM app.usage_monthly WHERE tenant_id = app.tenant_id() ORDER BY month DESC LIMIT 24")).ToList();

    public static Task RecordUsageAsync(DbSession s, DateTimeOffset now, long documents = 0, long invoices = 0, long reconRuns = 0) => s.ExecuteAsync("""
        INSERT INTO app.usage_monthly (tenant_id, month, documents_ingested, invoices_issued, recon_runs, active_companies)
        VALUES (app.tenant_id(), @m, @documents, @invoices, @reconRuns, (SELECT count(*) FROM app.companies WHERE tenant_id = app.tenant_id() AND archived_at IS NULL))
        ON CONFLICT (tenant_id, month) DO UPDATE SET documents_ingested = app.usage_monthly.documents_ingested + excluded.documents_ingested,
          invoices_issued = app.usage_monthly.invoices_issued + excluded.invoices_issued, recon_runs = app.usage_monthly.recon_runs + excluded.recon_runs,
          active_companies = excluded.active_companies, updated_at = now()
        """, new { m = MonthKey(now), documents, invoices, reconRuns });

    /// <summary>Aggregate telemetry: one counter per day and metric, nothing else.</summary>
    public static Task TelemetryAsync(DbSession s, string metric) => s.ExecuteAsync(
        "INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, @metric, 1) ON CONFLICT (day, metric) DO UPDATE SET count = app.telemetry_daily.count + 1",
        new { metric });
}

/// <summary>Normalized subscription event from a payment provider (after signature verification).</summary>
public sealed record PaymentEvent(string Provider, string EventId, string Type, Guid? TenantId, string? Status, string? PlanCode, DateTimeOffset? PeriodEnd,
    DateTimeOffset OccurredAt, string? CustomerRef, string? SubscriptionRef);

public interface IPaymentProvider
{
    string Name { get; }
    AdapterMode Mode { get; }
    /// <summary>Returns a hosted checkout URL. Card data is entered only on the provider's page.</summary>
    Task<string> CreateCheckoutAsync(Guid tenantId, string planCode, string returnUrl, CancellationToken ct);
    /// <summary>Verifies the signature over the exact raw body and maps the event. Returns null for unsupported event types.</summary>
    PaymentEvent? VerifyAndParse(ReadOnlySpan<byte> rawBody, IReadOnlyDictionary<string, string> headers, DateTimeOffset now);
}

public sealed class WebhookSignatureException(string code) : Exception(code)
{
    public string Code { get; } = code;
    public WebhookSignatureException() : this("SIGNATURE_INVALID") { }
    public WebhookSignatureException(string message, Exception inner) : this(message) { _ = inner; }
}

/// <summary>
/// Stripe-compatible signature scheme ("t=timestamp,v1=hex(HMAC-SHA256(secret, t + '.' + body))", 300 s tolerance), as documented in
/// Stripe's webhook signature verification guide. Shared by the DEMO provider (with a local secret) and the Stripe adapter.
/// </summary>
public static class StripeStyleSignature
{
    public static string Sign(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + ".");
        var data = new byte[prefix.Length + body.Length];
        prefix.CopyTo(data, 0);
        body.CopyTo(data.AsSpan(prefix.Length));
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data));
    }

    public static void Verify(string secret, string? header, ReadOnlySpan<byte> body, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrEmpty(header) || header.Length > 2000) throw new WebhookSignatureException("SIGNATURE_MISSING");
        long? ts = null;
        var sigs = new List<string>();
        foreach (var part in header.Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t" && long.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var t)) ts = t;
            else if (kv[0] == "v1") sigs.Add(kv[1]);
        }
        if (ts is null || sigs.Count == 0) throw new WebhookSignatureException("SIGNATURE_MALFORMED");
        if (Math.Abs(now.ToUnixTimeSeconds() - ts.Value) > tolerance.TotalSeconds) throw new WebhookSignatureException("SIGNATURE_TIMESTAMP_OUT_OF_TOLERANCE");
        var expected = Encoding.ASCII.GetBytes(Sign(secret, ts.Value, body));
        if (!sigs.Any(s => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s), expected))) throw new WebhookSignatureException("SIGNATURE_MISMATCH");
    }
}

/// <summary>DEMO payment provider: hosted-checkout simulation inside InvoiceOS for synthetic offices only. Clearly labelled DEMO;
/// events are signed with a local secret and go through the same verification and idempotency path as a real provider.</summary>
public sealed class DemoPaymentProvider(string secret) : IPaymentProvider
{
    public string Name => "DEMO";
    public AdapterMode Mode => AdapterMode.Demo;

    public Task<string> CreateCheckoutAsync(Guid tenantId, string planCode, string returnUrl, CancellationToken ct) =>
        Task.FromResult($"/demo-checkout?plan={Uri.EscapeDataString(planCode)}");

    public byte[] BuildEvent(Guid tenantId, string type, string status, string planCode, DateTimeOffset periodEnd, DateTimeOffset now, out string signatureHeader)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = "demo_evt_" + Guid.NewGuid().ToString("N"),
            type,
            created = now.ToUnixTimeSeconds(),
            data = new { tenant_id = tenantId, status, plan = planCode, period_end = periodEnd.ToUnixTimeSeconds(), customer = "demo_cus_" + tenantId.ToString("N")[..12], subscription = "demo_sub_" + tenantId.ToString("N")[..12] },
        });
        var ts = now.ToUnixTimeSeconds();
        signatureHeader = $"t={ts},v1={StripeStyleSignature.Sign(secret, ts, body)}";
        return body;
    }

    public PaymentEvent? VerifyAndParse(ReadOnlySpan<byte> rawBody, IReadOnlyDictionary<string, string> headers, DateTimeOffset now)
    {
        StripeStyleSignature.Verify(secret, headers.GetValueOrDefault("Demo-Signature"), rawBody, now, TimeSpan.FromMinutes(5));
        using var doc = JsonDocument.Parse(rawBody.ToArray());
        var root = doc.RootElement;
        var data = root.GetProperty("data");
        return new PaymentEvent("DEMO", root.GetProperty("id").GetString()!, root.GetProperty("type").GetString()!,
            data.GetProperty("tenant_id").GetGuid(), data.GetProperty("status").GetString(), data.GetProperty("plan").GetString(),
            DateTimeOffset.FromUnixTimeSeconds(data.GetProperty("period_end").GetInt64()), DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("created").GetInt64()),
            data.GetProperty("customer").GetString(), data.GetProperty("subscription").GetString());
    }
}

public sealed class WebhookService(Db db)
{
    public sealed record Outcome(string Result, string? Reason);

    /// <summary>Idempotent: duplicate deliveries of an event id are no-ops; out-of-order (older) events never overwrite newer state.</summary>
    public async Task<Outcome> ProcessAsync(IPaymentProvider provider, byte[] rawBody, IReadOnlyDictionary<string, string> headers, DateTimeOffset now, CancellationToken ct)
    {
        PaymentEvent? ev;
        try { ev = provider.VerifyAndParse(rawBody, headers, now); }
        catch (WebhookSignatureException e) { return new Outcome("REJECTED", e.Code); }
        catch (JsonException) { return new Outcome("REJECTED", "PAYLOAD_INVALID"); }
        catch (KeyNotFoundException) { return new Outcome("REJECTED", "PAYLOAD_INVALID"); }
        catch (InvalidOperationException) { return new Outcome("REJECTED", "PAYLOAD_INVALID"); }
        if (ev is null) return new Outcome("IGNORED", "EVENT_TYPE_UNSUPPORTED");
        var hash = Convert.ToHexStringLower(SHA256.HashData(rawBody));

        // Claim the inbox row: a new event, or an unprocessed one whose earlier claim expired (a previous attempt failed). A different
        // payload under an already-seen event id is refused. Exactly one delivery processes an event at a time.
        var claim = await db.RunSystemAsync(async (c, tx) =>
        {
            var claimed = await c.ExecuteScalarAsync<bool?>(new CommandDefinition("""
                INSERT INTO app.payment_webhook_events (provider, event_id, event_type, tenant_id, payload_sha256, signature_valid, claimed_until)
                VALUES (@Provider, @EventId, @Type, @TenantId, @hash, true, now() + make_interval(secs => @claimSeconds))
                ON CONFLICT (provider, event_id) DO UPDATE SET claimed_until = now() + make_interval(secs => @claimSeconds)
                  WHERE payment_webhook_events.processed_at IS NULL AND payment_webhook_events.payload_sha256 = EXCLUDED.payload_sha256
                    AND (payment_webhook_events.claimed_until IS NULL OR payment_webhook_events.claimed_until < now())
                RETURNING true
                """, new { ev.Provider, ev.EventId, ev.Type, ev.TenantId, hash, claimSeconds = ClaimSeconds }, tx, cancellationToken: ct));
            if (claimed == true) return "CLAIMED";
            var row = await c.QuerySingleAsync<(string Hash, bool Processed)>(new CommandDefinition(
                "SELECT payload_sha256, processed_at IS NOT NULL FROM app.payment_webhook_events WHERE provider = @Provider AND event_id = @EventId",
                new { ev.Provider, ev.EventId }, tx, cancellationToken: ct));
            return row.Hash != hash ? "MISMATCH" : row.Processed ? "DUPLICATE" : "IN_PROGRESS";
        }, ct);
        if (claim == "MISMATCH") return new Outcome("REJECTED", "EVENT_PAYLOAD_MISMATCH");
        if (claim == "DUPLICATE") return new Outcome("DUPLICATE", null);
        if (claim == "IN_PROGRESS") return new Outcome("IN_PROGRESS", null);
        try
        {
            return await ApplyAsync(provider, ev, ct);
        }
        catch
        {
            // Release the claim so the provider's retry is processed at once (the claim would also expire on its own).
            await db.RunSystemAsync(async (c, tx) => await c.ExecuteAsync(new CommandDefinition(
                "UPDATE app.payment_webhook_events SET claimed_until = NULL WHERE provider = @Provider AND event_id = @EventId AND processed_at IS NULL",
                new { ev.Provider, ev.EventId }, tx)), CancellationToken.None);
            throw;
        }
    }

    /// <summary>How long one delivery holds an event before another delivery may take it over.</summary>
    internal const int ClaimSeconds = 120;

    private async Task<Outcome> ApplyAsync(IPaymentProvider provider, PaymentEvent ev, CancellationToken ct)
    {
        if (ev.TenantId is null || ev.Status is null || ev.PlanCode is null)
            return await Finish(ev, "IGNORED", ct);

        var status = ev.Status switch
        {
            "active" => "Active", "trialing" => "Trialing", "past_due" => "PastDue", "canceled" => "Canceled", "unpaid" => "PastDue", "incomplete_expired" => "Expired",
            _ => null,
        };
        if (status is null || PlanCatalog.All.All(p => p.Code != ev.PlanCode)) return await Finish(ev, "IGNORED", ct);
        var ctx = AccessContext.System(ev.TenantId.Value, null, ActorKind.Webhook);
        var result = await db.RunAsync(ctx, async s =>
        {
            // Synthetic DEMO events may only ever touch DEMO offices.
            if (provider.Mode == AdapterMode.Demo && await s.ExecuteScalarAsync<bool?>("SELECT is_demo FROM app.offices WHERE id = app.tenant_id()") != true)
                return "REJECTED";
            var n = await s.ExecuteAsync("""
                UPDATE app.subscriptions SET status = @status, plan_code = @PlanCode, current_period_end = @PeriodEnd, provider = @Provider,
                  provider_customer_ref = coalesce(@CustomerRef, provider_customer_ref), provider_subscription_ref = coalesce(@SubscriptionRef, provider_subscription_ref),
                  last_event_at = @OccurredAt, updated_at = now(), version = version + 1
                WHERE tenant_id = app.tenant_id() AND (last_event_at IS NULL OR last_event_at <= @OccurredAt)
                """, new { status, ev.PlanCode, ev.PeriodEnd, ev.Provider, ev.CustomerRef, ev.SubscriptionRef, ev.OccurredAt });
            if (n > 0)
            {
                await s.AuditAsync("billing.subscription_updated", "subscription", ev.TenantId.ToString(), null, new { status, plan = ev.PlanCode, provider = ev.Provider });
                if (status == "Active") await SubscriptionService.TelemetryAsync(s, "subscription_activated");
                await s.ExecuteAsync("INSERT INTO app.onboarding_steps (tenant_id, step) VALUES (app.tenant_id(), 'plan') ON CONFLICT DO NOTHING");
            }
            var outcome = n > 0 ? "APPLIED" : "STALE";
            await MarkProcessedAsync(s.Connection, s.Transaction, ev, outcome, ct); // same transaction as the subscription change
            return outcome;
        }, ct);
        if (result == "REJECTED") return await Finish(ev, result, ct, "DEMO_EVENT_FOR_NON_DEMO_OFFICE");
        return new Outcome(result, null);
    }

    private async Task<Outcome> Finish(PaymentEvent ev, string outcome, CancellationToken ct, string? reason = null)
    {
        await db.RunSystemAsync(async (c, tx) => { await MarkProcessedAsync(c, tx, ev, outcome, ct); return 0; }, ct);
        return new Outcome(outcome, reason);
    }

    private static async Task MarkProcessedAsync(NpgsqlConnection c, NpgsqlTransaction tx, PaymentEvent ev, string outcome, CancellationToken ct)
    {
        var n = await c.ExecuteAsync(new CommandDefinition(
            "UPDATE app.payment_webhook_events SET processed_at = now(), outcome = @outcome, claimed_until = NULL WHERE provider = @Provider AND event_id = @EventId",
            new { outcome, ev.Provider, ev.EventId }, tx, cancellationToken: ct));
        // The inbox row is visible only to the system context and to the event's own tenant (RLS). Not finding it means the
        // stored row belongs to a different tenant than the payload names: fail closed so the subscription change rolls back.
        if (n != 1) throw new InvalidOperationException("Webhook inbox row not found in the event's tenant scope.");
    }
}
