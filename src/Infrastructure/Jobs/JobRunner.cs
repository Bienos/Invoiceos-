using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Automate;
using InvoiceOS.Infrastructure.Features.Bank;
using InvoiceOS.Infrastructure.Features.Billing;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Features.Guard;
using InvoiceOS.Infrastructure.Features.Platform;
using InvoiceOS.Infrastructure.Gateways;
using InvoiceOS.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InvoiceOS.Infrastructure.Jobs;

public sealed record ImportPayload(Guid ImportId);

/// <summary>Outcome of one job execution: complete with a small result, or defer (re-queue later without consuming an attempt).</summary>
public sealed record JobOutcome(object? Result, TimeSpan? DeferFor = null, string? DeferReason = null)
{
    public static JobOutcome Done(object? result = null) => new(result);
    public static JobOutcome Defer(TimeSpan delay, string reason) => new(null, delay, reason);
}

/// <summary>
/// Claims and executes jobs. Every tenant transaction a handler opens asserts the fencing token (row lock until commit), so a worker
/// whose lease expired cannot persist results. Heartbeats extend the lease while a handler runs; losing the lease cancels the handler.
/// Logs carry job id/kind/codes only, never payloads.
/// </summary>
public sealed class JobRunner(
    JobClient jobs, Db worker, ILogger<JobRunner> log, TimeProvider time,
    DocumentImportProcessor documentImports, BankImportProcessor bankImports, OrderImportProcessor orderImports, PostingService postings,
    ReconRunProcessor recon, RecurringService recurring, KsefSyncProcessor sync, SubmissionProcessor submissions, DataExportService exports,
    AiSuggestionService ai)
{
    public static readonly IReadOnlyList<string> Kinds =
    [
        "import.xml", "import.erp", "import.bank", "import.orders", "import.posting_confirmation", "recon.run", "rules.apply", "billing.recurring",
        ConnectionService.SyncJobKind, InvoiceService.SubmitJobKind, SubmissionProcessor.ReconcileJobKind, SubmissionProcessor.FetchUpoJobKind, DataExportService.JobKind, AiSuggestionService.JobKind,
    ];

    public async Task<int> RunOnceAsync(string workerId, int max, CancellationToken ct, IReadOnlyCollection<string>? kinds = null)
    {
        var claimed = await jobs.ClaimAsync(workerId, kinds ?? Kinds, Math.Clamp(max, 1, 100), ct);
        if (claimed.Count == 0) return 0;
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(max, 1, 16), CancellationToken = ct },
            async (job, c) => await ExecuteAsync(job, c));
        return claimed.Count;
    }

    public async Task ExecuteAsync(ClaimedJob job, CancellationToken ct)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(job, run, heartbeatStop.Token);
        var started = time.GetTimestamp();
        try
        {
            var outcome = await DispatchAsync(job, run.Token);
            if (outcome.DeferFor is { } delay)
            {
                var st = await DeferAsync(job, outcome.DeferReason ?? "DEFERRED", delay, ct);
                log.LogInformation("Job {Id} {Kind} deferred {Seconds}s ({Status})", job.Id, job.Kind, (int)delay.TotalSeconds, st);
            }
            else
            {
                var ok = await jobs.CompleteAsync(job, outcome.Result, ct);
                log.LogInformation("Job {Id} {Kind} completed in {Ms} ms (fenced={Ok})", job.Id, job.Kind, (int)time.GetElapsedTime(started).TotalMilliseconds, ok);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var (code, permanent, retryAfter) = Classify(ex, job);
            var status = await jobs.FailAsync(job, code, retryAfter, permanent, CancellationToken.None);
            log.LogWarning("Job {Id} {Kind} failed code={Code} permanent={Permanent} → {Status}", job.Id, job.Kind, code, permanent, status);
            if (status is "FAILED" or "DEAD") await OnTerminalFailureAsync(job, code);
        }
        finally
        {
            await heartbeatStop.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    private async Task HeartbeatAsync(ClaimedJob job, CancellationTokenSource run, CancellationToken stop)
    {
        var lease = job.LeaseExpiresAt - time.GetUtcNow();
        var every = TimeSpan.FromSeconds(Math.Clamp(lease.TotalSeconds / 3, 5, 120));
        var extend = TimeSpan.FromSeconds(Math.Clamp(lease.TotalSeconds, 30, 3600));
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(every, time, stop);
            bool alive;
            try { alive = await jobs.HeartbeatAsync(job, extend, stop); }
            catch (NpgsqlException) { continue; } // transient; the fence check at commit is authoritative
            if (!alive)
            {
                log.LogWarning("Job {Id} {Kind} lost its lease; cancelling", job.Id, job.Kind);
                await run.CancelAsync();
                return;
            }
        }
    }

    private async Task<string> DeferAsync(ClaimedJob job, string reason, TimeSpan delay, CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<string>(new CommandDefinition("SELECT app.job_defer(@Id, @FencingToken, @reason, @secs)",
            new { job.Id, job.FencingToken, reason, secs = (int)Math.Ceiling(delay.TotalSeconds) }, cancellationToken: ct)) ?? "STALE";
    }

    public static AccessContext ContextFor(ClaimedJob job) => AccessContext.System(job.TenantId, job.CompanyId, ActorKind.Worker) with { UserId = job.RequestedBy };

    private Task<T> InTenant<T>(ClaimedJob job, Func<DbSession, Task<T>> work, CancellationToken ct) =>
        worker.RunAsync(ContextFor(job), async s =>
        {
            await s.AssertFenceAsync(job);
            return await work(s);
        }, ct);

    private async Task<JobOutcome> DispatchAsync(ClaimedJob job, CancellationToken ct)
    {
        if (job.CompanyId is null) throw new AppException(AppErrorKind.Validation, "JOB_WITHOUT_COMPANY", "Job has no company scope.");
        switch (job.Kind)
        {
            case "import.xml":
                await InTenant(job, async s => { await documentImports.ProcessXmlAsync(s, job, job.PayloadAs<ImportPayload>().ImportId); return 0; }, ct);
                return JobOutcome.Done();
            case "import.erp":
                await InTenant(job, async s => { await documentImports.ProcessErpAsync(s, job, job.PayloadAs<ImportPayload>().ImportId); return 0; }, ct);
                return JobOutcome.Done();
            case "import.bank":
                await InTenant(job, async s => { await bankImports.ProcessAsync(s, job, job.PayloadAs<ImportPayload>().ImportId); return 0; }, ct);
                return JobOutcome.Done();
            case "import.orders":
                await InTenant(job, async s => { await orderImports.ProcessAsync(s, job, job.PayloadAs<ImportPayload>().ImportId); return 0; }, ct);
                return JobOutcome.Done();
            case "import.posting_confirmation":
                await InTenant(job, async s => { await postings.ProcessConfirmationAsync(s, job, job.PayloadAs<ImportPayload>().ImportId); return 0; }, ct);
                return JobOutcome.Done();
            case "recon.run":
                return JobOutcome.Done(new { runId = await InTenant(job, s => recon.RunAsync(s, job), ct) });
            case "rules.apply":
                return JobOutcome.Done(new { proposals = await InTenant(job, s => PostingService.ApplyAsync(s, job), ct) });
            case "billing.recurring":
                return JobOutcome.Done(new { drafts = await InTenant(job, s => recurring.GenerateDueAsync(s, job), ct) });
            case DataExportService.JobKind:
                await InTenant(job, async s => { await exports.ProcessAsync(s, job); return 0; }, ct);
                return JobOutcome.Done();
            case AiSuggestionService.JobKind:
                return JobOutcome.Done(new { suggestions = await InTenant(job, s => ai.ProcessAsync(s, job, ct), ct) });
            case ConnectionService.SyncJobKind:
            {
                var r = await sync.RunAsync(ContextFor(job), job, ct);
                if (r.RetryAfter is { } wait) return JobOutcome.Defer(wait, r.Result);
                if (r.Continue)
                {
                    var p = job.PayloadAs<SyncPayload>();
                    await InTenant(job, s => s.EnqueueAsync(new JobRequest(ConnectionService.SyncJobKind, $"cont:{job.Id:N}", job.CompanyId, p, Priority: 30, MaxAttempts: 10,
                        RequestedBy: job.RequestedBy, ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch)), ct);
                }
                return JobOutcome.Done(new { result = r.Result, documents = r.Documents, continued = r.Continue });
            }
            case InvoiceService.SubmitJobKind:
                return JobOutcome.Done(new { result = (await submissions.SubmitAsync(ContextFor(job), job, ct)).Result });
            case SubmissionProcessor.ReconcileJobKind:
                return JobOutcome.Done(new { result = (await submissions.ReconcileAsync(ContextFor(job), job, ct)).Result });
            case SubmissionProcessor.FetchUpoJobKind:
                return JobOutcome.Done(new { result = (await submissions.FetchUpoAsync(ContextFor(job), job, ct)).Result });
            default:
                throw new AppException(AppErrorKind.Validation, "JOB_KIND_UNKNOWN", "Unknown job kind.");
        }
    }

    internal (string Code, bool Permanent, TimeSpan RetryAfter) Classify(Exception ex, ClaimedJob job)
    {
        var backoff = TimeSpan.FromSeconds(Math.Min(3600, 15 * Math.Pow(2, Math.Clamp(job.Attempts - 1, 0, 10))) + Random.Shared.Next(0, 10));
        return ex switch
        {
            AppException a when a.Kind == AppErrorKind.Unavailable => (a.Code, false, backoff),
            AppException a => (a.Code, true, TimeSpan.Zero),
            DomainException d => (d.Code, true, TimeSpan.Zero),
            GatewayException g => (g.Code, !g.Retryable, g.RetryAfterSeconds is { } s ? TimeSpan.FromSeconds(Math.Clamp(s, 1, 3600)) : backoff),
            PostgresException p when p.SqlState == "40001" && p.MessageText is "JOB_FENCE_LOST" or "JOB_FENCE_MISMATCH" or "JOB_CANCELLED" => (p.MessageText, true, TimeSpan.Zero),
            PostgresException p when p.SqlState == "42501" && p.MessageText is "KILL_SWITCH_ACTIVE" or "CONNECTION_REVOKED" or "REQUESTER_REVOKED" => (p.MessageText, true, TimeSpan.Zero),
            PostgresException p when p.SqlState is "40001" or "40P01" or "55P03" => ("DB_CONFLICT", false, backoff),
            PostgresException p when p.SqlState == "P0001" => (p.MessageText.Length <= 60 ? p.MessageText : "DB_RULE", true, TimeSpan.Zero),
            NpgsqlException => ("DB_UNAVAILABLE", false, backoff),
            OperationCanceledException => ("LEASE_LOST_OR_CANCELLED", false, backoff),
            _ => ("UNEXPECTED_" + ex.GetType().Name.ToUpperInvariant()[..Math.Min(40, ex.GetType().Name.Length)], false, backoff),
        };
    }

    /// <summary>Makes terminal failures visible on the owning business object; never touches objects whose external outcome may be unknown.</summary>
    private async Task OnTerminalFailureAsync(ClaimedJob job, string code)
    {
        if (job.CompanyId is null) return;
        try
        {
            await worker.RunAsync(ContextFor(job), async s =>
            {
                switch (job.Kind)
                {
                    case "import.xml" or "import.erp" or "import.bank" or "import.orders" or "import.posting_confirmation":
                        await DocumentImportProcessor.FailAsync(s, job.CompanyId.Value, job.PayloadAs<ImportPayload>().ImportId, code);
                        break;
                    case DataExportService.JobKind:
                        await DataExportService.FailAsync(s, job.CompanyId.Value, job.PayloadAs<DataExportPayload>().ExportId, code);
                        break;
                    case InvoiceService.SubmitJobKind:
                        // Only before any attempt was recorded (status still Queued): nothing can have been sent.
                        await s.ExecuteAsync("UPDATE app.invoices SET status = 'Failed', updated_at = now(), row_version = row_version + 1 WHERE company_id = @c AND id = @id AND status = 'Queued'",
                            new { c = job.CompanyId, id = job.PayloadAs<SubmitPayload>().InvoiceId });
                        break;
                }
            }, CancellationToken.None);
        }
        catch (Exception e) when (e is NpgsqlException or AppException or InvalidOperationException)
        {
            log.LogWarning("Job {Id} terminal-failure bookkeeping failed: {Type}", job.Id, e.GetType().Name);
        }
    }
}

/// <summary>Periodic producers (cross-tenant, through SECURITY DEFINER functions owned by the migration role).</summary>
/// <summary>Queue health snapshot (counts only).</summary>
public sealed record JobBacklog(long Ready, long Deferred, long Running, long Dead24h, long OldestReadySeconds);

public sealed class JobScheduler(Db worker, TimeProvider time, IBlobStore blobs, RetentionPolicy retention, ILogger<JobScheduler> log, MasterKeyRewrapper? rewrapper = null,
    Audit.AuditAnchorService? anchors = null, TenantErasureService? erasure = null,
    KeyRetirementService? keyRetirement = null)
{
    /// <summary>Event id of the backlog log line; the CloudWatch metric filters in infra/aws/monitoring.tf match on it.</summary>
    public static readonly EventId BacklogEvent = new(4100, "JobBacklog");

    public async Task<JobBacklog> BacklogAsync(CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<JobBacklog>(new CommandDefinition(
            "SELECT ready, deferred, running, dead_24h AS dead24h, oldest_ready_seconds AS oldestreadyseconds FROM app.job_backlog()", cancellationToken: ct));
    }

    private DateTimeOffset _lastRecurring = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRetention = DateTimeOffset.MinValue;

    /// <summary>Purges old finished jobs of re-runnable kinds and erases blobs of expired exports (privacy R-4/R-5).
    /// The blob is deleted before the erasure is recorded: a crash in between only repeats an idempotent delete.</summary>
    public async Task<(int Jobs, int Blobs)> RunRetentionAsync(CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        var jobs = await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT app.purge_finished_jobs(@d, @n)",
            new { d = retention.JobRetentionDays, n = retention.BatchSize }, cancellationToken: ct));
        var pending = (await conn.QueryAsync<(Guid TenantId, Guid CompanyId, Guid ObjectId, string StorageKey)>(new CommandDefinition(
            "SELECT tenant_id, company_id, object_id, storage_key FROM app.expired_export_objects(@n)", new { n = retention.BatchSize }, cancellationToken: ct))).ToList();
        var erased = 0;
        foreach (var o in pending)
        {
            await blobs.DeleteAsync(o.StorageKey, ct);
            if (await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT app.record_export_erasure(@TenantId, @CompanyId, @ObjectId)",
                    new { o.TenantId, o.CompanyId, o.ObjectId }, cancellationToken: ct))) erased++;
        }
        return (jobs, erased);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        var sync = await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT app.enqueue_periodic_ksef_sync(@b)",
            new { b = (now.ToUnixTimeSeconds() / 1800).ToString(System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken: ct));
        var recurringJobs = 0;
        if (now - _lastRecurring > TimeSpan.FromHours(1))
        {
            recurringJobs = await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT app.enqueue_due_recurring(@d)",
                new { d = DateOnly.FromDateTime(now.UtcDateTime) }, cancellationToken: ct));
            _lastRecurring = now;
        }
        var expired = await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT app.expire_data_exports()", cancellationToken: ct));
        if (now - _lastRetention > TimeSpan.FromHours(1))
        {
            var (jobs, erased) = await RunRetentionAsync(ct);
            _lastRetention = now;
            await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT app.record_weekly_active_offices()", cancellationToken: ct));
            if (jobs + erased > 0) log.LogInformation("Retention purged jobs={Jobs}; erased export blobs={Blobs}", jobs, erased);
            if (rewrapper is not null)
            {
                var rw = await rewrapper.RunAsync(200, ct);
                if (rw.Rewrapped + rw.Failed > 0) log.LogWarning("Master-key re-wrap: rewrapped={Rewrapped} failed={Failed}", rw.Rewrapped, rw.Failed);
            }
            if (keyRetirement is not null)
            {
                var kr = await keyRetirement.RunAsync(null, ct);
                if (kr.Failed > 0) log.LogWarning("Key retirement: {Failed} objects could not be re-encrypted", kr.Failed);
            }
            if (erasure is not null)
            {
                var er = await erasure.RunAsync(ct);
                if (er.Executed + er.Failed > 0) log.LogWarning("Office erasure: executed={Executed} failed={Failed}", er.Executed, er.Failed);
            }
            if (anchors is not null)
            {
                var an = await anchors.RunAsync(1000, ct);
                if (an.Anchored + an.Broken + an.Failed > 0)
                    log.LogInformation("Audit anchors: anchored={Anchored} broken={Broken} failed={Failed}", an.Anchored, an.Broken, an.Failed);
            }
        }
        var b = await BacklogAsync(ct);
        log.LogInformation(BacklogEvent, "Job backlog ready={Ready} deferred={Deferred} running={Running} dead24h={Dead24h} oldestReadySeconds={OldestReadySeconds}",
            b.Ready, b.Deferred, b.Running, b.Dead24h, b.OldestReadySeconds);
        if (sync + recurringJobs + expired > 0) log.LogInformation("Scheduler enqueued sync={Sync} recurring={Recurring}; expired exports={Expired}", sync, recurringJobs, expired);
    }
}
