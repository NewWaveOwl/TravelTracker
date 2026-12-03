using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Data.Repositories.Credentials;

/**
 * Stores and reads password sign-in credentials alongside the account they belong to.
 */
public interface ICredentialRepository
{
    /**
     * Creates an active traveller that can sign in with the given username.
     * @param issuer Issuer recorded on the new account.
     * @param username Sign-in name, compared case-insensitively.
     * @param passwordHash Already-hashed password.
     * @param createdAt The application time for the new account.
     * @param cancellationToken Cancels the save.
     * @return The new account, or null when the username is already registered.
     */
    Task<UserAccount?> RegisterAsync(string issuer, string username, string passwordHash, DateTimeOffset createdAt, CancellationToken cancellationToken);

    /**
     * Finds the account and stored password hash for a username.
     * @param username Sign-in name, compared case-insensitively.
     * @param cancellationToken Cancels the lookup.
     * @return The account and hash, or null when no password account has that username.
     */
    Task<StoredCredential?> FindAsync(string username, CancellationToken cancellationToken);

    /**
     * Finds the password credential for the identity a validated token names.
     * @param identity The issuer and subject of the authenticated caller.
     * @param cancellationToken Cancels the lookup.
     * @return The account and hash, or null when that account has no password credential.
     */
    Task<StoredCredential?> FindByIdentityAsync(ProviderIdentity identity, CancellationToken cancellationToken);

    /**
     * Replaces the hash when the hasher asks for a stronger one or the owner changes the password.
     * @param publicId The account whose hash changes.
     * @param expectedPasswordHash The verified current hash, protecting a newer credential.
     * @param passwordHash The new hash.
     * @param cancellationToken Cancels the save.
     * @param invalidateRecoveryCode Whether this is an explicit password change that invalidates recovery codes.
     * @return Whether the current active credential was updated.
     */
    Task<bool> TryUpdateHashAsync(Guid publicId, string expectedPasswordHash, string passwordHash,
        CancellationToken cancellationToken, bool invalidateRecoveryCode = false);

    /**
     * Replaces the recovery code only while the verified credential is current.
     * @param credential The active credential read before password verification.
     * @param digest The digest of the new high-entropy code.
     * @param cancellationToken Cancels the save.
     * @return Whether the recovery digest was saved.
     */
    Task<bool> TrySetRecoveryCodeAsync(StoredCredential credential, string digest, CancellationToken cancellationToken);

    /**
     * Consumes a recovery code and sets the new password in one write.
     * @param credential The credential read before code verification.
     * @param passwordHash The replacement password hash.
     * @param cancellationToken Cancels the save.
     * @return Whether the active credential matched the supplied version and was changed.
     */
    Task<bool> TryRecoverAsync(StoredCredential credential, string passwordHash, CancellationToken cancellationToken);

    /**
     * Claims a verified administrator authenticator step once across Users replicas.
     * @param credential The password credential verified for sign-in.
     * @param timeStep The verified TOTP time counter.
     * @param cancellationToken Cancels the write.
     * @return Whether an active administrator's unchanged credential claimed this newer step.
     */
    Task<bool> TryUseAdministratorOtpAsync(StoredCredential credential, long timeStep, CancellationToken cancellationToken);
}
