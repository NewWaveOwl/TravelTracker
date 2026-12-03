using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace TravelTracker.Users.Api.Contracts;

/** A local username, its one-use recovery code and its replacement password. */
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ResetPasswordRequest
{
    [Required, MaxLength(32)] public string Username { get; init; } = "";
    [Required, StringLength(64, MinimumLength = 64)] public string RecoveryCode { get; init; } = "";
    [Required, MaxLength(128)] public string NewPassword { get; init; } = "";
}
