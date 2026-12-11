namespace JobRunner.Api.Demo;

/// <summary>
/// In-memory caps so a visitor cannot use the demo to hammer the queue.
/// The per-visitor windows are keyed by client IP; the global windows are the backstop for a
/// spoofed X-Forwarded-For. This state lives in one process: it is not shared between replicas
/// and it resets on restart, which is fine for a demo and useless as real rate limiting.
/// </summary>
public sealed class DemoRateLimiter
{
    private const int MaxTrackedVisitors = 5000;

    private readonly DemoOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _visitors = new();
    private readonly List<DateTimeOffset> _enqueues = new();
    private DateTimeOffset _lastKill = DateTimeOffset.MinValue;

    public DemoRateLimiter(DemoOptions options) => _options = options;

    public bool TryAllowEnqueue(string visitor, int queueDepth, out string reason)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;

            if (queueDepth >= _options.MaxQueueDepth)
            {
                reason = $"The queue already holds {queueDepth} jobs. Give it a few seconds and try again.";
                return false;
            }

            _enqueues.RemoveAll(t => now - t > TimeSpan.FromMinutes(1));

            if (_enqueues.Count >= _options.MaxJobsPerMinute)
            {
                reason = "Too many jobs were enqueued in the last minute. Try again shortly.";
                return false;
            }

            var window = TimeSpan.FromMinutes(Math.Max(1, _options.EnqueueWindowMinutes));
            var mine = Bucket(visitor);
            mine.RemoveAll(t => now - t > window);

            if (mine.Count >= _options.EnqueuePerVisitor)
            {
                reason = $"That is {_options.EnqueuePerVisitor} jobs in {_options.EnqueueWindowMinutes} minutes " +
                         "from this browser, which is the demo limit.";
                return false;
            }

            mine.Add(now);
            _enqueues.Add(now);
            reason = "";
            return true;
        }
    }

    public bool TryAllowKill(string visitor, out string reason)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var cooldown = TimeSpan.FromSeconds(Math.Max(5, _options.KillCooldownSeconds / 2.0));

            if (now - _lastKill < cooldown)
            {
                reason = "A worker was just killed. Give it a few seconds to recover so you can watch the reclaim happen.";
                return false;
            }

            var window = TimeSpan.FromSeconds(Math.Max(5, _options.KillCooldownSeconds));
            var mine = Bucket("kill:" + visitor);
            mine.RemoveAll(t => now - t > window);

            if (mine.Count > 0)
            {
                reason = $"One kill per {window.TotalSeconds:0} seconds per visitor. Wait a moment.";
                return false;
            }

            mine.Add(now);
            _lastKill = now;
            reason = "";
            return true;
        }
    }

    private List<DateTimeOffset> Bucket(string key)
    {
        if (_visitors.TryGetValue(key, out var list))
            return list;

        if (_visitors.Count >= MaxTrackedVisitors)
            _visitors.Clear();

        list = new List<DateTimeOffset>();
        _visitors[key] = list;
        return list;
    }
}
