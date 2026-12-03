using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TravelTracker.Attractions.Api.Tests;

/**
 * Implements only the documented Users consumer boundary inside an isolated HTTP test.
 * @param unavailable Whether the dependency fails.
 */
internal sealed class UsersBackchannelHandler(bool unavailable) : HttpMessageHandler
{
    private readonly ConcurrentDictionary<Guid, string> subjects = new();
    internal int Calls { get; private set; }
    internal string? ForcedStatus { get; set; }
    internal HttpStatusCode? ForcedResponseCode { get; set; }
    internal bool InvalidCharset { get; init; }

    /**
     * Returns live standing determined by the validated test subject.
     * @param request The service-authenticated lookup request.
     * @param cancellationToken Cancels lookup.
     * @return A current Users response, or simulated unavailability.
     */
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (ForcedResponseCode is { } statusCode) return new(statusCode);
        if (unavailable) return new(HttpStatusCode.ServiceUnavailable);
        if (request.Headers.Authorization?.Parameter != "test-service-token")
            return new(HttpStatusCode.Unauthorized);
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/internal/users/identity")
        {
            var identity = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var resolvedId = Guid.NewGuid();
            subjects[resolvedId] = identity.GetProperty("subject").GetString()!;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { userId = resolvedId }) };
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (request.Method != HttpMethod.Get || segments is not ["internal", "users", var id, "access"] ||
            !Guid.TryParse(id, out var userId) || !subjects.TryRemove(userId, out var subject))
            return new(HttpStatusCode.NotFound);
        var status = ForcedStatus ?? (subject is "banned" or "deactivated" ? subject : "active");
        var role = subject is "test-traveller" or "admin" ? "administrator" : "traveller";
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { userId, status, role }) };
        if (InvalidCharset) response.Content.Headers.ContentType!.CharSet = "unregistered-test-charset";
        return response;
    }
}
