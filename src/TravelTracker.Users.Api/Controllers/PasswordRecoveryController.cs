using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TravelTracker.Security.Authentication;
using TravelTracker.Users.Api.Contracts;
using TravelTracker.Users.Api.Services;
using TravelTracker.Users.Data.Repositories.Credentials;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Domain.Types;

namespace TravelTracker.Users.Api.Controllers;

/**
 * Generates and consumes recovery codes for built-in password accounts.
 * @param credentials Persists credentials and consumes each code atomically.
 * @param configuration Selects the identity provider.
 * @param throttle Limits password confirmations for each authenticated account.
 */
[ApiController]
public sealed class PasswordRecoveryController(ICredentialRepository credentials, IConfiguration configuration, LoginThrottle throttle) : ControllerBase
{
    /**
     * Issues a new private recovery code after verifying the signed-in caller's password.
     * @param request The current password.
     * @return The sole plaintext copy of the code, or an authorization, validation or concurrency failure.
     */
    [HttpPost("/api/v1/users/me/recovery-code")]
    [Authorize(Policy = ScopePolicies.UsersWrite)]
    public async Task<IResult> Generate(GenerateRecoveryCodeRequest request)
    {
        if (Unavailable() is { } unavailable) return unavailable;
        var issuer = User.FindFirstValue("iss");
        var subject = User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject)) return Results.Unauthorized();

        var cancellationToken = HttpContext.RequestAborted;
        var stored = await credentials.FindByIdentityAsync(new ProviderIdentity(issuer, subject), cancellationToken);
        if (stored?.Account.Status != UserStatus.Active) return Results.Forbid();
        if (await throttle.TryBeginPasswordConfirmationAsync(stored.Account.PublicId, cancellationToken) is { } retryAfter)
        {
            Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many password confirmations. Try again later.");
        }
        if (PasswordCredentials.Verify(stored.PasswordHash, request.CurrentPassword) == PasswordVerificationResult.Failed)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["currentPassword"] = ["The current password is not correct."] });

        var bytes = RandomNumberGenerator.GetBytes(32);
        var recoveryCode = Convert.ToHexStringLower(bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        CryptographicOperations.ZeroMemory(bytes);
        return await credentials.TrySetRecoveryCodeAsync(stored, digest, cancellationToken)
            ? Results.Ok(new { recoveryCode })
            : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The account changed. Try again.");
    }

    /**
     * Resets a password by atomically consuming a previously generated recovery code.
     * @param request The username, recovery code and replacement password.
     * @return An empty acknowledgment, or a generic failure when a code cannot be used.
     */
    [HttpPost("/api/v1/auth/reset-password")]
    [EnableRateLimiting(AuthController.CredentialRateLimit)]
    [AllowAnonymous]
    public async Task<IResult> Reset(ResetPasswordRequest request)
    {
        if (Unavailable() is { } unavailable) return unavailable;
        if (PasswordCredentials.Validate(request.NewPassword) is { } error)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["newPassword"] = [error] });

        var bytes = new byte[32];
        if (Convert.FromHexString(request.RecoveryCode, bytes, out _, out _) != System.Buffers.OperationStatus.Done)
            return InvalidCode();

        var digest = SHA256.HashData(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        var cancellationToken = HttpContext.RequestAborted;
        var stored = await credentials.FindAsync(request.Username, cancellationToken);
        if (stored?.Account.Status != UserStatus.Active || stored.RecoveryCodeDigest is null ||
            !CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(stored.RecoveryCodeDigest)))
            return InvalidCode();

        return await credentials.TryRecoverAsync(stored, PasswordCredentials.Hash(request.NewPassword), cancellationToken)
            ? Results.NoContent() : InvalidCode();
    }

    private static IResult InvalidCode() =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The recovery code or username could not be verified.");

    private IResult? Unavailable()
    {
        Response.Headers.CacheControl = "private, no-store";
        if (configuration["Authentication:Bearer:Provider"] == BearerSettings.SupabaseProvider) return Results.NotFound();
        return Request.IsHttps ? null : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password recovery requires HTTPS.");
    }
}
