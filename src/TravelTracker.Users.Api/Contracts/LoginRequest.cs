using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace TravelTracker.Users.Api.Contracts;

/** Password sign-in with a separate authenticator code required for administrator accounts. */
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class LoginRequest
{
    [Required, MaxLength(32)] public string Username { get; init; } = "";
    [Required, MaxLength(128)] public string Password { get; init; } = "";
    [MaxLength(6)] public string? AuthenticatorCode { get; init; }
}
