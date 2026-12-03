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
    public async Task AttemptsOlderThanTheWindowStopCounting()
    {
        var clock = new ManualClock();
        var throttle = new LoginThrottle(clock, new MemoryLoginThrottleStore());
        for (var attempt = 0; attempt < 10; attempt++)
        {
            Assert.Null(await throttle.TryBeginAsync("ada", default));
            clock.Advance(TimeSpan.FromMinutes(10));
        }
    }

    [Fact]
    public async Task FifthReservationStartsTheFullLockDuration()
    {
        var clock = new ManualClock();
        var throttle = new LoginThrottle(clock, new MemoryLoginThrottleStore());
        foreach (var minutes in new[] { 3, 3, 3, 5 })
        {
            Assert.Null(await throttle.TryBeginAsync("ada", default));
            clock.Advance(TimeSpan.FromMinutes(minutes));
        }

        Assert.Null(await throttle.TryBeginAsync("ada", default));
        Assert.Equal(LoginThrottle.LockDuration, await throttle.TryBeginAsync("ada", default));
        clock.Advance(LoginThrottle.LockDuration - TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(1), await throttle.TryBeginAsync("ada", default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await throttle.TryBeginAsync("ada", default));
    }

    [Fact]
    public async Task ClearingOneUsernameDoesNotClearAnotherAndKeysAreNormalized()
    {
        var throttle = new LoginThrottle(new ManualClock(), new MemoryLoginThrottleStore());
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
        {
            Assert.Null(await throttle.TryBeginAsync("ada", default));
            Assert.Null(await throttle.TryBeginAsync("bea", default));
        }
        await throttle.ResetAsync(" ADA ", default);
        Assert.Null(await throttle.TryBeginAsync("ada", default));
        Assert.Equal(LoginThrottle.LockDuration, await throttle.TryBeginAsync(" BEA ", default));
    }
}
