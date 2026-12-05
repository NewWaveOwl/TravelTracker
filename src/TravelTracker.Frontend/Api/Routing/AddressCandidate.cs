using System.Text.Json.Serialization;

namespace TravelTracker.Frontend.Api.Routing;

/** A suggested address at provider coordinates; selecting it does not save a place. */
public sealed record AddressCandidate(string Label, [property: JsonRequired] decimal Lat,
    [property: JsonRequired] decimal Lon, string Source);
