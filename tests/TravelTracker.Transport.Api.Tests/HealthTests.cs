using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net.Http.Json;
using System.Text.Json;

namespace TravelTracker.Transport.Api.Tests;

/**
 * Verifies the shared API health endpoint through HTTP.
 */
public sealed class HealthTests
{
    /**
     * Checks the shared API health response.
     * @return Completion after checking service identity.
     */
    [Fact]
    public async Task Health_ReturnsServiceIdentity()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var value = await client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("ok", value.GetProperty("status").GetString());
        Assert.Equal("TravelTracker.Transport", value.GetProperty("service").GetString());
        Assert.Equal(0, factory.Users.Calls);
    }

    [Fact]
    public async Task MissingDatabase_FailsReadinessButAllowsAnonymousLiveness()
    {
        using var original = new ApiFactory();
        using var factory = original.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, settings) =>
            settings.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Transport"] = "" })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        using var ready = await client.GetAsync("/ready");
        using var alive = await client.GetAsync("/alive");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        Assert.Equal(0, original.Users.Calls);
    }

    [Fact]
    public async Task Health_RemainsPublicWithMalformedBearerAndSkipsUsersLookup()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", factory.CreateToken(failure: "malformed"));

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, factory.Users.Calls);
    }
}
