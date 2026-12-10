using JobRunner.Api.Data;
using JobRunner.Api.Models;
using Microsoft.EntityFrameworkCore;
using NCrontab;

namespace JobRunner.Api.Workers;

public class RecurringScheduler : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RecurringScheduler> _logger;

    public RecurringScheduler(IServiceScopeFactory scopeFactory, ILogger<RecurringScheduler> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Recurring scheduler started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await TickAsync(db, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduler tick failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task TickAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        var due = await db.RecurringJobs
            .Where(r => r.Enabled && r.NextRunAt <= now)
            .OrderBy(r => r.NextRunAt)
            .Take(20)
            .ToListAsync(ct);

        foreach (var recurring in due)
        {
            var occurrence = recurring.NextRunAt;
            var key = $"{recurring.Name}:{occurrence.UtcDateTime:yyyyMMddHHmmss}";

            var alreadyQueued = await db.Jobs.AnyAsync(j => j.IdempotencyKey == key, ct);

            if (!alreadyQueued)
            {
                db.Jobs.Add(new Job
                {
                    Type = recurring.Type,
                    Payload = recurring.Payload,
                    RunAt = now,
                    RecurringJobId = recurring.Id,
                    IdempotencyKey = key
                });
            }

            var schedule = CrontabSchedule.Parse(recurring.Cron);
            var next = schedule.GetNextOccurrence(occurrence.UtcDateTime);
            recurring.NextRunAt = new DateTimeOffset(DateTime.SpecifyKind(next, DateTimeKind.Utc));
            recurring.LastEnqueuedAt = now;

            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Recurring {Name}: occurrence {Occurrence:o} -> job key {Key} (duplicate: {Duplicate}), next {Next:o}",
                recurring.Name, occurrence, key, alreadyQueued, recurring.NextRunAt);
        }
    }
}
