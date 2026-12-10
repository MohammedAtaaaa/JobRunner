namespace JobRunner.Api.Models;

public class Job
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public string Status { get; set; } = JobStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset RunAt { get; set; } = DateTimeOffset.UtcNow;
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset? LockedAt { get; set; }
    public string? LockedBy { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LastError { get; set; }

    // Stage 5
    public string? IdempotencyKey { get; set; }
    public Guid? RecurringJobId { get; set; }
}

public static class JobStatus
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Dead = "Dead";
}
