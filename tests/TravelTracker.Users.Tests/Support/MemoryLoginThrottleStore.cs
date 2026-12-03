using TravelTracker.Users.Data.Repositories.Credentials;

namespace TravelTracker.Users.Tests.Support;

/**
 * Isolates authentication HTTP tests from PostgreSQL.
 */
internal sealed class MemoryLoginThrottleStore : ILoginThrottleStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new();

    public Task<DateTimeOffset?> ReadLockAsync(string key, CancellationToken cancellationToken)
    {
        lock (gate)
            return Task.FromResult<DateTimeOffset?>(entries.GetValueOrDefault(key)?.LockedUntil);
    }

    public Task<bool> TryReserveAsync(string key, DateTimeOffset now, TimeSpan window, int maxFailures, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry))
                entries[key] = entry = new Entry();
            if (entry.LockedUntil > now) return Task.FromResult(false);
            while (entry.Failures.Count > 0 && now - entry.Failures.Peek() >= window) entry.Failures.Dequeue();
            entry.Failures.Enqueue(now);
            if (entry.Failures.Count == maxFailures) entry.LockedUntil = now + window;
        }
        return Task.FromResult(true);
    }

    public Task ClearAsync(string key, CancellationToken cancellationToken)
    {
        lock (gate)
            entries.Remove(key);
        return Task.CompletedTask;
    }

    private sealed class Entry
    {
        public readonly Queue<DateTimeOffset> Failures = new();
        public DateTimeOffset LockedUntil;
    }
}
