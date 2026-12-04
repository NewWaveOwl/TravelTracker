using Npgsql;
using TravelTracker.Users.Data.Tests.Support;

namespace TravelTracker.Users.Data.Tests;

/** Exercises the Azure Users security preflight against the real migrated PostgreSQL schema. */
public sealed partial class UserRepositoryPostgreSqlTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("""DROP TABLE public."LoginThrottle" """)]
    [InlineData("""ALTER TABLE public."LoginThrottle" DROP CONSTRAINT "LoginThrottle_pkey" """)]
    [InlineData("""ALTER TABLE public."LoginThrottle" DROP CONSTRAINT "LoginThrottle_pkey", ADD PRIMARY KEY ("Key") DEFERRABLE """)]
    [InlineData("""DROP INDEX public."IX_LoginThrottle_ExpiresAt" """)]
    [InlineData("""ALTER TABLE public."UserAccounts" DROP COLUMN "RecoveryCodeDigest" """)]
    [InlineData("""ALTER TABLE public."UserAccounts" DROP COLUMN "LastAdministratorOtpStep" """)]
    [InlineData("""ALTER TABLE public."UserAccounts" ALTER COLUMN "LastAdministratorOtpStep" TYPE integer """)]
    public async Task AzureSecurityPreflightRequiresThePhysicalSchema(string? schemaDrift)
    {
        await using var database = new PostgresTestDatabase();
        await MigrateAsync(CreateFactory(database.ConnectionString));

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        if (schemaDrift is not null)
        {
            // Preserve the EF history to model a drifted or partially restored database.
            await using var drift = new NpgsqlCommand(schemaDrift, connection);
            await drift.ExecuteNonQueryAsync();
        }

        var path = Path.Combine(AppContext.BaseDirectory, "verify-users-security.sql");
        await using var verify = new NpgsqlCommand(await File.ReadAllTextAsync(path), connection);
        Assert.Equal(schemaDrift is null, Assert.IsType<bool>(await verify.ExecuteScalarAsync()));
    }
}
