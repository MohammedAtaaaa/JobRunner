using JobRunner.Api.Data;
using JobRunner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Workers;

public class JobWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<JobWorker> _logger;

    public JobWorker(IServiceScopeFactory scopeFactory, IConfiguration config, ILogger<JobWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
    }

    private int WorkerCount => _config.GetValue("JobRunner:WorkerCount", 3);
    private TimeSpan LeaseTimeout =>
        TimeSpan.FromSeconds(_config.GetValue("JobRunner:LeaseTimeoutSeconds", 30));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Starting {Count} workers, lease timeout {Lease}s",
            WorkerCount, LeaseTimeout.TotalSeconds);

        var loops = Enumerable.Range(1, WorkerCount)
            .Select(i => RunWorkerAsync($"worker-{i}", stoppingToken));

        await Task.WhenAll(loops);
    }

    private async Task RunWorkerAsync(string workerId, CancellationToken stoppingToken)
    {
        _logger.LogInformation("{WorkerId} started", workerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var reclaimed = await ReclaimStale(db, stoppingToken);
                if (reclaimed > 0)
                    _logger.LogWarning("{WorkerId} reclaimed {Count} stale job(s)", workerId, reclaimed);

                var job = await ClaimNext(db, workerId, stoppingToken);

                if (job is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }

                await Execute(db, job, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{WorkerId} loop error", workerId);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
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

    private async Task Execute(AppDbContext db, Job job, CancellationToken ct)
    {
        _logger.LogInformation("{Type} {Id} started (attempt {Attempt}/{Max})",
            job.Type, job.Id, job.Attempts, job.MaxAttempts);

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatAsync(job.Id, heartbeatCts.Token);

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
            }
            else
            {
                job.Status = JobStatus.Dead;
                _logger.LogError("{Id} is DEAD after {Attempts} attempts: {Error}",
                    job.Id, job.Attempts, ex.Message);
            }
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }

            job.LockedAt = null;
            job.LockedBy = null;
        }

        await db.SaveChangesAsync(ct);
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
}
