using TravelTracker.Users.Data.Repositories.Credentials;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Tests.Support;

/** In-memory credential store for host tests; real persistence is verified against PostgreSQL. */
public sealed class MemoryCredentialRepository : ICredentialRepository
{
    readonly List<(string Login, StoredCredential Credential)> entries = [];
    readonly Dictionary<Guid, long> usedAdministratorSteps = [];
    private int calls;
    public int Calls => calls;
    public bool Unavailable { get; set; }
    public Func<CancellationToken, Task>? AfterLoginLookup { get; set; }

    /** The stored credential for a login. */
    public StoredCredential For(string login) => Find(login)!;

    /** Adds a credential the way registration would, without hashing, for tests that only need a login to exist. */
    public void Seed(string login, string issuer, string subject, string passwordHash = "unused") => entries.Add((login, new StoredCredential(
        new UserAccount(Guid.CreateVersion7(), new ProviderIdentity(issuer, subject), UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow, username: login), passwordHash)));

    /** Removes every credential. */
    public void Unregister() => entries.Clear();

    /** Changes the account standing for a login. */
    public void SetStatus(string login, UserStatus status)
    {
        var index = entries.FindIndex(entry => entry.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
        entries[index] = (entries[index].Login, entries[index].Credential with { Account = entries[index].Credential.Account with { Status = status } });
    }

    /** Changes the role for a login. */
    public void SetRole(string login, UserRole role)
    {
        var index = entries.FindIndex(entry => entry.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
        entries[index] = (entries[index].Login, entries[index].Credential with { Account = entries[index].Credential.Account with { Role = role } });
    }

    public Task<UserAccount?> RegisterAsync(string issuer, string login, string passwordHash, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        if (Find(login) is not null) return Task.FromResult<UserAccount?>(null);
        var id = Guid.CreateVersion7();
        var account = new UserAccount(id, new ProviderIdentity(issuer, id.ToString("D")), UserRole.User, UserStatus.Active, createdAt, username: login);
        entries.Add((login, new StoredCredential(account, passwordHash)));
        return Task.FromResult<UserAccount?>(account);
    }

    public async Task<StoredCredential?> FindAsync(string login, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        // the message stands in for a provider diagnostic that must never reach a client
        if (Unavailable) throw new InvalidOperationException("credential-store-secret-diagnostic");
        var credential = Find(login);
        if (AfterLoginLookup is not null) await AfterLoginLookup(cancellationToken);
        return credential;
    }

    public Task<StoredCredential?> FindByIdentityAsync(ProviderIdentity identity, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        return Task.FromResult(entries.Select(entry => entry.Credential)
            .FirstOrDefault(credential => credential.Account.ProviderIdentity == identity));
    }

    public Task<bool> TryUpdateHashAsync(Guid publicId, string expectedPasswordHash, string passwordHash,
        CancellationToken cancellationToken, bool invalidateRecoveryCode = false)
    {
        var index = entries.FindIndex(entry => entry.Credential.Account.PublicId == publicId &&
            entry.Credential.Account.Status == UserStatus.Active && entry.Credential.PasswordHash == expectedPasswordHash);
        if (index < 0) return Task.FromResult(false);
        var entry = entries[index];
        entries[index] = (entry.Login, entry.Credential with
        {
            PasswordHash = passwordHash,
            RecoveryCodeDigest = invalidateRecoveryCode ? null : entry.Credential.RecoveryCodeDigest,
        });
        return Task.FromResult(true);
    }

    public Task<bool> TrySetRecoveryCodeAsync(StoredCredential credential, string digest, CancellationToken cancellationToken) =>
        ChangeRecovery(credential, credential with { RecoveryCodeDigest = digest });

    public Task<bool> TryRecoverAsync(StoredCredential credential, string passwordHash, CancellationToken cancellationToken) =>
        credential.RecoveryCodeDigest is null ? Task.FromResult(false) :
            ChangeRecovery(credential, credential with { PasswordHash = passwordHash, RecoveryCodeDigest = null });

    public Task<bool> TryUseAdministratorOtpAsync(StoredCredential credential, long timeStep, CancellationToken cancellationToken)
    {
        lock (usedAdministratorSteps)
        {
            if (!entries.Any(entry => entry.Credential == credential) || credential.Account.Role != UserRole.Administrator ||
                credential.Account.Status != UserStatus.Active ||
                usedAdministratorSteps.GetValueOrDefault(credential.Account.PublicId, -1) >= timeStep)
                return Task.FromResult(false);
            usedAdministratorSteps[credential.Account.PublicId] = timeStep;
            return Task.FromResult(true);
        }
    }

    private Task<bool> ChangeRecovery(StoredCredential current, StoredCredential replacement)
    {
        var index = entries.FindIndex(entry => entry.Credential == current && current.Account.Status == UserStatus.Active);
        if (index < 0) return Task.FromResult(false);
        entries[index] = (entries[index].Login, replacement);
        return Task.FromResult(true);
    }

    StoredCredential? Find(string login) => entries.FirstOrDefault(entry => entry.Login.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase)).Credential;
}
