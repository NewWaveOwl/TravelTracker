using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace TravelTracker.Users.Api.Contracts;

/** Current password confirmation before replacing the account's recovery code. */
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class GenerateRecoveryCodeRequest
{
    [Required, MaxLength(128)] public string CurrentPassword { get; init; } = "";
}
