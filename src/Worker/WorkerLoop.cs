using InvoiceOS.Infrastructure.Jobs;
using Microsoft.Extensions.Options;
using Npgsql;

namespace InvoiceOS.Worker;

public sealed class WorkerLoopOptions
{
    /// <summary>Jobs claimed per round.</summary>
    public int BatchSize { get; set; } = 10;
    /// <summary>Idle wait when no job was claimable.</summary>
    public int IdleDelayMs { get; set; } = 2000;
    /// <summary>Scheduler tick interval (recurring jobs, maintenance).</summary>
    public int SchedulerIntervalSeconds { get; set; } = 30;
}

/// <summary>Claims and runs jobs until stopped. Each job runs under its own fenced lease; a crash mid-job leaves the lease to expire and the
/// job is re-claimed with a higher fencing token (stale writers are rejected by the database).</summary>
public sealed class WorkerLoop(JobRunner runner, JobScheduler scheduler, IOptions<WorkerLoopOptions> options, ILogger<WorkerLoop> log) : BackgroundService
{
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}"[..Math.Min(100, Environment.MachineName.Length + 50)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        var nextTick = DateTimeOffset.MinValue;
        log.LogInformation("Worker {WorkerId} started", _workerId);
        while (!stoppingToken.IsCancellationRequested)
        {
            var ran = 0;
            try
            {
                if (DateTimeOffset.UtcNow >= nextTick)
                {
                    await scheduler.TickAsync(stoppingToken);
                    nextTick = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, o.SchedulerIntervalSeconds));
                }
                ran = await runner.RunOnceAsync(_workerId, Math.Clamp(o.BatchSize, 1, 100), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException)
            {
                log.LogWarning("Worker round failed: {Type}; backing off", e.GetType().Name);
                ran = 0;
            }
            if (ran == 0) await Task.Delay(Math.Max(100, o.IdleDelayMs), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
