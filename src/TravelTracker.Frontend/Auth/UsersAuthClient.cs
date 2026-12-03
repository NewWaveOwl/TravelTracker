using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;
using TravelTracker.Frontend.Api;

namespace TravelTracker.Frontend.Auth;

/**
 * Signs travellers in and registers them through the Users API, the only place passwords are checked.
 * The token is read, not signature-checked: it came straight from the configured Users service and every API verifies it again.
 * @param http A bounded client with redirects and cookies disabled.
 * @param services Locates the Users API and refuses insecure destinations.
 * @param clock Supplies the session clock.
 */
public sealed class UsersAuthClient(HttpClient http, ServiceDirectory services, TimeProvider clock)
{
    /**
     * Checks a password.
     * @param username The submitted sign-in username.
     * @param password The submitted password, never logged or persisted.
     * @param authenticatorCode The administrator's one-time code, if supplied.
     * @param cancellationToken Cancels the request.
     * @return A session, or null when the credentials or the account standing were refused. Transport and server failures throw.
     */
    public Task<PasswordSession?> SignInAsync(string username, string password, string? authenticatorCode, CancellationToken cancellationToken) =>
        PostSignInAsync(username, password, authenticatorCode, cancellationToken);

    /**
     * Submits a registration without receiving account-existence information.
     * @param username The new account username.
     * @param password The new account password.
     * @param cancellationToken Cancels the request.
     * @return Whether the submission was accepted. Transport and server failures throw.
     */
    public async Task<bool> RegisterAsync(string username, string password, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(services.ProtectedUrlFor("Users", "/api/v1/auth/register"), new { username, password }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest) return false;
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent;
    }

    /**
     * Submits a one-use recovery code so the Users API can replace the local password.
     * @param username The account username.
     * @param recoveryCode The previously saved recovery code.
     * @param newPassword The replacement password.
     * @param cancellationToken Cancels the request.
     * @return Whether the service confirmed the change. Transport and server failures throw.
     */
    public async Task<bool> ResetPasswordAsync(string username, string recoveryCode, string newPassword, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(services.ProtectedUrlFor("Users", "/api/v1/auth/reset-password"),
            new { username, recoveryCode, newPassword }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest) return false;
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent;
    }

    private async Task<PasswordSession?> PostSignInAsync(string username, string password, string? authenticatorCode, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(services.ProtectedUrlFor("Users", "/api/v1/auth/login"),
            new { username, password, authenticatorCode }, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<TokenBody>(cancellationToken);
        if (body is not { AccessToken.Length: > 0 }) return null;

        var token = new JsonWebTokenHandler().ReadJsonWebToken(body.AccessToken);
        var expiresAt = new DateTimeOffset(token.ValidTo, TimeSpan.Zero);
        if (string.IsNullOrWhiteSpace(token.Subject) || expiresAt <= clock.GetUtcNow()) return null;
        var identity = new ClaimsIdentity([new("sub", token.Subject), new("name", username), new("scope", body.Scope ?? "")], "password", "name", null);
        return new(new ClaimsPrincipal(identity), body.AccessToken, expiresAt);
    }

    private sealed record TokenBody(string? AccessToken, string? Scope);
}
