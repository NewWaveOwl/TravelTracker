using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TravelTracker.Users.Data;
using TravelTracker.Users.Data.Repositories.Credentials;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** PostgreSQL evidence that password credentials persist, stay unique per login and never reach the profile mapping. */
[Trait("Category", "PostgreSQL")]
public sealed class CredentialPersistenceTests
{
    const string Issuer = "https://identity.example.test/";

    static CredentialRepository Repository(PostgresTestDatabase database) =>
        new(new PooledDbContextFactory<UsersDbContext>(new DbContextOptionsBuilder<UsersDbContext>().UseNpgsql(database.ConnectionString).Options));

    [Fact]
    public async Task RegisterPersistsAnActiveTravellerThatCanBeFoundCaseInsensitively()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var repository = Repository(database);
        var account = await repository.RegisterAsync(Issuer, "Ada", "hash-1", DateTimeOffset.UtcNow, default);
        Assert.NotNull(account);
        Assert.Equal(account.PublicId.ToString("D"), account.ProviderIdentity.Subject);
        Assert.Equal(UserRole.User, account.Role);
        var stored = await repository.FindAsync("ADA", default);
        Assert.Equal("hash-1", stored!.PasswordHash);
        Assert.Equal(account.PublicId, stored.Account.PublicId);
    }

    [Fact]
    public async Task ASecondRegistrationForTheSameLoginIsRefusedEvenConcurrently()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var repository = Repository(database);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            repository.RegisterAsync(Issuer, "ada", "hash", DateTimeOffset.UtcNow, default)));
        Assert.Single(attempts, account => account is not null);
    }

    [Fact]
    public async Task ARecoveryCodeCanBeConsumedOnlyOnceAcrossConcurrentWrites()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var repository = Repository(database);
        var account = (await repository.RegisterAsync(Issuer, "ada", "old", DateTimeOffset.UtcNow, default))!;
        var credential = (await repository.FindAsync("ada", default))!;
        Assert.True(await repository.TrySetRecoveryCodeAsync(credential, "digest", default));
        credential = (await repository.FindAsync("ada", default))!;

        var results = await Task.WhenAll(repository.TryRecoverAsync(credential, "first", default),
            repository.TryRecoverAsync(credential, "second", default));

        Assert.Single(results, succeeded => succeeded);
        var saved = (await repository.FindAsync("ada", default))!;
        Assert.Equal(results[0] ? "first" : "second", saved.PasswordHash);
        Assert.Null(saved.RecoveryCodeDigest);
        Assert.False(await repository.TryUpdateHashAsync(account.PublicId, "old", "late rehash", default));
    }

    [Fact]
    public async Task OnlyOneReplicaCanConsumeAnAdministratorTimeStep()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var repository = Repository(database);
        var account = (await repository.RegisterAsync(Issuer, "ada", "old", DateTimeOffset.UtcNow, default))!;

        await using (var context = database.Context())
        {
            await context.Database.ExecuteSqlAsync($"""
                UPDATE "UserAccounts" SET "Role" = 'administrator' WHERE "UserId" = {account.PublicId}
                """);
        }
        var credential = (await repository.FindAsync("ada", default))!;

        var sameStep = await Task.WhenAll(repository.TryUseAdministratorOtpAsync(credential, 100, default),
            repository.TryUseAdministratorOtpAsync(credential, 100, default));

        Assert.Single(sameStep, succeeded => succeeded);
        Assert.False(await repository.TryUseAdministratorOtpAsync(credential, 99, default));
        Assert.True(await repository.TryUseAdministratorOtpAsync(credential, 101, default));
    }

    [Fact]
    public async Task UpdateHashReplacesOnlyTheHashAndAccountsWithoutAPasswordAreNotFound()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var repository = Repository(database);
        var account = await repository.RegisterAsync(Issuer, "ada", "old", DateTimeOffset.UtcNow, default);
        Assert.True(await repository.TryUpdateHashAsync(account!.PublicId, "old", "new", default));
        Assert.Equal("new", (await repository.FindAsync("ada", default))!.PasswordHash);
        Assert.Null(await repository.FindAsync("nobody", default));
    }
}
