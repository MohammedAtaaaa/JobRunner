namespace JobRunner.Api.Demo;

/// <summary>
/// Everything the public demo turns on, bound from the configuration section "JobRunner:Demo".
/// The demo is off unless <see cref="Enabled"/> is explicitly true, so a normal deployment -
/// including the default appsettings.json - never exposes the demo routes or the kill switch.
/// </summary>
public class DemoOptions
{
    public const string SectionName = "JobRunner:Demo";

    public bool Enabled { get; set; }

    // Guardrails. These are what stop a stranger from using the demo as a free queue.
    public int EnqueuePerVisitor { get; set; } = 6;
    public int EnqueueWindowMinutes { get; set; } = 10;
    public int MaxQueueDepth { get; set; } = 25;
    public int MaxJobsPerMinute { get; set; } = 20;
    public int KillCooldownSeconds { get; set; } = 20;
    public int KillJobSeconds { get; set; } = 12;

    // How long a killed worker stays down before the supervisor brings it back.
    public int WorkerRestartSeconds { get; set; } = 15;

    // Seeded data: a little history on first start, a small job when the queue goes quiet,
    // and a retention window so the free database never fills up.
    public int SeedJobs { get; set; } = 7;
    public int KeepAliveSeconds { get; set; } = 45;
    public int RetentionMinutes { get; set; } = 60;
    public int MaxStoredJobs { get; set; } = 400;
}
