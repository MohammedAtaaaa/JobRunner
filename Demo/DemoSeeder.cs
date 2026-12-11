using System.Globalization;
using JobRunner.Api.Data;
using JobRunner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Demo;

/// <summary>
/// Keeps the demo database small and never empty: seeds a little history on first start,
/// enqueues a short job when the queue goes quiet, and deletes finished jobs after a while.
/// Every row it writes is a real job that the real workers run. The history it seeds on first
/// start is the one exception: those rows are past results written directly, and they carry an
/// IdempotencyKey of "seed:..." so anyone reading the API can see they were seeded, not run.
/// </summary>
public class DemoSeeder : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DemoSeeder> _logger;
    private readonly DemoOptions _options;
    private readonly DemoWorkerControl _control;

    public DemoSeeder(
        IServiceScopeFactory scopeFactory,
        ILogger<DemoSeeder> logger,
        DemoOptions options,
        DemoWorkerControl control)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options;
        _control = control;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Demo seeder started (seed {Seed} jobs, keep-alive every {Keep}s)",
            _options.SeedJobs, _options.KeepAliveSeconds);

        var seeded = false;
        var lastKeepAlive = DateTimeOffset.MinValue;
        var lastCleanup = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(seeded ? Tick : TimeSpan.FromSeconds(3), stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTimeOffset.UtcNow;

                if (!seeded)
                {
                    await SeedAsync(db, stoppingToken);
                    seeded = true;
                    lastKeepAlive = now;
                    lastCleanup = now;
                    continue;
                }

                if ((now - lastKeepAlive).TotalSeconds >= Math.Max(10, _options.KeepAliveSeconds))
                {
                    await KeepAliveAsync(db, stoppingToken);
                    lastKeepAlive = now;
                }

                if ((now - lastCleanup).TotalSeconds >= 60)
                {
                    await CleanupAsync(db, stoppingToken);
                    lastCleanup = now;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Demo seeder tick failed");
            }
        }
    }

    private async Task SeedAsync(AppDbContext db, CancellationToken ct)
    {
        var existing = await db.Jobs.CountAsync(ct);

        if (existing >= _options.SeedJobs)
        {
            _logger.LogInformation("Demo seed skipped: {Count} jobs already in the table", existing);
            return;
        }

        var now = DateTimeOffset.UtcNow;

        var seed = new List<Job>
        {
            Finished("demo.sleep", 4, now.AddMinutes(-9), 1),
            Finished("demo.sleep", 2, now.AddMinutes(-6), 1),
            Finished("demo.fail", 0, now.AddMinutes(-4), 3, JobStatus.Dead, "boom - demo failure"),
            Finished("demo.sleep", 3, now.AddMinutes(-2), 1),
            Finished("demo.sleep", 1, now.AddSeconds(-40), 1),
            new()
            {
                Type = "demo.sleep",
                Payload = "3",
                Status = JobStatus.Pending,
                CreatedAt = now,
                RunAt = now
            }
        };

        db.Jobs.AddRange(seed);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Demo seeded {Count} jobs", seed.Count);
        _control.Record("seed", $"seeded {seed.Count} jobs so the dashboard is not empty");
    }

    private async Task KeepAliveAsync(AppDbContext db, CancellationToken ct)
    {
        var busy = await db.Jobs.CountAsync(
            j => j.Status == JobStatus.Pending || j.Status == JobStatus.Running, ct);

        if (busy >= 3)
            return;

        db.Jobs.Add(new Job
        {
            Type = "demo.sleep",
            Payload = "4",
            Status = JobStatus.Pending,
            RunAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        _control.Record("seed", "enqueued a small job to keep the queue moving");
    }

    private async Task CleanupAsync(AppDbContext db, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-Math.Max(5, _options.RetentionMinutes));

        var removed = await db.Jobs
            .Where(j => (j.Status == JobStatus.Succeeded || j.Status == JobStatus.Dead)
                        && (j.CompletedAt ?? j.CreatedAt) < cutoff)
            .ExecuteDeleteAsync(ct);

        var total = await db.Jobs.CountAsync(ct);
        var excess = total - _options.MaxStoredJobs;

        if (excess > 0)
        {
            var ids = await db.Jobs
                .Where(j => j.Status == JobStatus.Succeeded || j.Status == JobStatus.Dead)
                .OrderBy(j => j.CreatedAt)
                .Take(excess)
                .Select(j => j.Id)
                .ToListAsync(ct);

            if (ids.Count > 0)
                removed += await db.Jobs.Where(j => ids.Contains(j.Id)).ExecuteDeleteAsync(ct);
        }

        if (removed > 0)
            _logger.LogInformation("Demo cleanup deleted {Count} finished jobs", removed);
    }

    private static Job Finished(
        string type,
        int seconds,
        DateTimeOffset createdAt,
        int attempts,
        string status = JobStatus.Succeeded,
        string? error = null) => new()
    {
        Type = type,
        Payload = seconds > 0 ? seconds.ToString(CultureInfo.InvariantCulture) : "",
        Status = status,
        CreatedAt = createdAt,
        RunAt = createdAt,
        Attempts = attempts,
        CompletedAt = createdAt.AddSeconds(Math.Max(1, seconds)),
        LastError = error,
        IdempotencyKey = $"seed:{type}:{createdAt.UtcDateTime:yyyyMMddHHmmss}"
    };
}
