using JobRunner.Api.Data;
using JobRunner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Controllers;

[ApiController]
[Route("jobs")]
public class JobsController : ControllerBase
{
    private readonly AppDbContext _db;

    public JobsController(AppDbContext db) => _db = db;

    public record EnqueueRequest(string Type, string? Payload, DateTimeOffset? RunAt, string? IdempotencyKey);

    [HttpPost]
    public async Task<IActionResult> Enqueue(EnqueueRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Type))
            return BadRequest("Type is required.");

        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? null
            : request.IdempotencyKey.Trim();

        if (key is not null)
        {
            var existing = await _db.Jobs.AsNoTracking()
                .FirstOrDefaultAsync(j => j.IdempotencyKey == key);

            if (existing is not null)
                return Ok(new { job = existing, replay = true });
        }

        var job = new Job
        {
            Type = request.Type.Trim(),
            Payload = request.Payload ?? "",
            RunAt = request.RunAt ?? DateTimeOffset.UtcNow,
            IdempotencyKey = key
        };

        _db.Jobs.Add(job);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException) when (key is not null)
        {
            // Someone else won the race on the unique index - return their job.
            _db.Entry(job).State = EntityState.Detached;

            var existing = await _db.Jobs.AsNoTracking()
                .FirstOrDefaultAsync(j => j.IdempotencyKey == key);

            if (existing is null) throw;

            return Ok(new { job = existing, replay = true });
        }

        return CreatedAtAction(nameof(Get), new { id = job.Id }, job);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int take = 50)
    {
        var query = _db.Jobs.AsQueryable();

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(j => j.Status == status);

        var jobs = await query
            .OrderByDescending(j => j.CreatedAt)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync();

        return Ok(jobs);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var job = await _db.Jobs.FindAsync(id);
        return job is null ? NotFound() : Ok(job);
    }
}
