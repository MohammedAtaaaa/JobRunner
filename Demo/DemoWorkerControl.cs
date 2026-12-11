using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace JobRunner.Api.Demo;

[JsonConverter(typeof(JsonStringEnumConverter<WorkerState>))]
public enum WorkerState
{
    Starting,
    Idle,
    Running,
    Restarting,
    Stopped
}

public sealed record WorkerSnapshot(string Id, WorkerState State, Guid? JobId, string? JobType, int Kills);

public sealed record DemoEvent(DateTimeOffset At, string Kind, string Message);

/// <summary>
/// The only thing that makes the demo's kill button honest: one abort token per worker.
/// Cancelling it aborts the task that worker is running right now. The worker loop then exits
/// and deliberately leaves its row alone - still Running, with a lease nobody renews - which is
/// exactly what a crashed process leaves behind. The normal reclaim path has to notice it on
/// its own. Nothing here touches a status column.
/// </summary>
public sealed class DemoWorkerControl
{
    private const int MaxEvents = 60;

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<DemoEvent> _events = new();

    private sealed class Slot
    {
        public string Id = "";
        public WorkerState State = WorkerState.Starting;
        public CancellationTokenSource? Abort;
        public Guid? JobId;
        public string? JobType;
        public int Kills;
    }

    /// <summary>Called by a worker when its loop starts or restarts. Arms a fresh abort token.</summary>
    public CancellationTokenSource Register(string workerId)
    {
        var slot = _slots.GetOrAdd(workerId, id => new Slot { Id = id });
        var abort = new CancellationTokenSource();

        lock (slot)
        {
            slot.Abort?.Dispose();
            slot.Abort = abort;
            slot.State = WorkerState.Idle;
            slot.JobId = null;
            slot.JobType = null;
        }

        Record("worker", $"{workerId} started");
        return abort;
    }

    public void SetState(string workerId, WorkerState state, Guid? jobId = null, string? jobType = null)
    {
        if (!_slots.TryGetValue(workerId, out var slot))
            return;

        lock (slot)
        {
            slot.State = state;
            slot.JobId = jobId;
            slot.JobType = jobType;
        }
    }

    /// <summary>Aborts the job this worker is running. False when it is not holding one.</summary>
    public bool TryKill(string workerId, out Guid? jobId)
    {
        jobId = null;

        if (!_slots.TryGetValue(workerId, out var slot))
            return false;

        lock (slot)
        {
            if (slot.State != WorkerState.Running || slot.Abort is null)
                return false;

            jobId = slot.JobId;
            slot.Kills++;
            slot.State = WorkerState.Restarting;
            slot.Abort.Cancel();
            return true;
        }
    }

    public bool TryKillBusyWorker(out string workerId, out Guid? jobId)
    {
        foreach (var slot in _slots.Values)
        {
            string id;

            lock (slot)
            {
                if (slot.State != WorkerState.Running)
                    continue;

                id = slot.Id;
            }

            if (TryKill(id, out jobId))
            {
                workerId = id;
                return true;
            }
        }

        workerId = "";
        jobId = null;
        return false;
    }

    public bool AnyRunning()
    {
        foreach (var slot in _slots.Values)
        {
            lock (slot)
            {
                if (slot.State == WorkerState.Running)
                    return true;
            }
        }

        return false;
    }

    public IReadOnlyList<WorkerSnapshot> Snapshot()
    {
        var list = new List<WorkerSnapshot>(_slots.Count);

        foreach (var slot in _slots.Values)
        {
            lock (slot)
            {
                list.Add(new WorkerSnapshot(slot.Id, slot.State, slot.JobId, slot.JobType, slot.Kills));
            }
        }

        return list.OrderBy(w => w.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>A small in-memory feed of what the workers actually did, newest first.</summary>
    public void Record(string kind, string message)
    {
        _events.Enqueue(new DemoEvent(DateTimeOffset.UtcNow, kind, message));

        while (_events.Count > MaxEvents)
            _events.TryDequeue(out _);
    }

    public IReadOnlyList<DemoEvent> RecentEvents(int take)
    {
        var count = Math.Clamp(take, 1, MaxEvents);
        return _events.Reverse().Take(count).ToList();
    }
}
