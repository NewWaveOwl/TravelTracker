namespace TravelTracker.Users.Data.Repositories.Credentials;

/** Stores sign-in failure windows shared by every Users replica. */
public interface ILoginThrottleStore
{
    /**
     * Reads the current lock for a normalized username key.
     * @param key The hash of the normalized username.
     * @param cancellationToken Cancels the lookup.
     * @return The lock expiry, or null if the key is absent.
     */
    Task<DateTimeOffset?> ReadLockAsync(string key, CancellationToken cancellationToken);

    /**
     * Records a failure, pruning older failures and preserving any active lock.
     * @param key The hash of the normalized username.
     * @param now The time the failure was recorded.
     * @param window The sliding failure window and lock duration.
     * @param maxFailures The number of failures that triggers a lock.
     * @param cancellationToken Cancels the write.
     * @return Completion when the failure has been recorded.
     */
    Task RecordAsync(string key, DateTimeOffset now, TimeSpan window, int maxFailures, CancellationToken cancellationToken);

    /**
     * Clears the failures for an authenticated account.
     * @param key The hash of the normalized username.
     * @param cancellationToken Cancels the write.
     * @return Completion when the failure state is cleared.
     */
    Task ClearAsync(string key, CancellationToken cancellationToken);
}
