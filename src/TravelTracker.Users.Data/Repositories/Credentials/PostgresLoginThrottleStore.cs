using Microsoft.EntityFrameworkCore;

namespace TravelTracker.Users.Data.Repositories.Credentials;

/**
 * Updates the failure window atomically in PostgreSQL and purges expired rows in small batches.
 * @param factory Creates contexts for the Users database.
 */
public sealed class PostgresLoginThrottleStore(IDbContextFactory<UsersDbContext> factory) : ILoginThrottleStore
{
    /** @inheritdoc */
    public async Task<DateTimeOffset?> ReadLockAsync(string key, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await database.Database.SqlQuery<DateTimeOffset?>(
            $"""SELECT "LockedUntil" AS "Value" FROM "LoginThrottle" WHERE "Key" = {key}""")
            .SingleOrDefaultAsync(cancellationToken);
    }

    /** @inheritdoc */
    public async Task<bool> TryReserveAsync(string key, DateTimeOffset now, TimeSpan window, int maxFailures, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var cutoff = now - window;
        var newLock = now + window;

        // Keep cleanup outside the upsert so deleting and recreating the same key is safe.
        await database.Database.ExecuteSqlAsync($"""
            DELETE FROM "LoginThrottle" WHERE "Key" IN (
                SELECT "Key" FROM "LoginThrottle" WHERE "ExpiresAt" <= {now}
                ORDER BY "ExpiresAt" LIMIT 128 FOR UPDATE SKIP LOCKED
            )
            """, cancellationToken);

        return await database.Database.ExecuteSqlAsync($"""
            INSERT INTO "LoginThrottle" AS throttle ("Key", "Failures", "ExpiresAt")
            VALUES ({key}, ARRAY[{now}], {newLock})
            ON CONFLICT ("Key") DO UPDATE
            SET ("Failures", "LockedUntil", "ExpiresAt") = (
                SELECT failures,
                    CASE WHEN cardinality(failures) >= {maxFailures} THEN {newLock} END,
                    {newLock}
                FROM (
                    SELECT array_append(ARRAY(
                        SELECT failed_at FROM unnest(throttle."Failures") AS failed_at
                        WHERE failed_at > {cutoff}
                    ), {now}) AS failures
                ) recent
            )
            WHERE throttle."LockedUntil" IS NULL OR throttle."LockedUntil" <= {now}
            """, cancellationToken) == 1;
    }

    /** @inheritdoc */
    public async Task ClearAsync(string key, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        await database.Database.ExecuteSqlAsync(
            $"""DELETE FROM "LoginThrottle" WHERE "Key" = {key}""", cancellationToken);
    }
}
