using System.Net;
using System.Net.Http.Json;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** Verifies the Users API throttles direct credential traffic before validation or hashing. */
public sealed class CredentialRateLimitTests
{
    [Fact]
    public async Task DirectLoginAndRegistrationShareThePerAddressLimit()
    {
        using var host = new UsersApiFactory();
        using var client = host.Browser();
        for (var attempt = 0; attempt < 120; attempt++)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync("/api/v1/auth/register", new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }
}
