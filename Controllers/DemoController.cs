using System.Globalization;
using JobRunner.Api.Data;
using JobRunner.Api.Demo;
using JobRunner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Controllers;

/// <summary>
/// The public demo's only write surface. Every route here answers 404 unless
/// JobRunner:Demo:Enabled is true, so a normal deployment cannot reach it even if it knows
/// the path. A visitor can do two things: queue one small job, and kill one worker.
/// </summary>
[ApiController]
[Route("demo")]
public class DemoController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly DemoOptions _options;
    private readonly DemoRateLimiter _limiter;
    private readonly DemoWorkerControl _control;
    private readonly IConfiguration _config;

    public DemoController(
        AppDbContext db,
        DemoOptions options,
        DemoRateLimiter limiter,
        DemoWorkerControl control,
        IConfiguration config)
    {
        _db = db;
        _options = options;
        _limiter = limiter;
        _control = control;
        _config = config;
    }

    public record EnqueueRequest(int? Seconds);

    [HttpPost("jobs")]
    public async Task<IActionResult> Enqueue([FromBody] EnqueueRequest? request)
    {
        if (!_options.Enabled)
            return NotFound();

        // The type is fixed here, not taken from the request: a visitor cannot enqueue an
        // arbitrary job type or a payload the workers would choke on.
        var seconds = Math.Clamp(request?.Seconds ?? 5, 2, 10);
        var depth = await Busy();

        if (!_limiter.TryAllowEnqueue(Visitor(), depth, out var reason))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = reason });

        var job = new Job
        {
            Type = "demo.sleep",
            Payload = seconds.ToString(CultureInfo.InvariantCulture)
        };

        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        _control.Record("visitor", $"a visitor enqueued demo.sleep {seconds}s");

        return Ok(new
        {
            id = job.Id,
            type = job.Type,
            status = job.Status,
            runAt = job.RunAt,
            createdAt = job.CreatedAt,
            message = $"Queued a {seconds}s job. It should be claimed within a second or two."
        });
    }

    [HttpPost("kill")]
    public async Task<IActionResult> Kill()
    {
        if (!_options.Enabled)
            return NotFound();

        if (!_limiter.TryAllowKill(Visitor(), out var reason))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = reason });

        // If a worker already holds a job, kill that one. Most of the time it is the visitor's
        // own job, which is the most convincing version of this.
        if (!_control.TryKillBusyWorker(out var workerId, out var jobId))
        {
            // Otherwise give it something long enough to still be running when we pull the plug.
            if (await Busy() >= _options.MaxQueueDepth)
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { error = "The queue is busy right now. Try again in a few seconds." });

            var seconds = Math.Clamp(_options.KillJobSeconds, 5, 60);

            _db.Jobs.Add(new Job
            {
                Type = "demo.sleep",
                Payload = seconds.ToString(CultureInfo.InvariantCulture)
            });

            await _db.SaveChangesAsync();

            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < deadline && !_control.TryKillBusyWorker(out workerId, out jobId))
                await Task.Delay(200);

            if (string.IsNullOrEmpty(workerId))
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { error = "No worker picked the job up in time. Try again in a few seconds." });
        }

        var leaseSeconds = LeaseTimeoutSeconds();

        return Ok(new
        {
            killed = workerId,
            jobId,
            leaseSeconds,
            message =
                $"Killed {workerId} while it was holding a job. Nothing was rewritten: the row still says Running " +
                $"with a lease nobody renews. In about {leaseSeconds}s another worker will notice the expired lease " +
                "and take the job back, so Attempts goes up and the Worker column changes hands. Watch the feed."
        });
    }

    [HttpGet("state")]
    public async Task<IActionResult> State()
    {
        if (!_options.Enabled)
            return NotFound();

        var counts = await _db.Jobs
            .GroupBy(j => j.Status)
            .Select(g => new { status = g.Key, count = g.Count() })
            .ToListAsync();

        return Ok(new
        {
            workers = _control.Snapshot(),
            events = _control.RecentEvents(8),
            counts,
            leaseTimeoutSeconds = LeaseTimeoutSeconds(),
            limits = new
            {
                enqueuePerVisitor = _options.EnqueuePerVisitor,
                enqueueWindowMinutes = _options.EnqueueWindowMinutes,
                maxQueueDepth = _options.MaxQueueDepth,
                killCooldownSeconds = _options.KillCooldownSeconds
            }
        });
    }

    private Task<int> Busy() => _db.Jobs.CountAsync(
        j => j.Status == JobStatus.Pending || j.Status == JobStatus.Running);

    private int LeaseTimeoutSeconds() => _config.GetValue("JobRunner:LeaseTimeoutSeconds", 30);

    private string Visitor() => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
