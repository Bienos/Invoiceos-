using System.Text.Json;
using Dapper;
using InvoiceOS.Infrastructure.Database;

namespace InvoiceOS.Infrastructure.Jobs;

public sealed record JobRequest(
    string Kind,
    string IdempotencyKey,
    Guid? CompanyId,
    object? Payload = null,
    int Priority = 0,
    DateTimeOffset? RunAfter = null,
    int MaxAttempts = 8,
    Guid? RequestedBy = null,
    Guid? ConnectionId = null,
    int? ConnectionEpoch = null);

public sealed record ClaimedJob
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }
    public Guid? CompanyId { get; init; }
    public string Kind { get; init; } = "";
    public string Payload { get; init; } = "{}";
    public string IdempotencyKey { get; init; } = "";
    public int Attempts { get; init; }
    public int MaxAttempts { get; init; }
    public long FencingToken { get; init; }
    public DateTimeOffset LeaseExpiresAt { get; init; }
    public Guid? RequestedBy { get; init; }
    public Guid? ConnectionId { get; init; }
    public int? ConnectionEpoch { get; init; }

    public T PayloadAs<T>() => JsonSerializer.Deserialize<T>(Payload, DbSession.Json)!;
}

public sealed record EnqueueResult(Guid JobId, bool Created);

/// <summary>Transactional outbox: jobs are enqueued inside the same transaction as the state change that requires them.</summary>
public static class JobQueue
{
    public static async Task<EnqueueResult> EnqueueAsync(this DbSession s, JobRequest r)
    {
        var payload = r.Payload is null ? "{}" : JsonSerializer.Serialize(r.Payload, DbSession.Json);
        var row = await s.QuerySingleOrDefaultAsync<(Guid Id, bool Created)>("""
            WITH ins AS (
              INSERT INTO app.jobs (tenant_id, company_id, kind, payload, idempotency_key, priority, run_after, max_attempts, requested_by, connection_id, connection_epoch)
              VALUES (app.tenant_id(), @CompanyId, @Kind, @payload::jsonb, @IdempotencyKey, @Priority, coalesce(@RunAfter, now()), @MaxAttempts, @RequestedBy, @ConnectionId, @ConnectionEpoch)
              ON CONFLICT (tenant_id, kind, idempotency_key) DO NOTHING
              RETURNING id)
            SELECT id, true FROM ins
            UNION ALL
            SELECT id, false FROM app.jobs WHERE tenant_id = app.tenant_id() AND kind = @Kind AND idempotency_key = @IdempotencyKey AND NOT EXISTS (SELECT 1 FROM ins)
            """, new { r.CompanyId, r.Kind, payload, r.IdempotencyKey, r.Priority, r.RunAfter, r.MaxAttempts, r.RequestedBy, r.ConnectionId, r.ConnectionEpoch });
        return new EnqueueResult(row.Id, row.Created);
    }

    /// <summary>Must be called in the transaction that persists a job's results (locks the job row until commit).</summary>
    public static Task AssertFenceAsync(this DbSession s, ClaimedJob job) =>
        s.ExecuteAsync("SELECT app.job_assert_fence(@Id, @FencingToken)", new { job.Id, job.FencingToken });
}

/// <summary>Worker-side job operations (cross-tenant claim through SECURITY DEFINER functions).</summary>
public sealed class JobClient(Db workerDb)
{
    public async Task<IReadOnlyList<ClaimedJob>> ClaimAsync(string workerId, IReadOnlyCollection<string>? kinds, int max, CancellationToken ct)
    {
        await using var conn = await workerDb.DataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<ClaimedJob>(new CommandDefinition(
            "SELECT id, tenant_id, company_id, kind, payload::text AS payload, idempotency_key, attempts, max_attempts, fencing_token, lease_expires_at, requested_by, connection_id, connection_epoch FROM app.claim_jobs(@workerId, @kinds, @max)",
            new { workerId, kinds = kinds?.ToArray(), max }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<bool> HeartbeatAsync(ClaimedJob job, TimeSpan extend, CancellationToken ct)
    {
        await using var conn = await workerDb.DataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT app.job_heartbeat(@Id, @FencingToken, @secs)",
            new { job.Id, job.FencingToken, secs = (int)extend.TotalSeconds }, cancellationToken: ct));
    }

    public async Task<bool> CompleteAsync(ClaimedJob job, object? result, CancellationToken ct)
    {
        await using var conn = await workerDb.DataSource.OpenConnectionAsync(ct);
        var json = result is null ? null : JsonSerializer.Serialize(result, DbSession.Json);
        return await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT app.job_complete(@Id, @FencingToken, @json::jsonb)",
            new { job.Id, job.FencingToken, json }, cancellationToken: ct));
    }

    public async Task<string> FailAsync(ClaimedJob job, string errorCode, TimeSpan retryAfter, bool permanent, CancellationToken ct)
    {
        await using var conn = await workerDb.DataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<string>(new CommandDefinition("SELECT app.job_fail(@Id, @FencingToken, @errorCode, @secs, @permanent)",
            new { job.Id, job.FencingToken, errorCode, secs = (int)retryAfter.TotalSeconds, permanent }, cancellationToken: ct)) ?? "STALE";
    }

    public async Task<IReadOnlyList<(string Status, string Kind, long Count, DateTimeOffset Oldest)>> StatsAsync(CancellationToken ct)
    {
        await using var conn = await workerDb.DataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<(string, string, long, DateTimeOffset)>(new CommandDefinition("SELECT status, kind, n, oldest FROM app.job_stats()", cancellationToken: ct));
        return rows.ToList();
    }
}
