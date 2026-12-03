using Microsoft.Extensions.Logging;
using TravelTracker.Trips.Api.References;
using TravelTracker.Trips.Data.Repositories;
using TravelTracker.Trips.Domain.Models;

namespace TravelTracker.Trips.Api.Trips;

/**
 * Returns trips only to their owner. Account standing is checked live first: deactivated and unknown accounts
 * are refused, banned accounts may still read their own trips, and an unconfirmed standing fails closed.
 *
 * @param trips Reads owner-scoped trips.
 * @param usersStanding Checks account standing live from the Users service.
 * @param logger Records each refusal and fail-closed decision without identity values.
 */
public sealed class TripReadService(ITripRepository trips, UsersStandingClient usersStanding, ILogger<TripReadService> logger)
{
    /**
     * Reads a trip for the caller, applying the live standing rule before the owner-scoped lookup.
     *
     * @param caller The issuer and subject from the caller's validated token.
     * @param tripId The public trip identifier from the route.
     * @param cancellationToken Cancels the lookups.
     * @return Found with the trip, or the category explaining why it was not returned.
     */
    public async Task<TripReadOutcome> GetOwnedAsync(CallerIdentity caller, Guid tripId, CancellationToken cancellationToken)
    {
        if (await CheckStandingAsync(caller, cancellationToken) is { } refusal)
            return refusal;

        var trip = await trips.GetOwnedByIdAsync(tripId, caller.Issuer, caller.Subject, cancellationToken);
        if (trip is null)
        {
            logger.LogInformation("trip read found no trip owned by this caller.");
            return new(TripReadStatus.NotFound, null);
        }
        logger.LogInformation("trip read returned one owned trip.");
        return new(TripReadStatus.Found, trip);
    }

    /**
     * Lists the caller's saved trip summaries after the same live check as trip detail.
     *
     * @param caller The issuer and subject from the caller's validated token.
     * @param cancellationToken Cancels the lookups.
     * @return Found with the caller's trips, or the reason the read was refused.
     */
    public async Task<(TripReadStatus Status, IReadOnlyList<TripHistoryEntry> Trips)> ListOwnedAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (await CheckStandingAsync(caller, cancellationToken) is { } refusal)
            return (refusal.Status, []);

        return (TripReadStatus.Found, await trips.ListOwnedAsync(caller.Issuer, caller.Subject, cancellationToken));
    }

    /**
     * Applies the live standing rule shared by trip detail and the trip list.
     *
     * @param caller The issuer and subject from the caller's validated token.
     * @param cancellationToken Cancels the standing lookup.
     * @return The refusal, or null when the caller may read their trips.
     */
    private async Task<TripReadOutcome?> CheckStandingAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(caller.Issuer) || string.IsNullOrWhiteSpace(caller.Subject))
        {
            logger.LogWarning("trip read refused: the caller identity is incomplete.");
            return new(TripReadStatus.Unauthorized, null);
        }

        var standing = await usersStanding.GetStandingAsync(caller, cancellationToken);
        if (standing.Status == ReferenceStatus.NotFound)
        {
            logger.LogInformation("trip read refused: no account matches this sign-in.");
            return new(TripReadStatus.AccountRejected, null);
        }
        if (standing.Status != ReferenceStatus.Found)
        {
            logger.LogWarning("trip read failed closed: account standing could not be confirmed ({Detail}).", standing.Detail);
            return new(TripReadStatus.DependencyUnavailable, null);
        }
        if (standing.Value!.Status == AccountStanding.Deactivated)
        {
            logger.LogWarning("trip read refused: account standing is deactivated.");
            return new(TripReadStatus.AccountRejected, null);
        }

        return null;
    }
}
