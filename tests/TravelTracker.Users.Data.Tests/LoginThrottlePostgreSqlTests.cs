using Microsoft.EntityFrameworkCore;
using TravelTracker.Users.Data.Repositories.Credentials;
using TravelTracker.Users.Data.Tests.Support;

namespace TravelTracker.Users.Data.Tests;

/** Exercises the shared login failure store against PostgreSQL using separate contexts. */
public sealed partial class UserRepositoryPostgreSqlTests
{
    [Fact]
    public async Task LoginThrottle_SharesConcurrentFailuresBeyondFormerCapacity()
    {
        await using var database = new PostgresTestDatabase();
        var factory = CreateFactory(database.ConnectionString);
        await MigrateAsync(factory);
        var cancellationToken = CancellationToken.None;
        var now = CreatedAt;
        var window = TimeSpan.FromMinutes(15);
        var lockEnd = now + window;
        var newcomer = new string('F', 64);
        var previouslyLocked = new string('0', 63) + "1";
        await using (var context = await factory.CreateDbContextAsync(cancellationToken))
        {
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO "LoginThrottle" ("Key", "Failures", "LockedUntil", "ExpiresAt")
                SELECT lpad(n::text, 64, '0'), ARRAY[{now}], {lockEnd}, {lockEnd}
                FROM generate_series(1, 10000) AS n
                """, cancellationToken);
        }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            new PostgresLoginThrottleStore(CreateFactory(database.ConnectionString))
                .RecordAsync(newcomer, now, window, 5, cancellationToken)));

        var otherReplica = new PostgresLoginThrottleStore(CreateFactory(database.ConnectionString));
        Assert.Equal(lockEnd, await otherReplica.ReadLockAsync(newcomer, cancellationToken));
        await otherReplica.RecordAsync(newcomer, now.AddMinutes(1), window, 5, cancellationToken);
        Assert.Equal(lockEnd, await otherReplica.ReadLockAsync(newcomer, cancellationToken));
        Assert.Equal(lockEnd, await otherReplica.ReadLockAsync(previouslyLocked, cancellationToken));
        await otherReplica.RecordAsync(newcomer, lockEnd, window, 5, cancellationToken);
        Assert.Null(await otherReplica.ReadLockAsync(newcomer, cancellationToken));
        await otherReplica.ClearAsync(newcomer, cancellationToken);
        Assert.Null(await otherReplica.ReadLockAsync(newcomer, cancellationToken));
    }
}
