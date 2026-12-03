using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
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

    HttpClient Client(bool keyConfigured = true) => factory.WithWebHostBuilder(builder =>
    {
        if (keyConfigured)
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Authentication:Issuer:PrivateKey"] = key.ExportPkcs8PrivateKeyPem() }));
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
        using var client = Client();
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = "scoped", password = "correct horse" });
        store.SetRole("scoped", role);

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "scoped", password = "correct horse" });

        var scopes = new JsonWebTokenHandler().ReadJsonWebToken((await Body(login)).GetProperty("accessToken").GetString()).GetClaim("scope").Value.Split(' ');
        Assert.Equal(expected, scopes.Contains("users.admin"));
        Assert.Contains("users.write", scopes);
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
