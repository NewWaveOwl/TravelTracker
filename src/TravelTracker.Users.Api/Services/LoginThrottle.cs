using System.Security.Cryptography;
using System.Text;
using TravelTracker.Users.Data.Repositories.Credentials;

namespace TravelTracker.Users.Api.Services;

/**
 * Locks a username after repeated sign-in failures, across Users API instances.
 * @param timeProvider Supplies the clock.
 * @param store Persists failure windows in the Users database.
 */
public sealed class LoginThrottle(TimeProvider timeProvider, ILoginThrottleStore store)
{
    /** Failed attempts allowed inside the lock duration before the username locks. */
    public const int MaxFailures = 5;

    /** The duration of the failure window and of a new lock. */
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    /**
     * Reports whether a username is currently locked.
     * @param username The submitted username.
     * @param cancellationToken Cancels the lookup.
     * @return The time left on the lock, or null when sign-in may proceed.
     */
    public async Task<TimeSpan?> RetryAfterAsync(string username, CancellationToken cancellationToken)
    {
        var lockedUntil = await store.ReadLockAsync(Key(username), cancellationToken);
        var remaining = lockedUntil - timeProvider.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /**
     * Records a failed sign-in for an existing or unknown username.
     * @param username The submitted username.
     * @param cancellationToken Cancels the write.
     * @return Completion when the shared store records the failure.
     */
    public Task RecordFailureAsync(string username, CancellationToken cancellationToken) =>
        store.RecordAsync(Key(username), timeProvider.GetUtcNow(), LockDuration, MaxFailures, cancellationToken);

    /**
     * Clears failures after successful authentication.
     * @param username The authenticated username.
     * @param cancellationToken Cancels the write.
     * @return Completion when the shared store clears the failures.
     */
    public Task ResetAsync(string username, CancellationToken cancellationToken) =>
        store.ClearAsync(Key(username), cancellationToken);

    private static string Key(string username) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant())));
}
