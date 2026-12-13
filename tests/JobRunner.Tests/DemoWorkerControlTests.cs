using JobRunner.Api.Demo;
using Xunit;

namespace JobRunner.Tests;

public class DemoWorkerControlTests
{
    [Fact]
    public void Registering_a_worker_arms_an_abort_token_and_starts_it_idle()
    {
        var control = new DemoWorkerControl();

        using var abort = control.Register("worker-1");

        Assert.False(abort.IsCancellationRequested);
        var snapshot = Assert.Single(control.Snapshot());
        Assert.Equal("worker-1", snapshot.Id);
        Assert.Equal(WorkerState.Idle, snapshot.State);
        Assert.Equal(0, snapshot.Kills);
    }

    [Fact]
    public void A_worker_that_is_not_running_a_job_cannot_be_killed()
    {
        var control = new DemoWorkerControl();
        control.Register("worker-1");

        Assert.False(control.TryKill("worker-1", out var jobId));
        Assert.Null(jobId);
    }

    [Fact]
    public void Killing_a_running_worker_aborts_its_token_and_counts_the_kill()
    {
        var control = new DemoWorkerControl();
        var abort = control.Register("worker-1");
        var jobId = Guid.NewGuid();

        control.SetState("worker-1", WorkerState.Running, jobId, "demo.sleep");

        Assert.True(control.TryKill("worker-1", out var killedJobId));
        Assert.Equal(jobId, killedJobId);
        Assert.True(abort.IsCancellationRequested);

        var snapshot = Assert.Single(control.Snapshot());
        Assert.Equal(WorkerState.Restarting, snapshot.State);
        Assert.Equal(1, snapshot.Kills);
    }

    [Fact]
    public void TryKillBusyWorker_picks_the_one_holding_a_job()
    {
        var control = new DemoWorkerControl();
        control.Register("worker-1");
        control.Register("worker-2");
        control.SetState("worker-2", WorkerState.Running, Guid.NewGuid(), "demo.sleep");

        Assert.True(control.TryKillBusyWorker(out var workerId, out var jobId));
        Assert.Equal("worker-2", workerId);
        Assert.NotNull(jobId);
        Assert.False(control.AnyRunning());
    }

    [Fact]
    public void TryKillBusyWorker_reports_false_when_everything_is_idle()
    {
        var control = new DemoWorkerControl();
        control.Register("worker-1");

        Assert.False(control.TryKillBusyWorker(out _, out _));
    }

    [Fact]
    public void Snapshot_is_ordered_by_worker_id()
    {
        var control = new DemoWorkerControl();
        control.Register("worker-3");
        control.Register("worker-1");
        control.Register("worker-2");

        Assert.Equal(new[] { "worker-1", "worker-2", "worker-3" }, control.Snapshot().Select(w => w.Id));
    }

    [Fact]
    public void The_event_feed_keeps_the_newest_sixty_and_returns_newest_first()
    {
        var control = new DemoWorkerControl();

        for (var i = 0; i < 70; i++)
            control.Record("test", $"event {i}");

        var events = control.RecentEvents(500);

        Assert.Equal(60, events.Count);
        Assert.Equal("event 69", events[0].Message);
        Assert.Equal("event 10", events[^1].Message);
    }

    [Fact]
    public void RecentEvents_take_is_clamped()
    {
        var control = new DemoWorkerControl();
        control.Record("test", "only one");

        Assert.Single(control.RecentEvents(0));
        Assert.Single(control.RecentEvents(-5));
    }
}
