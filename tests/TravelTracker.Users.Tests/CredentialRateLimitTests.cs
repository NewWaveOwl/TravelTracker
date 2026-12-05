using System.Net;
using System.Net.Http.Json;
using TravelTracker.Users.Api.Services;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** Verifies the Users API throttles direct credential traffic before validation or hashing. */
public sealed class CredentialRateLimitTests
{
    [Fact]
    [Trait("Category", "PostgreSQL")]
    public async Task ConcurrentLoginChecksAcrossReplicasAreBoundedBeforeVerification()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var firstHost = new UsersApiFactory { ProfileDatabaseConnection = database.ConnectionString, EnableLocalTokenIssuance = true };
        using var secondHost = new UsersApiFactory { ProfileDatabaseConnection = database.ConnectionString, EnableLocalTokenIssuance = true };
        using var first = firstHost.Browser();
        using var second = secondHost.Browser();
        var allAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = 0;
        firstHost.Credentials.AfterLoginLookup = Hold;
        secondHost.Credentials.AfterLoginLookup = Hold;
        var running = Enumerable.Range(0, LoginThrottle.MaxFailures).Select(attempt => Check(attempt)).ToArray();
        try
        {
            await allAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var rejected = await Task.WhenAll(Enumerable.Range(0, 7).Select(Check)).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(rejected, status => Assert.Equal(HttpStatusCode.TooManyRequests, status));
            Assert.Equal(LoginThrottle.MaxFailures, admitted);
        }
        finally
        {
            release.SetResult();
        }
        Assert.All(await Task.WhenAll(running), status => Assert.Equal(HttpStatusCode.Unauthorized, status));

        async Task Hold(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref admitted) == LoginThrottle.MaxFailures) allAdmitted.SetResult();
            await release.Task.WaitAsync(cancellationToken);
        }

        async Task<HttpStatusCode> Check(int attempt)
        {
            var client = attempt % 2 == 0 ? first : second;
            using var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "same-user", password = "wrong" });
            return response.StatusCode;
        }
    }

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
