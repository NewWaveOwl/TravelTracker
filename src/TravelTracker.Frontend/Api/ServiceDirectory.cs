using System.Text.RegularExpressions;

namespace TravelTracker.Frontend.Api;

/**
 * Builds server-side request URLs for the frontend's API clients.
 *
 * @param urls Service names mapped to their base URLs for protected requests.
 * @param useServiceDiscovery Whether anonymous calls use Aspire's ordered HTTPS/HTTP discovery.
 */
public sealed partial class ServiceDirectory(IReadOnlyDictionary<string, string> urls, bool useServiceDiscovery = false)
{
    private static readonly string[] CoreServices = ["Accommodations", "Attractions", "Settings", "Transport", "Trips", "Users"];

    /**
     * Reads standalone addresses or constructs the six logical service origins for Aspire.
     * @param configuration Application settings, including the optional external routing endpoint.
     * @param production Whether to require every origin and strict HTTPS.
     * @return A validated directory for the current deployment.
     */
    public static ServiceDirectory FromConfiguration(IConfiguration configuration, bool production)
    {
        var discover = configuration.GetValue<bool>("TravelTracker:UseServiceDiscovery");
        Dictionary<string, string> origins;
        if (discover)
        {
            // Aspire writes nested endpoint data under services. The old flat Services keys can
            // coexist in the case-insensitive configuration tree and must not override discovery.
            origins = CoreServices.ToDictionary(name => name, name => $"https://{name.ToLowerInvariant()}");
            if (!string.IsNullOrWhiteSpace(configuration["Services:Routing"]))
                origins.Add("Routing", configuration["Services:Routing"]!);
        }
        else
        {
            origins = configuration.GetSection("Services").Get<Dictionary<string, string>>()
                ?? throw new InvalidOperationException("The Services configuration section is missing.");
            if (origins.Count == 0)
                throw new InvalidOperationException("The Services configuration section lists no services.");
        }
        Validate(origins, production);
        return new(origins, discover);
    }

    /**
     * Refuses credential-bearing service URLs and requires all HTTPS destinations in Production.
     * @param services The configured service origins.
     * @param production Whether Production settings are required.
     */
    public static void Validate(IReadOnlyDictionary<string, string> services, bool production)
    {
        if (services.Keys.Any(service => !CoreServices.Contains(service, StringComparer.Ordinal) && service != "Routing"))
            throw new InvalidOperationException("Services contains an unsupported service name.");
        foreach (var service in CoreServices.Concat(services.ContainsKey("Routing") ? ["Routing"] : Array.Empty<string>()))
        {
            if (!services.TryGetValue(service, out var address))
            {
                if (production) throw new InvalidOperationException($"Services:{service} is required in Production.");
                continue;
            }
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                (uri.Scheme != Uri.UriSchemeHttps && (production || uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)))
                throw new InvalidOperationException($"Services:{service} must be a credential-free HTTPS URL (loopback HTTP is allowed outside Production).");
        }
    }

    /** @return The configured service names. */
    public IEnumerable<string> Names => urls.Keys;

    /**
     * Builds the public URL for a path on a service.
     *
     * @param service The configured service name.
     * @param path The path below the service root, such as /health.
     * @return The absolute URL to request.
     */
    public string UrlFor(string service, string path)
    {
        var origin = useServiceDiscovery && CoreServices.Contains(service, StringComparer.Ordinal)
            ? $"https+http://{service.ToLowerInvariant()}"
            : urls[service];
        return $"{origin.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    /**
     * Builds the URL for a request that carries an access token, refusing anything that could leak it.
     *
     * @param service The configured service name.
     * @param path A relative versioned API path such as /api/v1/transport-modes/{id}.
     * @return The absolute URL; throws a categorized ApiError for a bad path or an insecure service URL.
     */
    public string ProtectedUrlFor(string service, string path)
    {
        var parts = path.Split('?', 2);
        if (!(service == "Routing" ? RoutingPath().IsMatch(parts[0]) : ProtectedPath().IsMatch(parts[0])) ||
            (parts.Length == 2 && !AllowedQuery(service, parts[0], parts[1])))
            throw new ApiError(FailureKind.Unexpected, "Unsupported API path.");
        if (!urls.TryGetValue(service, out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var baseUri))
            throw new ApiError(FailureKind.Unexpected, "Invalid service configuration.");
        if (baseUri.UserInfo.Length > 0 || baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0)
            throw new ApiError(FailureKind.Unexpected, "Invalid service configuration.");
        if (baseUri.Scheme != Uri.UriSchemeHttps && !(baseUri.Scheme == Uri.UriSchemeHttp && baseUri.IsLoopback))
            throw new ApiError(FailureKind.Unexpected, "The API requires HTTPS.");
        // Credentials use only the HTTPS discovery endpoint, even when anonymous probes allow HTTP.
        return $"{url.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    [GeneratedRegex("^/api/v1/[a-z0-9/-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ProtectedPath();

    [GeneratedRegex("^/v1/(?:places/(?:search|reverse)|routes/(?:plan|capabilities))$")]
    private static partial Regex RoutingPath();

    [GeneratedRegex("^name=(?:[a-zA-Z0-9._~-]|%[0-9a-fA-F]{2})*$")]
    private static partial Regex NameQuery();

    static bool AllowedQuery(string service, string path, string query) =>
        (((service == "Attractions" && path == "/api/v1/attractions") || (service == "Accommodations" && path == "/api/v1/accommodations")) && NameQuery().IsMatch(query)) ||
        (service == "Transport" && ((path == "/api/v1/transport-modes" && TransportQuery().IsMatch(query)) || (path == "/api/v1/route-points" && PointQuery().IsMatch(query)))) ||
        (service == "Routing" && ((path == "/v1/places/search" && AddressQuery().IsMatch(query)) ||
            (path == "/v1/places/reverse" && CoordinateQuery().IsMatch(query))));

    [GeneratedRegex("^q=(?:[a-zA-Z0-9._~-]|%[0-9a-fA-F]{2})+$")]
    private static partial Regex AddressQuery();

    [GeneratedRegex("^lat=-?[0-9]+(?:\\.[0-9]+)?&lon=-?[0-9]+(?:\\.[0-9]+)?$")]
    private static partial Regex CoordinateQuery();

    [GeneratedRegex("^name=(?:[a-zA-Z0-9._~-]|%[0-9a-fA-F]{2})*&code=(?:car|bus|train|pedestrian|bike|plane)?$")]
    private static partial Regex TransportQuery();

    [GeneratedRegex("^name=(?:[a-zA-Z0-9._~-]|%[0-9a-fA-F]{2})*&type=(?:accommodation|attraction|transport_stop)?$")]
    private static partial Regex PointQuery();
}
