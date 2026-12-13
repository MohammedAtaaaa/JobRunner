using JobRunner.Api.Demo;
using Xunit;

namespace JobRunner.Tests;

public class DemoRateLimiterTests
{
    private static DemoRateLimiter Limiter(Action<DemoOptions>? tweak = null)
    {
        var options = new DemoOptions
        {
            EnqueuePerVisitor = 6,
            EnqueueWindowMinutes = 10,
            MaxQueueDepth = 25,
            MaxJobsPerMinute = 20,
            KillCooldownSeconds = 20
        };

        tweak?.Invoke(options);
        return new DemoRateLimiter(options);
    }

    [Fact]
    public void Allows_a_visitor_up_to_the_per_visitor_limit_and_then_refuses()
    {
        var limiter = Limiter();

        for (var i = 0; i < 6; i++)
            Assert.True(limiter.TryAllowEnqueue("1.2.3.4", 0, out _), $"enqueue {i + 1} should be allowed");

        Assert.False(limiter.TryAllowEnqueue("1.2.3.4", 0, out var reason));
        Assert.Contains("demo limit", reason);
    }

    [Fact]
    public void Each_visitor_gets_its_own_allowance()
    {
        var limiter = Limiter();

        for (var i = 0; i < 6; i++)
            limiter.TryAllowEnqueue("1.2.3.4", 0, out _);

        Assert.True(limiter.TryAllowEnqueue("5.6.7.8", 0, out _));
    }

    [Fact]
    public void Refuses_when_the_queue_is_already_full()
    {
        var limiter = Limiter();

        Assert.False(limiter.TryAllowEnqueue("1.2.3.4", 25, out var reason));
        Assert.Contains("queue already holds", reason);
    }

    [Fact]
    public void The_global_per_minute_cap_stops_a_visitor_who_keeps_changing_identity()
    {
        var limiter = Limiter(o => o.EnqueuePerVisitor = 1000);

        for (var i = 0; i < 20; i++)
            Assert.True(limiter.TryAllowEnqueue($"visitor-{i}", 0, out _), $"enqueue {i + 1} should be allowed");

        Assert.False(limiter.TryAllowEnqueue("visitor-999", 0, out var reason));
        Assert.Contains("last minute", reason);
    }

    [Fact]
    public void The_first_kill_is_allowed_and_an_immediate_second_one_is_not()
    {
        var limiter = Limiter();

        Assert.True(limiter.TryAllowKill("1.2.3.4", out _));
        Assert.False(limiter.TryAllowKill("1.2.3.4", out var reason));
        Assert.NotEmpty(reason);
    }
}
