using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using TravelTracker.Users.Data.Repositories.Credentials;

namespace TravelTracker.Users.Api.Services;

/**
 * Verifies operator-provisioned RFC 6238 TOTP factors for built-in administrators.
 * @param configuration Supplies each account's private seed to the Users service only.
 * @param clock Supplies the current UTC time.
 * @param credentials Consumes a successful time step across all replicas.
 */
public sealed class AdministratorMfa(IConfiguration configuration, TimeProvider clock, ICredentialRepository credentials)
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /**
     * Checks whether a built-in account has a usable seed in this Users deployment.
     * @param accountId The account's public identifier.
     * @return Whether the configured seed passes the sign-in decoder.
     */
    public bool IsConfigured(Guid accountId)
    {
        Span<byte> key = stackalloc byte[20];
        try { return DecodeSeed(Seed(accountId), key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private string? Seed(Guid accountId) => configuration[$"Authentication:AdminMfa:Secrets:{accountId:N}"];

    /**
     * Verifies a six-digit code within one 30-second step of server time and consumes that step.
     * @param credential The administrator whose password was just verified.
     * @param code The user's submitted authenticator code.
     * @param cancellationToken Cancels writing the replay guard.
     * @return Whether verification succeeded with a step that had never been used.
     */
    public async Task<bool> VerifyAsync(StoredCredential credential, string? code, CancellationToken cancellationToken)
    {
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit) ||
            !int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return false;

        var seed = Seed(credential.Account.PublicId);
        var key = new byte[20];
        long? matchedStep = null;
        try
        {
            if (!DecodeSeed(seed, key)) return false;

            var currentStep = clock.GetUtcNow().ToUnixTimeSeconds() / 30;
            for (var step = currentStep - 1; step <= currentStep + 1; step++)
            {
                if (step >= 0 && Matches(key, step, value)) matchedStep = step;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        return matchedStep is { } verifiedStep &&
            await credentials.TryUseAdministratorOtpAsync(credential, verifiedStep, cancellationToken);
    }

    /**
     * Decodes the unpadded Base32 encoding of a 160-bit seed.
     * @param seed The operator-provisioned value.
     * @param output The 20-byte destination, cleared by the caller.
     * @return Whether the configuration holds a seed in the expected encoding.
     */
    private static bool DecodeSeed(string? seed, Span<byte> output)
    {
        if (seed is not { Length: 32 }) return false;
        var bits = 0;
        var buffer = 0;
        var index = 0;
        foreach (var character in seed)
        {
            var digit = Base32Alphabet.IndexOf(char.ToUpperInvariant(character));
            if (digit < 0) return false;
            buffer = (buffer << 5) | digit;
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            output[index++] = (byte)(buffer >> bits);
        }
        return true;
    }

    /**
     * Compares the six-digit HOTP truncation with the submitted code in fixed time.
     * @param key The decoded authenticator seed.
     * @param step The 30-second TOTP counter.
     * @param submitted The parsed user code.
     * @return Whether the code matches for this time step.
     */
    private static bool Matches(ReadOnlySpan<byte> key, long step, int submitted)
    {
        Span<byte> message = stackalloc byte[sizeof(long)];
        Span<byte> digest = stackalloc byte[20];
        BinaryPrimitives.WriteInt64BigEndian(message, step);
        HMACSHA1.HashData(key, message, digest);
        var offset = digest[^1] & 0x0f;
        var expected = (BinaryPrimitives.ReadInt32BigEndian(digest[offset..]) & int.MaxValue) % 1_000_000;
        Span<byte> expectedBytes = stackalloc byte[sizeof(int)];
        Span<byte> submittedBytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(expectedBytes, expected);
        BinaryPrimitives.WriteInt32BigEndian(submittedBytes, submitted);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, submittedBytes);
    }
}
