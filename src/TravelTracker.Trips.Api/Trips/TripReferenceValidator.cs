using Microsoft.Extensions.Logging;
using TravelTracker.Trips.Api.References;
using TravelTracker.Trips.Domain.Models;

namespace TravelTracker.Trips.Api.Trips;

/**
 * Checks a draft trip before it may be saved: the caller's account must be live and active, every
 * referenced place and transport mode must be visible to the caller, and the itinerary must follow
 * the trip rules. The result carries snapshot values copied from those services; nothing is stored here.
 * Every refusal and every fail-closed path is logged without tokens or caller identity values.
 *
 * @param accommodations Reads accommodation places from the Accommodations service.
 * @param attractions Reads attraction places from the Attractions service.
 * @param routePoints Reads transport stop route points from the Transport service.
 * @param transportModes Reads transport modes from the Transport service.
 * @param usersStanding Checks account standing live from the Users service.
 * @param logger Records each refusal and fail-closed decision.
 */
public sealed class TripReferenceValidator(AccommodationReferenceClient accommodations, AttractionReferenceClient attractions,
    RoutePointReferenceClient routePoints, TransportModeReferenceClient transportModes, UsersStandingClient usersStanding,
    ILogger<TripReferenceValidator> logger)
{
    private static readonly HashSet<string> SupportedTypes =
        [TripPlaceTypes.Accommodation, TripPlaceTypes.Attraction, TripPlaceTypes.TransportStop];

    /**
     * Validates a draft and builds its snapshot trip when every check passes. Credentials and account standing
     * are checked before the draft shape, so a banned or unknown caller never learns about field errors. The host
     * skips this order on create when field binding already failed, so the guarantee is made for replace only.
     *
     * @param caller The issuer and subject from the caller's validated token.
     * @param bearerToken The caller's access token, forwarded to the catalogue services.
     * @param draft The trip as submitted.
     * @param cancellationToken Cancels the outbound lookups.
     * @return Ready with the snapshot trip, or the first blocking outcome with field-tied errors.
     */
    public async Task<TripReferenceOutcome> ValidateAsync(CallerIdentity caller, string bearerToken, TripDraft draft,
        CancellationToken cancellationToken)
    {
        var refusal = CheckCredentials(caller, bearerToken) ?? await CheckStandingAsync(caller, cancellationToken)
            ?? CheckTypes(draft);
        return refusal ?? await ResolveDraftAsync(bearerToken, draft, cancellationToken);
    }

    /**
     * Checks that the caller is active before exposing any trip data.
     * @param caller The identity taken from the validated token.
     * @param bearerToken The token forwarded to catalogue services.
     * @param cancellationToken Cancels the live account check.
     * @return A blocking outcome, or null if the caller can save trips.
     */
    internal async Task<TripReferenceOutcome?> CheckCallerAsync(CallerIdentity caller, string bearerToken, CancellationToken cancellationToken) =>
        CheckCredentials(caller, bearerToken) ?? await CheckStandingAsync(caller, cancellationToken);

    /**
     * Validates the replacement draft after authorization and revision checks. The caller must already have passed
     * CheckCallerAsync: this method skips the credential and account standing checks.
     *
     * @param bearerToken The access token forwarded to the catalogue services.
     * @param draft The submitted replacement.
     * @param cancellationToken Cancels the outbound lookups.
     * @param tripId The trip's existing identifier.
     * @param revision The revision to assign if the replacement commits.
     * @return The validated replacement or the first blocking outcome.
     */
    internal async Task<TripReferenceOutcome> ValidateReplacementAsync(string bearerToken, TripDraft draft,
        CancellationToken cancellationToken, Guid tripId, long revision) =>
        CheckTypes(draft) ?? await ResolveDraftAsync(bearerToken, draft, cancellationToken, tripId, revision);

    /**
     * Refuses a missing identity or an access token that is blank or not a single token.
     *
     * @param caller The identity taken from the validated token.
     * @param bearerToken The token forwarded to catalogue services.
     * @return A blocking outcome, or null when the credentials are usable.
     */
    private TripReferenceOutcome? CheckCredentials(CallerIdentity caller, string bearerToken)
    {
        if (string.IsNullOrWhiteSpace(caller.Issuer) || string.IsNullOrWhiteSpace(caller.Subject) || string.IsNullOrWhiteSpace(bearerToken) || bearerToken.Any(char.IsWhiteSpace))
        {
            logger.LogWarning("trip check refused: the caller identity or access token is missing.");
            return Reject(TripReferenceStatus.Unauthorized, "a validated caller identity and access token are required.");
        }
        return null;
    }

    private TripReferenceOutcome? CheckTypes(TripDraft draft) {
        var errors = CheckPlaceReferences(draft);
        if (errors.Count == 0) return null;
        logger.LogWarning("trip check refused before catalogue lookups: {Count} place reference error(s).", errors.Count);
        return new(TripReferenceStatus.InvalidTrip, null, errors, "the submitted place references are invalid.");
    }

    /**
     * Reads the caller's live standing and refuses unknown, unconfirmed, banned and deactivated accounts.
     *
     * @param caller The identity taken from the validated token.
     * @param cancellationToken Cancels the live account check.
     * @return A blocking outcome, or null when the account is active.
     */
    private async Task<TripReferenceOutcome?> CheckStandingAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        var standing = await usersStanding.GetStandingAsync(caller, cancellationToken);
        if (standing.Status == ReferenceStatus.NotFound)
        {
            logger.LogInformation("trip check refused: no account matches this sign-in.");
            return Reject(TripReferenceStatus.AccountRejected, "no account exists for this sign-in.");
        }
        if (standing.Status != ReferenceStatus.Found)
        {
            logger.LogWarning("trip check failed closed: account standing could not be confirmed ({Detail}).", standing.Detail);
            return Reject(TripReferenceStatus.DependencyUnavailable, $"account standing could not be confirmed: {standing.Detail}");
        }
        if (standing.Value!.Status != AccountStanding.Active)
        {
            logger.LogWarning("trip check refused: account standing is {Status}, so trips cannot be saved.", standing.Value.Status);
            return Reject(TripReferenceStatus.AccountRejected, "banned and deactivated accounts cannot save trips.");
        }
        return null;
    }

    /**
     * Resolves every leg endpoint and transport mode, then builds the snapshot trip. Legs are looked up one after
     * another, three calls per leg, each with its own timeout and no shared deadline, so the worst case is
     * three timeouts per leg.
     *
     * @param bearerToken The caller's access token, forwarded to the catalogue services.
     * @param draft The trip as submitted.
     * @param cancellationToken Cancels the outbound lookups.
     * @param tripId The identifier of the trip being replaced, or null for a new trip.
     * @param revision The revision to give the snapshot trip.
     * @return Ready with the snapshot trip, or the first blocking outcome or collected field errors.
     */
    private async Task<TripReferenceOutcome> ResolveDraftAsync(string bearerToken, TripDraft draft,
        CancellationToken cancellationToken, Guid? tripId = null, long revision = 1)
    {
        var errors = new List<TripError>();
        var legs = new List<TripLeg>();
        List<TripPlace>? stops = null;
        if (draft.Legs.Count == 0 && draft.Stops is not null) {
            stops = [];
            for (var index = 0; index < draft.Stops.Count; index++) {
                var result = await ResolvePlaceAsync(draft.Stops[index], bearerToken, cancellationToken);
                var field = $"stops[{index}]";
                var blocking = BlockingFor(result, field);
                if (blocking is not null) return blocking;
                Collect(result, field, errors);
                if (result.Status == ReferenceStatus.Found) stops.Add(result.Value!);
            }
        }
        for (var index = 0; index < draft.Legs.Count; index++) {
            var leg = draft.Legs[index];
            var from = await ResolvePlaceAsync(leg.From, bearerToken, cancellationToken);
            if (BlockingFor(from, $"legs[{index}].from") is { } fromBlocking) return fromBlocking;
            var to = await ResolvePlaceAsync(leg.To, bearerToken, cancellationToken);
            if (BlockingFor(to, $"legs[{index}].to") is { } toBlocking) return toBlocking;
            var transport = await transportModes.GetModeAsync(leg.TransportModeId, bearerToken, cancellationToken);
            if (BlockingFor(transport, $"legs[{index}].transport") is { } transportBlocking) return transportBlocking;
            Collect(from, $"legs[{index}].from", errors);
            Collect(to, $"legs[{index}].to", errors);
            Collect(transport, $"legs[{index}].transport", errors);
            if (from.Status == ReferenceStatus.Found && to.Status == ReferenceStatus.Found && transport.Status == ReferenceStatus.Found)
                legs.Add(new(leg.Sequence, from.Value!, to.Value!, transport.Value!, leg.Departure, leg.Arrival, leg.EncodedPolyline));
        }
        if (errors.Count > 0)
        {
            logger.LogWarning("trip check refused: {Fields} absent or not available to this caller.", string.Join(", ", errors.Select(error => error.Field)));
            return new(TripReferenceStatus.ReferenceRejected, null, errors, "one or more references are absent or not available to this caller.");
        }

        try {
            var trip = Trip.Create(draft.Name, draft.TimeZone, draft.Start, draft.End, draft.IsRoundTrip, legs, tripId, revision, stops);
            logger.LogInformation("trip check passed: {Count} leg(s) snapshotted and ready to save.", trip.Legs.Count);
            return new(TripReferenceStatus.Ready, trip, [], "trip snapshot is ready to save.");
        }
        catch (TripValidationException exception)
        {
            logger.LogWarning("trip check refused: the itinerary broke {Count} trip rule(s).", exception.Errors.Count);
            return new(TripReferenceStatus.InvalidTrip, null, exception.Errors, "the itinerary breaks a trip rule.");
        }
    }

    /**
     * Routes one requested place to the service that owns it.
     *
     * @param reference The requested place; its type must already be supported.
     * @param bearerToken The caller's access token.
     * @param cancellationToken Cancels the lookup.
     * @return The place snapshot result from the owning service.
     */
    private Task<ReferenceResult<TripPlace>> ResolvePlaceAsync(TripPlaceReference reference, string bearerToken, CancellationToken cancellationToken) =>
        reference.Type switch
        {
            TripPlaceTypes.Accommodation => accommodations.GetPlaceAsync(reference.PlaceId, bearerToken, cancellationToken),
            TripPlaceTypes.Attraction => attractions.GetPlaceAsync(reference.PlaceId, bearerToken, cancellationToken),
            TripPlaceTypes.TransportStop => routePoints.GetTransportStopAsync(reference.PlaceId, bearerToken, cancellationToken),
            _ => throw new InvalidOperationException("Place types are checked before any lookup is resolved.")
        };

    /**
     * Checks public place references and any explicit stop order before an outbound catalogue call.
     *
     * @param draft The trip as submitted.
     * @return Field errors for unsupported types, missing identifiers or stops that disagree with the journeys.
     */
    private static List<TripError> CheckPlaceReferences(TripDraft draft) {
        var errors = new List<TripError>();
        for (var index = 0; index < draft.Legs.Count; index++) {
            Check(draft.Legs[index].From, $"legs[{index}].from");
            Check(draft.Legs[index].To, $"legs[{index}].to");
        }
        if (draft.Stops is null) return errors;
        for (var index = 0; index < draft.Stops.Count; index++) Check(draft.Stops[index], $"stops[{index}]");
        if (draft.Legs.Count == 0) {
            if (draft.Stops.Count > 1) errors.Add(new("stops", "multiple stops need connecting legs."));
            return errors;
        }

        var expected = new[] { draft.Legs[0].From }.Concat(draft.Legs.Select(leg => leg.To));
        if (!draft.Stops.SequenceEqual(expected))
            errors.Add(new("stops", "stops must match the first departure and each ordered leg destination."));
        return errors;

        void Check(TripPlaceReference reference, string field) {
            if (!SupportedTypes.Contains(reference.Type))
                errors.Add(new(field, "place type must be accommodation, attraction or transport_stop."));
            if (reference.PlaceId == Guid.Empty) errors.Add(new(field, "a nonempty public place identifier is required."));
        }
    }

    /**
     * Stops the whole check for credential rejection or dependency failure, and logs the field that triggered it.
     * Absent references are not stops; they are collected so every missing field is reported.
     *
     * @param result The upstream lookup result.
     * @param field The field path of the reference being read, used in the log line.
     * @return The blocking outcome, or null when the lookup can continue.
     */
    private TripReferenceOutcome? BlockingFor<TValue>(ReferenceResult<TValue> result, string field)
    {
        switch (result.Status)
        {
            case ReferenceStatus.Unauthorized:
                logger.LogWarning("trip check stopped at {Field}: the catalogue rejected the caller's credential.", field);
                return Reject(TripReferenceStatus.Unauthorized, result.Detail);
            case ReferenceStatus.Unavailable:
                logger.LogWarning("trip check failed closed at {Field}: the owning service could not confirm it ({Detail}).", field, result.Detail);
                return Reject(TripReferenceStatus.DependencyUnavailable, result.Detail);
            default:
                return null;
        }
    }

    /**
     * Records a missing or inaccessible reference against its field. The message is the same for absent and
     * private records so the response never reveals which one it was.
     *
     * @param result The upstream lookup result.
     * @param field The field path that names the reference, such as legs[0].from.
     * @param errors The error list to append to.
     */
    private static void Collect<TValue>(ReferenceResult<TValue> result, string field, List<TripError> errors)
    {
        if (result.Status is ReferenceStatus.NotFound or ReferenceStatus.Forbidden)
            errors.Add(new(field, "this reference is absent or not available to you."));
    }

    /**
     * Builds an outcome that carries no trip and no field errors.
     *
     * @param status The blocking category.
     * @param detail Safe diagnostic text.
     * @return The outcome.
     */
    private static TripReferenceOutcome Reject(TripReferenceStatus status, string detail) => new(status, null, [], detail);
}
