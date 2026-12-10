using Dapper;
using InvoiceOS.Application.Common;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InvoiceOS.Infrastructure.Database;

public sealed record TenantErasureRow(Guid Id, Guid TenantId, string Reason, string Ticket, string Status, string ProposedBy, DateTime ProposedAt,
    string? DecidedBy, DateTime? DecidedAt, long? BlobsErased, DateTime? ExecutedAt);

/// <summary>Operator commands for office erasure (migration 0030; runbook §9). Connects as invoiceos_owner. Four-eyes, the freeze on
/// approval and the legal-hold check are enforced by the database functions.</summary>
public static class TenantErasureOperations
{
    private static readonly string[] Reasons = ["CONTRACT_ENDED", "CUSTOMER_REQUEST"];

    public static async Task<Guid> ProposeAsync(string ownerCs, Guid tenant, string reason, string ticket, string op, CancellationToken ct)
    {
        if (!Reasons.Contains(reason)) throw new InvalidOperationException("--reason must be CONTRACT_ENDED or CUSTOMER_REQUEST.");
        await using var c = new NpgsqlConnection(ownerCs);
        return await c.ExecuteScalarAsync<Guid>(new CommandDefinition("SELECT app.erasure_propose(@tenant, @reason, @ticket, @op)",
            new { tenant, reason, ticket, op = OutageOperations.Operator(op) }, cancellationToken: ct));
    }

    public static async Task<string> DecideAsync(string ownerCs, Guid id, string op, bool approve, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var status = await c.ExecuteScalarAsync<string>(new CommandDefinition("SELECT app.erasure_decide(@id, @op, @approve)",
            new { id, op = OutageOperations.Operator(op), approve }, tx, cancellationToken: ct)) ?? "";
        await tx.CommitAsync(ct);
        return status;
    }

    public static async Task CancelAsync(string ownerCs, Guid id, string op, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        await c.ExecuteAsync(new CommandDefinition("SELECT app.erasure_cancel(@id, @op)", new { id, op = OutageOperations.Operator(op) }, cancellationToken: ct));
    }

    public static async Task<IReadOnlyList<TenantErasureRow>> ListAsync(string ownerCs, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        return (await c.QueryAsync<TenantErasureRow>(new CommandDefinition("""
            SELECT id, tenant_id AS tenantid, reason, ticket, status, proposed_by AS proposedby, proposed_at AS proposedat,
                   decided_by AS decidedby, decided_at AS decidedat, blobs_erased AS blobserased, executed_at AS executedat
            FROM app.tenant_erasures ORDER BY proposed_at DESC LIMIT 200
            """, cancellationToken: ct))).ToList();
    }
}

/// <summary>Office erasure settings. <see cref="GraceDays"/> null = erasure disabled (no legal period decided).</summary>
public sealed record TenantErasurePolicy(int? GraceDays);

public sealed record TenantErasureRun(int Executed, int Failed);

/// <summary>Executes approved office erasures after the grace period (worker scheduler): blobs first, then every row in one transaction.</summary>
public sealed class TenantErasureService(Db worker, IBlobStore blobs, TenantErasurePolicy policy, ILogger<TenantErasureService> log)
{
    public async Task<TenantErasureRun> RunAsync(CancellationToken ct)
    {
        if (policy.GraceDays is not { } grace) return new(0, 0);
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        List<(Guid Id, Guid TenantId)> due;
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            due = (await conn.QueryAsync<(Guid, Guid)>(new CommandDefinition("SELECT id, tenant_id FROM app.tenant_erasures_due(@grace)",
                new { grace }, tx, cancellationToken: ct))).ToList();
            await tx.CommitAsync(ct);
        }
        int executed = 0, failed = 0;
        foreach (var (id, tenant) in due)
        {
            try
            {
                var keys = (await conn.QueryAsync<string>(new CommandDefinition("SELECT storage_key FROM app.tenant_erasure_objects(@id)",
                    new { id }, cancellationToken: ct))).ToList();
                foreach (var k in keys) await blobs.DeleteAsync(k, ct);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteScalarAsync<string>(new CommandDefinition("SELECT app.execute_tenant_erasure(@id, @n)::text",
                    new { id, n = (long)keys.Count }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                executed++;
                log.LogWarning("Office erased: request={RequestId} tenant={TenantId} blobs={Blobs}", id, tenant, keys.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                log.LogError("Office erasure failed: request={RequestId} error={Error}", id, ex is PostgresException pg ? pg.MessageText : ex.GetType().Name);
            }
        }
        return new(executed, failed);
    }
}
