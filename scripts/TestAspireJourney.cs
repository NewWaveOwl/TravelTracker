#:property PublishAot=false

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// runs against the local AppHost started by `aspire run`. --restart also verifies the data volume.
// usage, from the repository root: dotnet run --file scripts/TestAspireJourney.cs [-- --restart]
bool restart = args.Contains("--restart");
// run from the repository root
string appHostProject = Path.GetFullPath("src/TravelTracker.AppHost/TravelTracker.AppHost.csproj");
if (!File.Exists(appHostProject)) {
    Console.Error.WriteLine("Run the journey check from the TravelTracker repository root.");
    return 2;
}

string fixture = Guid.NewGuid().ToString("N")[..12];
string username = $"aspire{fixture}";
string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
string tripName = $"Aspire journey {fixture}";
string placeName = $"Aspire attraction {fixture}";
Dictionary<string, string> origins = [];
Guid tripId = Guid.Empty;
string traceId = "";

using HttpClientHandler handler = new() { AllowAutoRedirect = false };
using HttpClient client = new(handler);

try {
    origins = GetLocalOrigins();
    (await Send("trips", "/api/v1/trips", HttpMethod.Get, HttpStatusCode.Unauthorized)).Dispose();
    await SubmitAuthForm("register");
    await SubmitAuthForm("login");
    string token = (await SendJson("users", "/api/v1/auth/login", new { username, password }, null, HttpStatusCode.OK))["accessToken"]!.GetValue<string>();
    JsonNode place = await SendJson("attractions", "/api/v1/attractions",
        new { name = placeName, lat = 45.5, lon = -73.5, estimatedVisitMinutes = 30 }, token, HttpStatusCode.Created);
    string start = DateTimeOffset.UtcNow.Date.AddDays(1).ToString("yyyy-MM-dd");
    JsonNode trip = await SendJson("trips", "/api/v1/trips", new {
        name = tripName, timeZone = "UTC", start = $"{start}T08:00:00Z", end = $"{start}T12:00:00Z",
        isRoundTrip = false, legs = Array.Empty<object>(),
        stops = new[] { new { type = "attraction", placeId = place["attractionId"]!.GetValue<string>() } }
    }, token, HttpStatusCode.Created);
    tripId = Guid.Parse(trip["tripId"]!.GetValue<string>());
    traceId = Guid.NewGuid().ToString("N");
    await ReadSavedTrip();
    Console.WriteLine("Anonymous Trips denial, frontend registration, catalogue-backed trip creation, History and itinerary passed.");

    await ConfirmItineraryTrace();

    if (restart) {
        RunAspire(["stop", "--apphost", appHostProject, "--non-interactive"], "Local AppHost stop failed.");
        RunAspire(["run", "--detach", "--apphost", appHostProject, "--non-interactive"], "Local AppHost restart failed.");
        RunAspire(["wait", "frontend", "--status", "healthy", "--timeout", "240", "--apphost", appHostProject, "--non-interactive"], "Frontend did not regain readiness.");
        origins = GetLocalOrigins();
        await SubmitAuthForm("login");
        traceId = Guid.NewGuid().ToString("N");
        await ReadSavedTrip();
        await ConfirmItineraryTrace();
        Console.WriteLine("Full AppHost restart, fresh frontend login and persisted itinerary passed.");
    }
    return 0;
} catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or JsonException) {
    Console.Error.WriteLine(exception.Message);
    return 1;
}

// runs the aspire cli, returning its output; a non-zero exit throws with the given message
string RunAspire(string[] arguments, string failure){
    ProcessStartInfo start = new("aspire") { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string argument in arguments) {
        start.ArgumentList.Add(argument);
    }
    using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the aspire CLI.");
    Task<string> errorOutput = process.StandardError.ReadToEndAsync();
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) {
        throw new InvalidOperationException($"{failure} {errorOutput.Result}".Trim());
    }
    return output;
}

Dictionary<string, string> GetLocalOrigins(){
    JsonNode description = JsonNode.Parse(RunAspire(["describe", "--apphost", appHostProject, "--format", "Json", "--non-interactive"],
        "Start the local AppHost with aspire run first.")) ?? throw new InvalidOperationException("aspire describe returned nothing.");
    Dictionary<string, string> found = [];
    foreach (string name in new[] { "frontend", "users", "trips", "attractions" }) {
        JsonNode? resource = description["resources"]?.AsArray().FirstOrDefault(candidate => candidate?["displayName"]?.GetValue<string>() == name);
        string? url = resource?["urls"]?.AsArray().FirstOrDefault(candidate => candidate?["name"]?.GetValue<string>() == "https")?["url"]?.GetValue<string>();
        Uri? uri = url is null ? null : new Uri(url);
        if (uri is null || !uri.IsLoopback || uri.Scheme != "https" || resource?["healthStatus"]?.GetValue<string>() != "Healthy") {
            throw new InvalidOperationException($"A healthy local HTTPS endpoint is required for {name}.");
        }
        found[name] = uri.GetLeftPart(UriPartial.Authority);
    }
    return found;
}

async Task<HttpResponseMessage> Send(string resource, string path, HttpMethod method, HttpStatusCode expected,
    HttpContent? content = null, string? token = null, string? trace = null){
    using HttpRequestMessage request = new(method, origins[resource] + path) { Content = content };
    if (token is not null) {
        request.Headers.Authorization = new("Bearer", token);
    }
    if (trace is not null) {
        request.Headers.Add("traceparent", $"00-{trace}-1234567890abcdef-01");
    }
    HttpResponseMessage response = await client.SendAsync(request);
    if (response.StatusCode != expected) {
        HttpStatusCode actual = response.StatusCode;
        response.Dispose();
        throw new InvalidOperationException($"{resource} {method} expected HTTP {(int)expected} and received {(int)actual}.");
    }
    return response;
}

async Task<JsonNode> SendJson(string resource, string path, object body, string? token, HttpStatusCode expected){
    using StringContent content = new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    using HttpResponseMessage response = await Send(resource, path, HttpMethod.Post, expected, content, token);
    return JsonNode.Parse(await response.Content.ReadAsStringAsync()) ?? throw new InvalidOperationException($"{resource} returned an empty body.");
}

async Task SubmitAuthForm(string action){
    Dictionary<string, string> fields = [];
    using (HttpResponseMessage page = await Send("frontend", "/sign-in", HttpMethod.Get, HttpStatusCode.OK)) {
        string html = await page.Content.ReadAsStringAsync();
        Match match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        if (!match.Success) {
            throw new InvalidOperationException("Sign-in form omitted its antiforgery token.");
        }
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value);
        fields["username"] = username;
        fields["password"] = password;
        if (action == "register") {
            fields["passwordConfirmation"] = password;
        }
    }
    using FormUrlEncodedContent form = new(fields);
    using HttpResponseMessage result = await Send("frontend", $"/auth/{action}", HttpMethod.Post, HttpStatusCode.Found, form);
    string expectedLocation = action == "register" ? "/sign-in?message=registration" : "/account";
    if (result.Headers.Location?.OriginalString != expectedLocation) {
        throw new InvalidOperationException($"Frontend {action} did not redirect to {expectedLocation}.");
    }
}

async Task ReadSavedTrip(){
    using (HttpResponseMessage history = await Send("frontend", "/history", HttpMethod.Get, HttpStatusCode.OK)) {
        if (!(await history.Content.ReadAsStringAsync()).Contains(tripName)) {
            throw new InvalidOperationException("Saved trip missing from frontend History.");
        }
    }
    using HttpResponseMessage detail = await Send("frontend", $"/trips/{tripId}", HttpMethod.Get, HttpStatusCode.OK, trace: traceId);
    string html = await detail.Content.ReadAsStringAsync();
    if (!html.Contains(tripName) || !html.Contains(placeName)) {
        throw new InvalidOperationException("Frontend itinerary omitted the saved trip or attraction.");
    }
}

async Task ConfirmItineraryTrace(){
    for (int attempt = 0; attempt < 15; attempt++) {
        JsonNode? spans = null;
        try {
            spans = JsonNode.Parse(RunAspire(["otel", "spans", "--trace-id", traceId, "--apphost", appHostProject, "--format", "Json", "--non-interactive"], "aspire otel spans failed."));
        } catch (InvalidOperationException exception) {
            // spans can lag the request, so keep polling but surface why each attempt failed
            Console.Error.WriteLine($"Trace attempt {attempt + 1} of 15: {exception.Message}");
        }
        HashSet<string> sources = (spans?.AsArray() ?? [])
            .Where(span => span?["kind"]?.GetValue<string>() == "Server")
            .Select(span => (span?["source"]?.GetValue<string>() ?? "").Split('-', 2)[0])
            .ToHashSet();
        if (sources.Contains("frontend") && sources.Contains("trips") && sources.Contains("users")) {
            Console.WriteLine("Dashboard trace contains frontend, Trips and Users server spans for the same itinerary request.");
            return;
        }
        await Task.Delay(1000);
    }
    throw new InvalidOperationException("The dashboard did not record the expected frontend, Trips and Users trace.");
}
