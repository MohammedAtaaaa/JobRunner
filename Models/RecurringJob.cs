namespace JobRunner.Api.Models;

public class RecurringJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Cron { get; set; } = "*/1 * * * *";
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextRunAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastEnqueuedAt { get; set; }
}
