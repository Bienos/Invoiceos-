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
    /// <summary>Heartbeat file checked by <c>--healthcheck</c> (see WorkerHealth).</summary>
    public string HeartbeatFile { get; set; } = WorkerHealth.DefaultFile;
}

/// <summary>Claims and runs jobs until stopped. Each job runs under its own fenced lease; a crash mid-job leaves the lease to expire and the
/// job is re-claimed with a higher fencing token (stale writers are rejected by the database).</summary>
public sealed class WorkerLoop(JobRunner runner, JobScheduler scheduler, IOptions<WorkerLoopOptions> options, ILogger<WorkerLoop> log) : BackgroundService
{
    private readonly string _workerId = CreateWorkerId(Environment.MachineName, Environment.ProcessId, Guid.NewGuid());

    /// <summary>Lease owner id: host, process and a random suffix, at most 100 characters (the random suffix is always kept so ids stay unique
    /// when containers share host names or PIDs, e.g. PID 1 in every container).</summary>
    internal static string CreateWorkerId(string machineName, int processId, Guid instance)
    {
        var suffix = $":{processId}:{instance:N}";
        var host = machineName.Length > 100 - suffix.Length ? machineName[..(100 - suffix.Length)] : machineName;
        return host + suffix;
    }

    private void Heartbeat(string path)
    {
        try { WorkerHealth.Beat(path, DateTimeOffset.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Heartbeat write failed: {Type}", e.GetType().Name); }
    }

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
                Heartbeat(o.HeartbeatFile);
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
