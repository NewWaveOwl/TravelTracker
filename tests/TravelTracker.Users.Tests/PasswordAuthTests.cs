using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TravelTracker.Users.Api.Services;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** Registers, signs in and issues service tokens through the real controller with an in-memory credential store. */
public sealed class PasswordAuthTests : IDisposable
{
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly UsersApiFactory factory = new();
    MemoryCredentialRepository store => factory.Credentials;

    HttpClient Client(bool keyConfigured = true, Guid? administratorId = null) => factory.WithWebHostBuilder(builder =>
    {
        if (keyConfigured)
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?> { ["Authentication:Issuer:PrivateKey"] = key.ExportPkcs8PrivateKeyPem() };
                if (administratorId is { } id)
                    settings[$"Authentication:AdminMfa:Secrets:{id:N}"] = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
                config.AddInMemoryCollection(settings);
            });
        if (administratorId is not null)
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider, TotpTestClock>());
    }).CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    static async Task<JsonElement> Body(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>())!;

    [Fact]
    public async Task RegisterThenLogin_IssuesVerifiableTokenForTheSameAccount()
    {
        using var client = Client();
        var registered = await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "Ada", password = "correct horse" });
        Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "correct horse" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync((await Body(login)).GetProperty("accessToken").GetString(),
            new TokenValidationParameters
            {
                ValidIssuer = UsersApiFactory.Issuer, ValidAudience = UsersApiFactory.Audience,
                IssuerSigningKey = new ECDsaSecurityKey(key), ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            });
        Assert.True(result.IsValid, result.Exception?.Message);
        Assert.Equal(store.For("ada").Account.ProviderIdentity.Subject, result.Claims["sub"]);
        Assert.Contains("trips.write", result.Claims["scope"].ToString());
        Assert.DoesNotContain("correct horse", store.For("ada").PasswordHash);
        Assert.Equal("Ada", store.For("ada").Account.Username);
    }

    [Theory]
    [InlineData(UserRole.User, false)]
    [InlineData(UserRole.Administrator, true)]
    public async Task OnlyAdministratorsReceiveTheUsersAdminScope(UserRole role, bool expected)
    {
        store.Seed("scoped", UsersApiFactory.Issuer, "scoped", PasswordCredentials.Hash("correct horse"));
        store.SetRole("scoped", role);
        using var client = Client(administratorId: store.For("scoped").Account.PublicId);

        using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "scoped", password = "correct horse", authenticatorCode = "287082" });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = new JsonWebTokenHandler().ReadJsonWebToken((await Body(login)).GetProperty("accessToken").GetString());
        var scopes = token.GetClaim("scope").Value.Split(' ');
        Assert.Equal(expected, scopes.Contains("users.admin"));
        Assert.Equal(expected ? "aal2" : "aal1", token.GetClaim("aal").Value);
        Assert.Contains("users.write", scopes);
    }

    [Fact]
    public async Task AdministratorNeedsAnEnrolledFactorAndCannotReplayAnAcceptedCode()
    {
        const string username = "administrator";
        const string password = "correct horse";
        store.Seed(username, UsersApiFactory.Issuer, username, PasswordCredentials.Hash(password));
        store.SetRole(username, UserRole.Administrator);
        using var unconfigured = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await unconfigured.PostAsJsonAsync("/api/v1/auth/login",
            new { username, password, authenticatorCode = "287082" })).StatusCode);

        using var client = Client(administratorId: store.For(username).Account.PublicId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login",
            new { username, password, authenticatorCode = "000000" })).StatusCode);

        // RFC 6238's SHA-1 example at 59 seconds yields 94287082 (287082 for a six-digit authenticator).
        var valid = new { username, password, authenticatorCode = "287082" };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/login", valid)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", valid)).StatusCode);
    }

    private sealed class TotpTestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(59);
    }

    [Theory]
    [InlineData("abcdefghijk", HttpStatusCode.BadRequest)]
    [InlineData("abcdefghijkl", HttpStatusCode.NoContent)]
    public async Task Register_RequiresOnlyAMinimumPasswordLengthOfTwelve(string password, HttpStatusCode expected)
    {
        using var client = Client();
        Assert.Equal(expected, (await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "bob", password })).StatusCode);
    }

    static uint Iterations(string hash) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Convert.FromBase64String(hash).AsSpan(5));

    [Fact]
    public async Task Hashes_UseTheConfiguredIterationCount_AndLoginUpgradesOlderHashes()
    {
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        Assert.Equal(1u << 18, Iterations(store.For("ada").PasswordHash));

        // the framework default is 100,000, which is what hashes made before the count was raised carry
        store.Seed("old", UsersApiFactory.Issuer, "old", new PasswordHasher<object>().HashPassword(new object(), "oldpwd"));
        Assert.Equal(100_000u, Iterations(store.For("old").PasswordHash));
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "old", password = "oldpwd" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(1u << 18, Iterations(store.For("old").PasswordHash));
    }

    [Theory]
    [InlineData("ada", "wrong password")]
    [InlineData("nobody", "correct horse")]
    public async Task Login_RefusesWrongPasswordAndUnknownUsernameIdentically(string username, string password)
    {
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Login_LocksTheUsernameAfterRepeatedFailuresEvenForTheRightPassword()
    {
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "wrong" })).StatusCode);
        var locked = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = " ADA ", password = "correct horse" });
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        // an unknown username locks the same way, so the response never says whether the account exists
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
            await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "nobody", password = "wrong" });
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "nobody", password = "wrong" })).StatusCode);
    }

    [Fact]
    public async Task Login_ASuccessfulSignInClearsEarlierFailures()
    {
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        for (var round = 0; round < 2; round++)
        {
            for (var attempt = 0; attempt < LoginThrottle.MaxFailures - 1; attempt++)
                await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "wrong" });
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "correct horse" })).StatusCode);
        }
    }

    [Fact]
    public async Task Register_ExistingAndNewUsernamesReturnTheSameEmptyResponse()
    {
        using var client = Client();
        var created = await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        var stored = store.For("ada");
        var duplicate = await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ADA", password = "different password" });

        Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);
        Assert.Equal(created.StatusCode, duplicate.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        Assert.True(duplicate.Headers.CacheControl?.NoStore);
        Assert.Empty(await created.Content.ReadAsByteArrayAsync());
        Assert.Empty(await duplicate.Content.ReadAsByteArrayAsync());
        Assert.Equal(stored, store.For("ada"));
    }

    [Fact]
    public async Task Register_RefusesMalformedInput()
    {
        using var client = Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "not a valid name", password = "correct horse" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "bob", password = "short" })).StatusCode);
    }

    [Fact]
    public async Task Login_RefusesAccountsThatAreNotActive()
    {
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "ada", password = "correct horse" });
        store.SetStatus("ada", UserStatus.Banned);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "correct horse" })).StatusCode);
    }

    [Fact]
    public async Task ServiceToken_NeedsTheOperatorCredentialAndGrantsOnlyUsersAccess()
    {
        using var client = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/auth/service-token", null)).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/service-token");
        request.Headers.Add("Authorization", "Bearer " + UsersApiFactory.ServiceToken);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        Assert.Equal("users.access", body.GetProperty("scope").GetString());
        Assert.Equal(3600, body.GetProperty("expiresIn").GetInt32());
    }

    [Fact]
    public async Task WithoutASigningKey_AnswersUnavailableInsteadOfThrowing()
    {
        using var client = Client(keyConfigured: false);
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ada", password = "correct horse" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    public void Dispose()
    {
        factory.Dispose();
        key.Dispose();
    }
}
