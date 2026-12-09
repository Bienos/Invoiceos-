using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>
/// Payment webhook inbox under failure: an event whose earlier processing failed must still be applied by the provider's retry, a
/// delivery that overlaps one in progress must be retried (not acknowledged), and a reused event id with another payload is refused.
/// </summary>
public class WebhookInboxTests(PostgresFixture db)
{
    private const string Secret = "synthetic-webhook-secret-for-tests";

    private async Task InsertInboxRowAsync(Guid tenant, byte[] body, string payloadHash, string claimedUntilSql) =>
        await db.App.RunSystemAsync(async (c, tx) => await c.ExecuteAsync($"""
            INSERT INTO app.payment_webhook_events (provider, event_id, event_type, tenant_id, payload_sha256, signature_valid, claimed_until)
            VALUES ('DEMO', @id, 'customer.subscription.updated', @tenant, @payloadHash, true, {claimedUntilSql})
            """, new { id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString(), tenant, payloadHash }, tx));

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    [Fact]
    public async Task Failed_processing_is_retried_overlap_is_not_acknowledged_and_payload_swaps_are_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u); // DEMO office
        var c = await db.NewCompanyAsync(t, u);
        var provider = new DemoPaymentProvider(Secret);
        var hooks = new WebhookService(db.App);
        var now = DateTimeOffset.UtcNow;
        async Task<(string Status, string Plan)> SubscriptionAsync() =>
            await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.QuerySingleAsync<(string, string)>(
                "SELECT status, plan_code FROM app.subscriptions WHERE tenant_id = app.tenant_id()"), ct);
        Task<WebhookService.Outcome> DeliverAsync(byte[] body, string sig) =>
            hooks.ProcessAsync(provider, body, new Dictionary<string, string> { ["Demo-Signature"] = sig }, now, ct);

        // 1. A previous delivery inserted the inbox row and then failed before applying (claim long expired): the retry applies it.
        var body1 = provider.BuildEvent(t, "customer.subscription.updated", "active", "PRO", now.AddMonths(1), now, out var sig1);
        await InsertInboxRowAsync(t, body1, Sha(body1), "now() - interval '5 minutes'");
        Assert.Equal("APPLIED", (await DeliverAsync(body1, sig1)).Result);
        Assert.Equal(("Active", "PRO"), await SubscriptionAsync());
        // ...and once processed, further deliveries are duplicates.
        Assert.Equal("DUPLICATE", (await DeliverAsync(body1, sig1)).Result);

        // 2. Another delivery of the same event is being processed right now: not acknowledged as done, nothing applied.
        var body2 = provider.BuildEvent(t, "customer.subscription.updated", "past_due", "PRO", now.AddMonths(1), now.AddSeconds(1), out var sig2);
        await InsertInboxRowAsync(t, body2, Sha(body2), "now() + interval '1 minute'");
        Assert.Equal("IN_PROGRESS", (await DeliverAsync(body2, sig2)).Result);
        Assert.Equal(("Active", "PRO"), await SubscriptionAsync());

        // 3. A known event id arriving with a different payload is refused, even if that event was never processed.
        var body3 = provider.BuildEvent(t, "customer.subscription.updated", "canceled", "START", now.AddMonths(1), now.AddSeconds(2), out var sig3);
        await InsertInboxRowAsync(t, body3, new string('0', 64), "now() - interval '5 minutes'");
        var swapped = await DeliverAsync(body3, sig3);
        Assert.Equal(("REJECTED", "EVENT_PAYLOAD_MISMATCH"), (swapped.Result, swapped.Reason));
        Assert.Equal(("Active", "PRO"), await SubscriptionAsync());

        // 4. A fresh event is claimed, applied and marked processed in one go (no claim left behind).
        var body4 = provider.BuildEvent(t, "customer.subscription.updated", "active", "START", now.AddMonths(1), now.AddSeconds(3), out var sig4);
        Assert.Equal("APPLIED", (await DeliverAsync(body4, sig4)).Result);
        Assert.Equal(("Active", "START"), await SubscriptionAsync());
        var left = await db.App.RunSystemAsync(async (cn, tx) => await cn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM app.payment_webhook_events WHERE event_id = @id AND (processed_at IS NULL OR claimed_until IS NOT NULL OR outcome <> 'APPLIED')",
            new { id = JsonDocument.Parse(body4).RootElement.GetProperty("id").GetString() }, tx));
        Assert.Equal(0, left);

        // 5. Tenant isolation: the event's tenant sees its inbox rows, another office sees none of them.
        var u2 = await db.NewUserAsync();
        var t2 = await db.NewOfficeAsync(u2);
        var c2 = await db.NewCompanyAsync(t2, u2);
        const string countSql = "SELECT count(*) FROM app.payment_webhook_events";
        Assert.True(await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c), s => s.ExecuteScalarAsync<long>(countSql), ct) >= 4);
        Assert.Equal(0, await db.App.RunAsync(PostgresFixture.OwnerContext(t2, u2, c2), s => s.ExecuteScalarAsync<long>(countSql), ct));
    }
}
