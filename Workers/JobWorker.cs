using JobRunner.Api.Data;
using JobRunner.Api.Demo;
using JobRunner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Workers;

public class JobWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<JobWorker> _logger;
    private readonly DemoWorkerControl _control;
    private readonly DemoOptions _demo;

    public JobWorker(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<JobWorker> logger,
        DemoWorkerControl control,
        DemoOptions demo)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
        _control = control;
        _demo = demo;
    }

    private int WorkerCount => _config.GetValue("JobRunner:WorkerCount", 3);
    private TimeSpan LeaseTimeout =>
        TimeSpan.FromSeconds(_config.GetValue("JobRunner:LeaseTimeoutSeconds", 30));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Starting {Count} workers, lease timeout {Lease}s",
            WorkerCount, LeaseTimeout.TotalSeconds);

        var supervisors = Enumerable.Range(1, WorkerCount)
            .Select(i => SuperviseAsync($"worker-{i}", stoppingToken));

        await Task.WhenAll(supervisors);
    }

    /// <summary>
    /// Keeps one worker alive. A worker normally runs until shutdown; the demo's kill button
    /// ends its loop early, and this brings it back after a pause so the pool recovers.
    /// </summary>
    private async Task SuperviseAsync(string workerId, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var abort = _control.Register(workerId);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, abort.Token);

            var killed = await RunWorkerAsync(workerId, linked.Token, abort);

            if (!killed)
                break;

            var pause = TimeSpan.FromSeconds(Math.Max(3, _demo.WorkerRestartSeconds));
            _control.SetState(workerId, WorkerState.Restarting);
            _control.Record("worker", $"{workerId} is down; coming back in {pause.TotalSeconds:0}s");
            _logger.LogWarning("{WorkerId} was killed on purpose; restarting in {Pause}s",
                workerId, pause.TotalSeconds);

            try
            {
                await Task.Delay(pause, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _control.SetState(workerId, WorkerState.Stopped);
    }

    /// <returns>true when the loop ended because the demo killed this worker.</returns>
    private async Task<bool> RunWorkerAsync(string workerId, CancellationToken ct, CancellationTokenSource abort)
    {
        _logger.LogInformation("{WorkerId} started", workerId);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var reclaimed = await ReclaimStale(db, ct);
                if (reclaimed > 0)
                {
                    _logger.LogWarning("{WorkerId} reclaimed {Count} stale job(s)", workerId, reclaimed);
                    _control.Record("reclaim", $"{workerId} reclaimed {reclaimed} job(s) whose lease had expired");
                }

                var job = await ClaimNext(db, workerId, ct);

                if (job is null)
                {
                    _control.SetState(workerId, WorkerState.Idle);
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }

                _control.SetState(workerId, WorkerState.Running, job.Id, job.Type);
                _control.Record("claim",
                    $"{workerId} claimed {job.Type} {Short(job.Id)} (attempt {job.Attempts}/{job.MaxAttempts})");

                var outcome = await Execute(db, job, workerId, ct, abort);

                if (outcome == ExecutionOutcome.Killed)
                    return true;

                _control.SetState(workerId, WorkerState.Idle);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{WorkerId} loop error", workerId);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        return abort.IsCancellationRequested;
    }

    private async Task<int> ReclaimStale(AppDbContext db, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - LeaseTimeout;

        return await db.Database.ExecuteSqlRawAsync(@"
            UPDATE ""Jobs""
            SET ""Status"" = CASE
                    WHEN ""Attempts"" >= ""MaxAttempts"" THEN 'Dead'
                    ELSE 'Pending'
                END,
                ""LockedAt"" = NULL,
                ""LockedBy"" = NULL
            WHERE ""Status"" = 'Running'
              AND ""LockedAt"" < {0}",
            new object[] { cutoff }, ct);
    }

    private async Task<Job?> ClaimNext(AppDbContext db, string workerId, CancellationToken ct)
    {
        var sql = $@"
            UPDATE ""Jobs""
            SET ""Status""     = '{JobStatus.Running}',
                ""LockedAt""   = now(),
                ""LockedBy""   = {{0}},
                ""Attempts""   = ""Attempts"" + 1
            WHERE ""Id"" = (
                SELECT ""Id"" FROM ""Jobs""
                WHERE ""Status"" = '{JobStatus.Pending}' AND ""RunAt"" <= now()
                ORDER BY ""RunAt""
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            RETURNING *;";

        var claimed = await db.Jobs
            .FromSqlRaw(sql, workerId)
            .ToListAsync(ct);

        return claimed.FirstOrDefault();
    }

    private enum ExecutionOutcome
    {
        Completed,
        Killed
    }

    private async Task<ExecutionOutcome> Execute(
        AppDbContext db, Job job, string workerId, CancellationToken ct, CancellationTokenSource abort)
    {
        _logger.LogInformation("{Type} {Id} started (attempt {Attempt}/{Max})",
            job.Type, job.Id, job.Attempts, job.MaxAttempts);

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatAsync(job.Id, heartbeatCts.Token);
        var killed = false;

        try
        {
            switch (job.Type)
            {
                case "demo.sleep":
                    var seconds = int.TryParse(job.Payload, out var s) && s > 0 ? s : 3;
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                    break;

                case "demo.fail":
                    throw new InvalidOperationException("boom - demo failure");

                default:
                    throw new InvalidOperationException($"Unknown job type '{job.Type}'");
            }

            job.Status = JobStatus.Succeeded;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.LastError = null;
            _logger.LogInformation("Succeeded {Id}", job.Id);
            _control.Record("ok", $"{workerId} finished {job.Type} {Short(job.Id)}");
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            // The demo kill button. The row is left exactly as it is: still Running, still
            // locked by this worker, with a lease nobody will renew. Writing a status here
            // would turn the demo into a simulation of a crash instead of a crash.
            killed = true;
            _logger.LogWarning(
                "{WorkerId} killed while running {Id}; the lease will expire and another worker will reclaim it",
                workerId, job.Id);
            _control.Record("killed",
                $"{workerId} died while running {job.Type} {Short(job.Id)}; lease left to expire");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            job.LastError = ex.Message;

            if (job.Attempts < job.MaxAttempts)
            {
                var delay = TimeSpan.FromSeconds(Math.Pow(2, job.Attempts));
                job.Status = JobStatus.Pending;
                job.RunAt = DateTimeOffset.UtcNow.Add(delay);

                _logger.LogWarning("Failed {Id} (attempt {Attempt}/{Max}), retry in {Delay}s: {Error}",
                    job.Id, job.Attempts, job.MaxAttempts, delay.TotalSeconds, ex.Message);
                _control.Record("retry",
                    $"{workerId} failed {Short(job.Id)}, retry in {delay.TotalSeconds:0}s: {ex.Message}");
            }
            else
            {
                job.Status = JobStatus.Dead;
                _logger.LogError("{Id} is DEAD after {Attempts} attempts: {Error}",
                    job.Id, job.Attempts, ex.Message);
                _control.Record("dead",
                    $"{Short(job.Id)} is dead after {job.Attempts} attempts: {ex.Message}");
            }
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }

        if (killed)
            return ExecutionOutcome.Killed;

        job.LockedAt = null;
        job.LockedBy = null;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Shutting down mid-write: the lease expires and the job comes back. Same as before.
        }

        return ExecutionOutcome.Completed;
    }

    private async Task HeartbeatAsync(Guid jobId, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, LeaseTimeout.TotalSeconds / 3.0));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                await db.Database.ExecuteSqlRawAsync(
                    @"UPDATE ""Jobs"" SET ""LockedAt"" = now() WHERE ""Id"" = {0} AND ""Status"" = 'Running'",
                    new object[] { jobId }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Heartbeat failed for {Id}", jobId);
            }
        }
    }

    private static string Short(Guid id) => id.ToString("N")[..8];
}
