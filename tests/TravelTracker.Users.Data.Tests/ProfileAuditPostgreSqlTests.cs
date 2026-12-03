using Npgsql;
using TravelTracker.Users.Data.Repositories.Profile;
using TravelTracker.Users.Data.Tests.Support;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Data.Tests;

/** Verifies Users audit rows commit with self-service profile mutations. */
public sealed partial class UserRepositoryPostgreSqlTests
{
    [Fact]
    public async Task Audit_RecordsOnlySuccessfulProfileAndPictureWrites()
    {
        await using var database = new PostgresTestDatabase();
        var factory = CreateFactory(database.ConnectionString);
        await MigrateAsync(factory);
        var repository = new UserRepository(factory);
        var identity = new ProviderIdentity("https://issuer.example/", "profile-owner");
        var owner = await repository.GetOrCreateAsync(identity, CreatedAt, CancellationToken.None);
        var outsider = new ProviderIdentity(identity.Issuer, "absent-user");
        Assert.False(await repository.ReplacePictureAsync(outsider, [1, 2, 3], CancellationToken.None));
        Assert.Null(await repository.UpdateProfileAsync(outsider, "private address", true, CreatedAt, CancellationToken.None));

        await repository.UpdateProfileAsync(identity, "private address", true, CreatedAt, CancellationToken.None);
        Assert.True(await repository.ReplacePictureAsync(identity, [1, 2, 3], CancellationToken.None));

        var conflicted = new UserRepository(CreateFactory(database.ConnectionString, new BanBeforeSave(database.ConnectionString)));
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() => conflicted.UpdateProfileAsync(
            identity, "another address", true, CreatedAt, CancellationToken.None));

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT "Action", "UserId", "ActorUserId", "Reason", "PreviousRole", "NewRole"
            FROM "AdministratorAudit" ORDER BY "Action"
            """, connection);
        await using var rows = await command.ExecuteReaderAsync();
        foreach (var (action, reason) in new[]
        {
            ("picture.replaced", "Self-service picture replacement"),
            ("profile.updated", "Self-service profile update"),
        })
        {
            Assert.True(await rows.ReadAsync());
            Assert.Equal(action, rows.GetString(0));
            Assert.Equal(owner.PublicId, rows.GetGuid(1));
            Assert.Equal(owner.PublicId, rows.GetGuid(2));
            Assert.Equal(reason, rows.GetString(3));
            Assert.True(rows.IsDBNull(4));
            Assert.True(rows.IsDBNull(5));
        }
        Assert.False(await rows.ReadAsync());
    }
}
