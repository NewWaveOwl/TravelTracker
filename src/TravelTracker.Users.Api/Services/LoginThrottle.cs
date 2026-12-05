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
     * Reserves an attempt before validating a credential, across all Users replicas.
     * @param username The submitted username.
     * @param cancellationToken Cancels the reservation.
     * @return The time left on the lock, or null when sign-in may proceed.
     */
    public Task<TimeSpan?> TryBeginAsync(string username, CancellationToken cancellationToken) =>
        ReserveAsync(Key(username), cancellationToken);

    /**
     * Reserves a password confirmation independently from sign-in attempts.
     * @param accountId The public ID from the authenticated account record.
     * @param cancellationToken Cancels the reservation.
     * @return The time left on the lock, or null when confirmation may proceed.
     */
    public Task<TimeSpan?> TryBeginPasswordConfirmationAsync(Guid accountId, CancellationToken cancellationToken) =>
        ReserveAsync(Key($"password-confirmation:{accountId:N}"), cancellationToken);

    private async Task<TimeSpan?> ReserveAsync(string key, CancellationToken cancellationToken)
    {
        if (await store.TryReserveAsync(key, timeProvider.GetUtcNow(), LockDuration, MaxFailures, cancellationToken))
            return null;

        var lockedUntil = await store.ReadLockAsync(key, cancellationToken);
        var remaining = lockedUntil - timeProvider.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1);
    }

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
