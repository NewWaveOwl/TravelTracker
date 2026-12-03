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
 * Registers password accounts and issues access tokens. Passwords are hashed with ASP.NET Core's PasswordHasher and only the hash is stored.
 * @param credentials Password credential store.
 * @param tokens Signs the access tokens.
 * @param configuration Supplies the issuer and the service credential.
 * @param timeProvider Supplies the registration time.
 * @param throttle Locks a username after repeated failed sign-ins.
 * @param administratorMfa Verifies the administrator's second factor before issuing access.
 * @param logger Records outcomes without usernames, passwords or tokens.
 */
[ApiController]
[Route("api/v1/auth")]
[AllowAnonymous]
public sealed class AuthController(ICredentialRepository credentials, TokenIssuer tokens, IConfiguration configuration,
    TimeProvider timeProvider, LoginThrottle throttle, AdministratorMfa administratorMfa, ILogger<AuthController> logger) : ControllerBase
{
    /** Shared name of the per-address API limit on credential submissions. */
    internal const string CredentialRateLimit = "users-credentials";

    /** Hash checked when the login is unknown, so a miss costs the same as a wrong password. */
    private static readonly string DummyHash = PasswordCredentials.Hash("not-a-real-password");

    /**
     * Attempts to create a traveller without disclosing whether the username exists.
     * @param request The username and password.
     * @return The same empty acknowledgment for any valid submission, or a validation or availability failure.
     */
    [HttpPost("register")]
    [EnableRateLimiting(CredentialRateLimit)]
    public async Task<IResult> Register(CredentialsRequest request)
    {
        if (Unavailable() is { } unavailable) return unavailable;
        var username = request.Username.Trim();
        var errors = new Dictionary<string, string[]>();
        // the domain owns the username rules, so ask it rather than repeating them
        var probe = new UserAccount(Guid.CreateVersion7(), new ProviderIdentity("registration", "probe"), UserRole.User, UserStatus.Active, timeProvider.GetUtcNow(), username);
        if (username.Length == 0) errors["username"] = ["Enter a username."];
        else if (probe.Validate().TryGetValue("username", out var usernameErrors)) errors["username"] = usernameErrors;
        if (PasswordCredentials.Validate(request.Password) is { } passwordError) errors["password"] = [passwordError];
        if (errors.Count != 0) return Results.ValidationProblem(errors);

        var issuer = configuration["Authentication:Bearer:Issuer"]!;
        await credentials.RegisterAsync(issuer, username, PasswordCredentials.Hash(request.Password),
            timeProvider.GetUtcNow(), HttpContext.RequestAborted);
        Response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }

    /**
     * Checks the password and, for an administrator, a one-use authenticator code before issuing a token.
     * @param request The username, password and optional administrator code.
     * @return The token, 401 for any wrong credential, or 403 for an account that is not active.
     */
    [HttpPost("login")]
    [EnableRateLimiting(CredentialRateLimit)]
    public async Task<IResult> Login(LoginRequest request)
    {
        if (Unavailable() is { } unavailable) return unavailable;
        var cancellationToken = HttpContext.RequestAborted;
        if (await throttle.TryBeginAsync(request.Username, cancellationToken) is { } retryAfter)
        {
            logger.LogWarning("Sign-in refused: the username is locked after repeated failures.");
            Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many failed sign-ins. Try again later.");
        }
        var stored = await credentials.FindAsync(request.Username, cancellationToken);
        var result = PasswordCredentials.Verify(stored?.PasswordHash ?? DummyHash, request.Password);
        if (stored is null || result == PasswordVerificationResult.Failed)
        {
            logger.LogWarning("Sign-in refused: unknown username or wrong password.");
            return Results.Unauthorized();
        }
        if (stored.Account.Status != UserStatus.Active)
        {
            logger.LogWarning("Sign-in refused: the account is {Status}.", stored.Account.Status);
            return Results.Forbid();
        }
        var administrator = stored.Account.Role == UserRole.Administrator;
        if (administrator && !await administratorMfa.VerifyAsync(stored, request.AuthenticatorCode, cancellationToken))
        {
            logger.LogWarning("Sign-in refused: administrator verification failed.");
            return Results.Unauthorized();
        }
        var verifiedHash = stored.PasswordHash;
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            verifiedHash = PasswordCredentials.Hash(request.Password);
            if (!await credentials.TryUpdateHashAsync(stored.Account.PublicId, stored.PasswordHash, verifiedHash, cancellationToken))
                return Results.Unauthorized();
        }
        var current = await credentials.FindByIdentityAsync(stored.Account.ProviderIdentity, cancellationToken);
        if (current is null || current.PasswordHash != verifiedHash || current.Account.Role != stored.Account.Role ||
            tokens.ForAccount(current.Account, administrator) is not { } token)
            return Results.Unauthorized();

        await throttle.ResetAsync(request.Username, cancellationToken);
        return Results.Ok(token);
    }

    /**
     * Issues the users.access token to a backend that presents the operator-owned service credential.
     * @return The service token, or 401 for a missing or wrong credential.
     */
    [HttpPost("service-token")]
    public IResult ServiceToken()
    {
        if (Unavailable() is { } unavailable) return unavailable;
        var authorization = Request.Headers.Authorization.ToString();
        var supplied = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..] : "";
        if (!SecretVerifier.Matches(configuration["UsersAccess:ServiceToken"], supplied))
        {
            logger.LogWarning("Service token refused: the credential was missing, wrong, or UsersAccess:ServiceToken is not configured or shorter than 32 characters.");
            return Results.Unauthorized();
        }
        return Results.Ok(tokens.ForService());
    }

    private IResult? Unavailable()
    {
        if (configuration["Authentication:Bearer:Provider"] == BearerSettings.SupabaseProvider)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Password sign-in is handled by Supabase Auth.");
        if (!Request.IsHttps) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Sign-in requires HTTPS.");
        if (tokens.Configured && !string.IsNullOrWhiteSpace(configuration["Authentication:Bearer:Issuer"])) return null;
        logger.LogError("Sign-in is unavailable: Authentication:Issuer:PrivateKey or Authentication:Bearer:Issuer is not configured.");
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Sign-in is not configured.");
    }
}
