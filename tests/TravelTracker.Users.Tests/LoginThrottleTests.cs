using TravelTracker.Users.Api.Services;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** Exercises the username lockout directly with a clock the test moves by hand. */
public sealed class LoginThrottleTests
{
    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }

    [Fact]
    public async Task FailuresOlderThanTheWindowStopCounting()
    {
        var clock = new ManualClock();
        var throttle = new LoginThrottle(clock, new MemoryLoginThrottleStore());
        // one failure every 10 minutes never puts five inside a 15 minute window
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await throttle.RecordFailureAsync("ada", CancellationToken.None);
            Assert.Null(await throttle.RetryAfterAsync("ada", CancellationToken.None));
            clock.Advance(TimeSpan.FromMinutes(10));
        }
    }

    [Fact]
    public async Task FiveFailuresInsideTheWindowLockAndTheLockExpires()
    {
        var clock = new ManualClock();
        var throttle = new LoginThrottle(clock, new MemoryLoginThrottleStore());
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++) await throttle.RecordFailureAsync("ada", CancellationToken.None);
        Assert.True(await throttle.RetryAfterAsync("ada", CancellationToken.None) > TimeSpan.Zero);
        clock.Advance(LoginThrottle.LockDuration);
        Assert.Null(await throttle.RetryAfterAsync("ada", CancellationToken.None));
    }

    [Fact]
    public async Task LockLastsTheFullDurationFromTheFifthFailure()
    {
        var clock = new ManualClock();
        var throttle = new LoginThrottle(clock, new MemoryLoginThrottleStore());
        foreach (var minutes in new[] { 3, 3, 3, 5 })
        {
            await throttle.RecordFailureAsync("ada", CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(minutes));
        }
        await throttle.RecordFailureAsync("ada", CancellationToken.None);
        clock.Advance(LoginThrottle.LockDuration - TimeSpan.FromMinutes(1));
        Assert.True(await throttle.RetryAfterAsync("ada", CancellationToken.None) > TimeSpan.Zero);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await throttle.RetryAfterAsync("ada", CancellationToken.None));
    }

    [Fact]
    public async Task UsernamesKeepIndependentState()
    {
        var throttle = new LoginThrottle(new ManualClock(), new MemoryLoginThrottleStore());
        await throttle.RecordFailureAsync("bystander", CancellationToken.None);
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures - 1; attempt++) await throttle.RecordFailureAsync("ada", CancellationToken.None);
        await throttle.ResetAsync("other", CancellationToken.None);
        Assert.Null(await throttle.RetryAfterAsync("bystander", CancellationToken.None));
        await throttle.RecordFailureAsync("ada", CancellationToken.None);
        Assert.True(await throttle.RetryAfterAsync("ada", CancellationToken.None) > TimeSpan.Zero);
    }
}
