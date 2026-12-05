using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TravelTracker.Security.Authentication;
using Swashbuckle.AspNetCore.Swagger;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TravelTracker.Attractions.Api.Tests;

/**
 * Exercises production JWT validation and scope policies with real signed tokens.
 */
public sealed class AuthenticationTests
{
    [Fact]
    public async Task HealthWrongMethodReachesRoutingWithoutABearer()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsync("/health", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Contains("GET", response.Content.Headers.Allow);
    }

    [Theory]
    [InlineData("PublicKey", "")]
    [InlineData("PublicKey", "not a key")]
    [InlineData("Issuer", "")]
    [InlineData("Audience", "")]
    [InlineData("ScopeClaimType", " ")]
    [InlineData("ClockSkewSeconds", "-1")]
    [InlineData("ClockSkewSeconds", "121")]
    [InlineData("ValidAlgorithms:0", "HS256")]
    [InlineData("ValidAlgorithms:0", "none")]
    [InlineData("ValidAlgorithms:0", "")]
    public void Configuration_RejectsMissingOrInsecureSettings(string setting, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Bearer:PublicKey"] = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256).ExportSubjectPublicKeyInfoPem(),
            ["Authentication:Bearer:ValidAlgorithms:0"] = "RS256",
            ["Authentication:Bearer:Issuer"] = ApiFactory.Issuer,
            ["Authentication:Bearer:Audience"] = ApiFactory.Audience,
            ["Authentication:Bearer:ScopeClaimType"] = "scope"
        };
        settings[$"Authentication:Bearer:{setting}"] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiBearerAuthentication(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<BearerSettings>>().Value);
    }

    [Fact]
    public async Task Development_ShippedConfigurationStartsWithPublicHealthAndProtectedCatalogue()
    {
        // no ApiFactory configuration overrides: load the repository's actual Development settings.
        using var factory = new WebApplicationFactory<TravelTracker.Attractions.Api.AttractionsProgram>().WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health");
        using var catalogue = await client.GetAsync("/api/v1/attractions");
        using var swagger = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, catalogue.StatusCode);
        Assert.Equal(HttpStatusCode.OK, swagger.StatusCode);
    }

    [Fact]
    public void Production_MissingProviderConfigurationStillFailsStartup()
    {
        using var factory = new WebApplicationFactory<TravelTracker.Attractions.Api.AttractionsProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Attractions"] = "Host=db.example.test;Database=unused;Username=runtime;SSL Mode=VerifyFull",
                    ["Users:InternalBaseUrl"] = "https://users.example.test",
                    ["Users:ServiceAccessToken"] = "test-fixture-token",
                    ["Authentication:Bearer:PublicKey"] = "",
                    ["Authentication:Bearer:Issuer"] = "",
                    ["Authentication:Bearer:Audience"] = ""
                }));
        });
        Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("fallback", null, false, HttpStatusCode.Unauthorized)]
    [InlineData("fallback", null, true, HttpStatusCode.Forbidden)]
    [InlineData("fallback", "catalogue.write", true, HttpStatusCode.Forbidden)]
    [InlineData("fallback", "catalogue.read", true, HttpStatusCode.Forbidden)]
    [InlineData("default", null, false, HttpStatusCode.Unauthorized)]
    [InlineData("default", null, true, HttpStatusCode.Forbidden)]
    [InlineData("default", "catalogue.write", true, HttpStatusCode.Forbidden)]
    [InlineData("default", "catalogue.read", true, HttpStatusCode.Forbidden)]
    public async Task ImplicitPolicy_RejectsEvenCatalogueReaders(string policy, string? scopes, bool sendToken, HttpStatusCode status)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = sendToken ? new("Bearer", factory.CreateToken(scopes)) : null;
        using var response = await client.GetAsync($"/test/identity/{policy}");
        Assert.Equal(status, response.StatusCode);
    }

    [Theory]
    [InlineData(30, -10, 200)]
    [InlineData(30, -120, 401)]
    [InlineData(0, -10, 401)]
    [InlineData(30, 120, 200)]
    public async Task Lifetime_HonorsConfiguredBoundedTolerance(int skew, int expiryOffset, int status)
    {
        using var factory = new ApiFactory { ClockSkewSeconds = skew };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(lifetimeOffsetSeconds: expiryOffset));
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
    }

    [Theory]
    [InlineData("RS256", "algorithm", HttpStatusCode.Unauthorized)]
    [InlineData("RS512", "algorithm", HttpStatusCode.OK)]
    public async Task Signature_RequiresAnExplicitlyAllowedAlgorithm(string algorithm, string failure, HttpStatusCode status)
    {
        using var factory = new ApiFactory { ValidAlgorithms = [algorithm] };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(failure: failure));
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task Token_IsAcceptedWhenItsIssuerMatchesTheConfiguredIssuer()
    {
        const string expected = "https://tokens.example.test/v2";
        using var factory = new ApiFactory { ExpectedIssuer = expected };
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("fallback")]
    [InlineData("default")]
    public void OpenApi_DescribesImplicitDenial(string policy)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths[$"/test/identity/{policy}"].Operations![HttpMethod.Get];
        Assert.Contains("Access denied until an explicit authorization policy is configured.", operation.Description);
        Assert.True(operation.Responses!.ContainsKey("401"));
        Assert.True(operation.Responses.ContainsKey("403"));
    }

    [Fact]
    public void OpenApi_DescribesProtectedOperationsAndPublicHealth()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        Assert.NotNull(document.Components?.SecuritySchemes);
        Assert.True(document.Components.SecuritySchemes.ContainsKey("Bearer"));
        var protectedPaths = document.Paths.Where(entry => entry.Key.StartsWith("/api/v1/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(protectedPaths);
        foreach (var (path, item) in protectedPaths)
        {
            Assert.NotNull(item.Operations);
            foreach (var (method, operation) in item.Operations)
            {
                Assert.NotNull(operation.Security);
                Assert.Single(operation.Security);
                Assert.NotNull(operation.Responses);
                Assert.True(operation.Responses.ContainsKey("401"), path);
                Assert.True(operation.Responses.ContainsKey("403"), path);
                Assert.Contains(method == HttpMethod.Get ? "catalogue.read" : "catalogue.write", operation.Description);
            }
        }
        var health = document.Paths["/health"].Operations![HttpMethod.Get];
        Assert.True(health.Security is null || health.Security.Count == 0);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("signature")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("unsigned")]
    [InlineData("missing-sub")]
    [InlineData("empty-sub")]
    [InlineData("no-expiry")]
    [InlineData("future")]
    [InlineData("malformed")]
    public async Task InvalidBearer_Returns401(string failure)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var token = failure == "missing" ? null : factory.CreateToken(failure: failure);
        client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
        if (token is not null)
        {
            Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync());
            Assert.DoesNotContain(token, string.Join(" ", response.Headers.WwwAuthenticate));
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden)]
    [InlineData("trips.read", HttpStatusCode.Forbidden)]
    [InlineData("catalogue.write", HttpStatusCode.Forbidden)]
    [InlineData("catalogue.read.extra", HttpStatusCode.Forbidden)]
    [InlineData("CATALOGUE.READ", HttpStatusCode.Forbidden)]
    [InlineData("catalogue.read,catalogue.write", HttpStatusCode.Forbidden)]
    [InlineData("catalogue.read", HttpStatusCode.OK)]
    [InlineData("trips.read catalogue.read catalogue.write", HttpStatusCode.OK)]
    public async Task Read_RequiresExactReadScope(string? scopes, HttpStatusCode status)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(scopes));
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal(status, response.StatusCode);
    }

    [Theory]
    [InlineData("scope", "catalogue.read", 403)]
    [InlineData("scp", "catalogue.read", 200)]
    public async Task Read_UsesOnlyConfiguredScopeClaim(string claimType, string scopes, int status)
    {
        using var factory = new ApiFactory { ScopeClaimType = "scp" };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(scopes, claimType: claimType));
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
    }

    [Fact]
    public async Task Read_AcceptsRepeatedScopeClaims()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            factory.CreateToken("trips.read catalogue.read", failure: "repeated-scopes"));
        using var response = await client.GetAsync("/api/v1/attractions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/v1/attractions", "catalogue.write")]
    [InlineData("GET", "/api/v1/attractions/11111111-1111-1111-1111-111111111111", "catalogue.write")]
    [InlineData("POST", "/api/v1/attractions", "catalogue.read")]
    [InlineData("PATCH", "/api/v1/attractions/11111111-1111-1111-1111-111111111111", "catalogue.read")]
    public async Task ResourceOperation_RejectsOppositePermission(string method, string path, string scopes)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(scopes));
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = JsonContent.Create(new { name = "Must not save" })
        };
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/v1/attractions")]
    [InlineData("GET", "/api/v1/attractions/11111111-1111-1111-1111-111111111111")]
    [InlineData("POST", "/api/v1/attractions")]
    [InlineData("PATCH", "/api/v1/attractions/11111111-1111-1111-1111-111111111111")]
    public async Task ResourceOperation_RejectsAnonymousCaller(string method, string path)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("catalogue.read", 403, 0)]
    [InlineData("catalogue.write", 201, 1)]
    public async Task Create_RequiresWriteScopeAndRejectedWriteDoesNotPersist(string scopes, int status, int expectedRecords)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(scopes));
        using var response = await client.PostAsJsonAsync("/api/v1/attractions",
            new { name = "Permission test", lat = 45m, lon = -73m, estimatedVisitMinutes = 30 });
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken("catalogue.read"));
        var records = await client.GetFromJsonAsync<JsonElement>("/api/v1/attractions?name=Permission%20test");
        Assert.Equal(expectedRecords, records.GetArrayLength());
    }

    [Fact]
    public async Task Identity_ComesFromValidatedSubjectDespiteIdentityHeaderAndQuery()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-User-Id", "someone-else");
        var identity = await client.GetFromJsonAsync<JsonElement>("/test/identity?userId=someone-else");
        Assert.Equal("test-traveller", identity.GetProperty("subject").GetString());
        Assert.Equal(ApiFactory.Issuer, identity.GetProperty("issuer").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Health_RemainsPublicWithMissingOrInvalidToken(bool invalidToken)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = invalidToken ? new("Bearer", "invalid") : null;
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
