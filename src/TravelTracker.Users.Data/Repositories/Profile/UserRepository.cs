using Microsoft.EntityFrameworkCore;
using Npgsql;
using TravelTracker.Users.Data.Entities;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Data.Repositories.Profile;

/**
 * Persists profile operations against the Users-owned PostgreSQL account table.
 * @param factory Creates contexts for the Users database.
 * @param timeProvider Supplies the time for picture audit records.
 */
public sealed class UserRepository(IDbContextFactory<UsersDbContext> factory, TimeProvider? timeProvider = null) : IUserRepository
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    /** Allocates internal keys for new account rows while the caller holds the provisioning lock. */
    private static readonly EntityIdGenerator IdGenerator = new();

    /** @inheritdoc */
    public async Task<(bool CanRead, byte[]? Picture)> ReadPictureAsync(ProviderIdentity identity, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.AsNoTracking()
            .Where(item => item.Issuer == identity.Issuer && item.Subject == identity.Subject)
            .Select(item => new
            {
                item.Status,
                Picture = item.Status == "deactivated" || item.Picture == null ? null : item.Picture.Content
            })
            .SingleOrDefaultAsync(cancellationToken);
        return (record?.Status != "deactivated", record?.Picture);
    }

    /** @inheritdoc */
    public async Task<bool> ReplacePictureAsync(ProviderIdentity identity, byte[] picture, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.Include(item => item.Picture).SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject, cancellationToken);
        if (record?.Status != "active") return false;
        if (record.Picture is null)
            record.Picture = new UserPictureRow { AccountId = record.Id, Content = picture };
        else
            record.Picture.Content = picture;
        record.ConcurrencyToken = Guid.NewGuid();
        RecordProfileAudit(database, record.PublicId, "picture.replaced", "Self-service picture replacement", clock.GetUtcNow());
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException failure) when (failure.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_UserPictures" })
        {
            throw new DbUpdateConcurrencyException("The picture was concurrently created.", failure);
        }
        return true;
    }

    /**
     * Finds an account by the exact validated issuer and subject pair.
     * @param identity The identity-provider issuer and subject.
     * @param cancellationToken Cancels the lookup.
     * @return The account or null when absent.
     */
    public async Task<UserAccount?> FindByProviderIdentityAsync(ProviderIdentity identity, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject,
            cancellationToken);
        return record is null ? null : ToAccount(record);
    }

    /**
     * Finds an account by its public UUID.
     * @param publicId The public account identifier.
     * @param cancellationToken Cancels the lookup.
     * @return The account or null when absent.
     */
    public async Task<UserAccount?> FindByPublicIdAsync(Guid publicId, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(item => item.PublicId == publicId, cancellationToken);
        return record is null ? null : ToAccount(record);
    }

    /**
     * Finds an existing profile or provisions an active traveller with empty optional profile fields.
     * @param identity The validated identity-provider issuer and subject.
     * @param createdAt The application time for a new account.
     * @param cancellationToken Cancels the lookup or save.
     * @return The existing or newly saved account.
     */
    public async Task<UserAccount> GetOrCreateAsync(ProviderIdentity identity, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var existing = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject,
            cancellationToken);
        if (existing is not null) return ToAccount(existing);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({EntityIdGenerator.ProvisioningLock})", cancellationToken);
        existing = await database.Accounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject,
            cancellationToken);
        if (existing is not null) return ToAccount(existing);

        var account = UserAccount.CreateTraveller(identity, ToPersistedUtc(createdAt));
        var record = new UserRecord
        {
            Id = await IdGenerator.NextAsync(database, cancellationToken),
            PublicId = account.PublicId,
            Issuer = identity.Issuer,
            Subject = identity.Subject,
            Role = RoleValue(account.Role),
            Status = StatusValue(account.Status),
            CreatedAt = account.CreatedAt,
            ConcurrencyToken = Guid.NewGuid(),
        };
        database.Accounts.Add(record);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToAccount(record);
    }

    /**
     * Saves only supplied profile fields for an active owner and advances the concurrency token.
     * @param identity The validated owner identity.
     * @param address The replacement address, or null to clear it when supplied.
     * @param addressSpecified Whether the address field was supplied.
     * @param updatedAt The application time for this update.
     * @param cancellationToken Cancels the read or save.
     * @return Saved profile, unchanged inactive account, or null when absent.
     * @throws DbUpdateConcurrencyException when another writer changed the record after it was loaded.
     */
    public async Task<UserAccount?> UpdateProfileAsync(
        ProviderIdentity identity,
        string? address,
        bool addressSpecified,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var record = await database.Accounts.SingleOrDefaultAsync(
            item => item.Issuer == identity.Issuer && item.Subject == identity.Subject, cancellationToken);
        if (record is null) return null;
        if (record.Status != "active") return ToAccount(record);

        if (addressSpecified) record.Address = address;
        record.UpdatedAt = ToPersistedUtc(updatedAt);
        record.ConcurrencyToken = Guid.NewGuid();
        RecordProfileAudit(database, record.PublicId, "profile.updated", "Self-service profile update", updatedAt);
        await database.SaveChangesAsync(cancellationToken);
        return ToAccount(record);
    }

    // Save the audit row in the same transaction as the mutation. The actor and target are the same owner.
    private static void RecordProfileAudit(UsersDbContext database, Guid owner, string action, string reason, DateTimeOffset recordedAt) =>
        database.AdministratorAudit.Add(new AdministratorAuditRow
        {
            AuditId = Guid.CreateVersion7(),
            UserId = owner,
            ActorUserId = owner,
            Action = action,
            Reason = reason,
            RecordedAt = ToPersistedUtc(recordedAt),
        });

    /**
     * Restores the domain account without exposing internal keys or concurrency tokens.
     * @param record The persisted account row.
     * @return The matching domain account.
     */
    static UserAccount ToAccount(UserRecord record) =>
        new(
            record.PublicId,
            new ProviderIdentity(record.Issuer, record.Subject),
            ParseRole(record.Role),
            ParseStatus(record.Status),
            record.CreatedAt,
            record.Username,
            record.Address,
            record.UpdatedAt);

    /**
     * Converts a persisted role code to its domain value.
     * @param role The saved role code.
     * @return The domain role.
     */
    static UserRole ParseRole(string role) => role switch
    {
        "traveller" => UserRole.User,
        "administrator" => UserRole.Administrator,
        _ => throw new InvalidOperationException($"Unsupported persisted user role '{role}'."),
    };

    /**
     * Converts a persisted account status code to its domain value.
     * @param status The saved status code.
     * @return The domain account status.
     */
    static UserStatus ParseStatus(string status) => status switch
    {
        "active" => UserStatus.Active,
        "banned" => UserStatus.Banned,
        "deactivated" => UserStatus.Deactivated,
        _ => throw new InvalidOperationException($"Unsupported persisted user status '{status}'."),
    };

    /**
     * Converts a domain role to its stable persisted code.
     * @param role The domain role.
     * @return The persisted role code.
     */
    static string RoleValue(UserRole role) => role switch
    {
        UserRole.User => "traveller",
        UserRole.Administrator => "administrator",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported user role."),
    };

    /**
     * Converts a domain account status to its stable persisted code.
     * @param status The domain account status.
     * @return The persisted status code.
     */
    static string StatusValue(UserStatus status) => status switch
    {
        UserStatus.Active => "active",
        UserStatus.Banned => "banned",
        UserStatus.Deactivated => "deactivated",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported user status."),
    };

    /**
     * Converts a timestamp to PostgreSQL's UTC microsecond precision.
     * @param value The timestamp supplied by the owning application.
     * @return A UTC timestamp rounded down to microsecond precision.
     */
    static DateTimeOffset ToPersistedUtc(DateTimeOffset value)
    {
        var universalTime = value.ToUniversalTime();
        return new DateTimeOffset(universalTime.Ticks - universalTime.Ticks % 10, TimeSpan.Zero);
    }
}
