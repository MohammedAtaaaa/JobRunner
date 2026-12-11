using JobRunner.Api.Data;
using JobRunner.Api.Demo;
using JobRunner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NCrontab;

namespace JobRunner.Api.Controllers;

[ApiController]
[Route("recurring")]
public class RecurringController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly DemoOptions _demo;

    public RecurringController(AppDbContext db, DemoOptions demo)
    {
        _db = db;
        _demo = demo;
    }

    public record CreateRecurringRequest(string Name, string Cron, string Type, string? Payload);

    [HttpPost]
    public async Task<IActionResult> Create(CreateRecurringRequest request)
    {
        // A recurring job is a self-refilling queue. Not something the public demo should accept.
        if (_demo.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden,
                "Recurring jobs are disabled in the public demo.");

        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Cron))
            return BadRequest("Name and Cron are required.");

        if (string.IsNullOrWhiteSpace(request.Type))
            return BadRequest("Type is required.");

        CrontabSchedule schedule;

        try
        {
            schedule = CrontabSchedule.Parse(request.Cron);
        }
        catch (Exception ex)
        {
            return BadRequest($"Invalid cron expression: {ex.Message}");
        }

        var next = schedule.GetNextOccurrence(DateTime.UtcNow);

        var recurring = new RecurringJob
        {
            Name = request.Name.Trim(),
            Cron = request.Cron.Trim(),
            Type = request.Type.Trim(),
            Payload = request.Payload ?? "",
            NextRunAt = new DateTimeOffset(DateTime.SpecifyKind(next, DateTimeKind.Utc))
        };

        _db.RecurringJobs.Add(recurring);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return Conflict($"A recurring job named '{recurring.Name}' already exists.");
        }

        return CreatedAtAction(nameof(List), null, recurring);
    }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var items = await _db.RecurringJobs
            .OrderBy(r => r.Name)
            .ToListAsync();

        return Ok(items);
    }
}
