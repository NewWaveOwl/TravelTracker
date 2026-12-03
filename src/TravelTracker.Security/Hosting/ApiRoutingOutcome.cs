using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace TravelTracker.Security.Hosting;

/** Identifies requests ASP.NET Core routing will reject without invoking an application endpoint. */
public static class ApiRoutingOutcome
{
    /**
     * Recognizes unmatched requests and the synthetic endpoint created by HttpMethodMatcherPolicy.
     * @param endpoint The endpoint selected by routing, if any.
     * @return Whether routing can return its own 404 or 405 response.
     */
    public static bool IsRejection(Endpoint? endpoint) => endpoint is
        null or ({ DisplayName: "405 HTTP Method Not Supported", Metadata.Count: 0 } and not RouteEndpoint);
}
