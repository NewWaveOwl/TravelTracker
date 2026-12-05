using Microsoft.EntityFrameworkCore;
using TravelTracker.Users.Data.Entities;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Data.Repositories.Credentials;

/**
 * Persists password credentials on the Users-owned account table.
 * @param factory Creates contexts for the Users database.
 */
public sealed class CredentialRepository(IDbContextFactory<UsersDbContext> factory) : ICredentialRepository
{
    /** Allocates internal keys while the caller holds the provisioning lock. */
    private static readonly EntityIdGenerator IdGenerator = new();

    /** Folds a username the same way for every read and write. */
    private static string Normalize(string username) => username.Trim().ToUpperInvariant();

    /** @inheritdoc */
    public async Task<UserAccount?> RegisterAsync(string issuer, string username, string passwordHash, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({EntityIdGenerator.ProvisioningLock})", cancellationToken);
        var normalized = Normalize(username);
        var publicId = Guid.CreateVersion7();
        var utc = createdAt.ToUniversalTime();
        var record = new UserRecord
        {
            Id = await IdGenerator.NextAsync(database, cancellationToken),
            PublicId = publicId,
            Issuer = issuer,
            // the subject is the public id, so a username change would never change who a token belongs to
            Subject = publicId.ToString("D"),
            Role = "traveller",
            Status = "active",
            Username = username.Trim(),
            NormalizedUsername = normalized,
            PasswordHash = passwordHash,
            // postgres keeps microseconds
            CreatedAt = new DateTimeOffset(utc.Ticks - utc.Ticks % 10, TimeSpan.Zero),
            ConcurrencyToken = Guid.NewGuid(),
        };
        var created = await database.Database.ExecuteSqlAsync($"""
            INSERT INTO "UserAccounts" ("Id", "UserId", "Issuer", "Subject", "Role", "Status", "Username",
                "NormalizedUsername", "PasswordHash", "CreatedAt", "ConcurrencyToken")
            VALUES ({(long)record.Id}, {record.PublicId}, {record.Issuer}, {record.Subject}, {record.Role}, {record.Status},
                {record.Username}, {record.NormalizedUsername}, {record.PasswordHash}, {record.CreatedAt}, {record.ConcurrencyToken})
            ON CONFLICT ("NormalizedUsername") WHERE "NormalizedUsername" IS NOT NULL DO NOTHING
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return created == 1 ? ToAccount(record) : null;
    }

    /** @inheritdoc */
    public async Task<StoredCredential?> FindAsync(string username, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var normalized = Normalize(username);
        var record = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.NormalizedUsername == normalized && item.PasswordHash != null, cancellationToken);
        return record is null ? null : new StoredCredential(ToAccount(record), record.PasswordHash!, record.RecoveryCodeDigest);
    }

    /** @inheritdoc */
    public async Task<StoredCredential?> FindByIdentityAsync(ProviderIdentity identity, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject && item.PasswordHash != null, cancellationToken);
        return record is null ? null : new StoredCredential(ToAccount(record), record.PasswordHash!, record.RecoveryCodeDigest);
    }

    /** @inheritdoc */
    public async Task<bool> TryUpdateHashAsync(Guid publicId, string expectedPasswordHash, string passwordHash,
        CancellationToken cancellationToken, bool invalidateRecoveryCode = false)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await database.Accounts.Where(item => item.PublicId == publicId && item.Status == "active" && item.PasswordHash == expectedPasswordHash)
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.PasswordHash, passwordHash)
                .SetProperty(item => item.RecoveryCodeDigest, item => invalidateRecoveryCode ? null : item.RecoveryCodeDigest),
                cancellationToken) == 1;
    }

    /** @inheritdoc */
    public async Task<bool> TrySetRecoveryCodeAsync(StoredCredential credential, string digest, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await CurrentCredential(database, credential)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.RecoveryCodeDigest, digest), cancellationToken) == 1;
    }

    /** @inheritdoc */
    public async Task<bool> TryRecoverAsync(StoredCredential credential, string passwordHash, CancellationToken cancellationToken)
    {
        if (credential.RecoveryCodeDigest is null) return false;

        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await CurrentCredential(database, credential)
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.PasswordHash, passwordHash)
                .SetProperty(item => item.RecoveryCodeDigest, (string?)null), cancellationToken) == 1;
    }

    /** @inheritdoc */
    public async Task<bool> TryUseAdministratorOtpAsync(StoredCredential credential, long timeStep, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await database.Accounts.Where(item => item.PublicId == credential.Account.PublicId && item.Status == "active" &&
            item.Role == "administrator" && item.PasswordHash == credential.PasswordHash &&
            (item.LastAdministratorOtpStep == null || item.LastAdministratorOtpStep < timeStep))
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.LastAdministratorOtpStep, timeStep), cancellationToken) == 1;
    }

    /**
     * Selects the active credential only if the password and recovery state have not changed.
     * @param database Current Users database context.
     * @param credential The account and credential state the caller verified.
     * @return A query guarded by the verified credential values.
     */
    private static IQueryable<UserRecord> CurrentCredential(UsersDbContext database, StoredCredential credential) =>
        database.Accounts.Where(item => item.PublicId == credential.Account.PublicId && item.Status == "active" &&
            item.PasswordHash == credential.PasswordHash && item.RecoveryCodeDigest == credential.RecoveryCodeDigest);

    /** Restores the domain account without exposing internal keys or the hash. */
    private static UserAccount ToAccount(UserRecord record) => new(
        record.PublicId,
        new ProviderIdentity(record.Issuer, record.Subject),
        record.Role == "administrator" ? UserRole.Administrator : UserRole.User,
        record.Status switch
        {
            "active" => UserStatus.Active,
            "banned" => UserStatus.Banned,
            "deactivated" => UserStatus.Deactivated,
            _ => throw new InvalidOperationException($"Unsupported persisted user status '{record.Status}'."),
        },
        record.CreatedAt, record.Username, record.Address, record.UpdatedAt);
}
