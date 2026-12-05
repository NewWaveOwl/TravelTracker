using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using TravelTracker.Attractions.Api;

namespace TravelTracker.Attractions.Api.Tests;

/** Verifies the shared API transport middleware through a production-configured host. */
public sealed class HttpSecurityTests
{
    [Fact]
    public async Task ProductionRedirectsHttpAndPreservesTheRequestPath()
    {
        using var host = ProductionHost();
        using var client = host.CreateClient(new()
        {
            BaseAddress = new("http://api.example.test"),
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/api/v1/attractions?name=sample");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("https://api.example.test/api/v1/attractions?name=sample", response.Headers.Location?.AbsoluteUri);
        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Theory]
    [InlineData("/health", HttpStatusCode.OK)]
    [InlineData("/api/v1/attractions", HttpStatusCode.Unauthorized)]
    public async Task ProductionHttpsSendsSecurityHeadersOnSuccessAndFailure(string path, HttpStatusCode status)
    {
        using var host = ProductionHost();
        using var client = host.CreateClient(new() { BaseAddress = new("https://api.example.test") });

        using var response = await client.GetAsync(path);

        Assert.Equal(status, response.StatusCode);
        Assert.StartsWith("max-age=", Assert.Single(response.Headers.GetValues("Strict-Transport-Security")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Theory]
    [InlineData(false, HttpStatusCode.TemporaryRedirect)]
    [InlineData(true, HttpStatusCode.OK)]
    public async Task ForwardedHttpsBypassesRedirectOnlyWithProxySupportEnabled(bool forwardedHeaders, HttpStatusCode status)
    {
        using var host = ProductionHost(forwardedHeaders);
        using var client = host.CreateClient(new()
        {
            BaseAddress = new("http://api.example.test"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");

        using var response = await client.GetAsync("/health");

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(forwardedHeaders, response.Headers.Contains("Strict-Transport-Security"));
    }

    /**
     * Starts production middleware without opening a database or external API connection.
     * @param forwardedHeaders Enables ASP.NET Core's forwarded-header integration as configured behind Azure ingress.
     * @return A standalone host configured for endpoint and transport tests.
     */
    static WebApplicationFactory<AttractionsProgram> ProductionHost(bool forwardedHeaders = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        return new WebApplicationFactory<AttractionsProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("forwardedHeaders_Enabled", forwardedHeaders.ToString());
            builder.UseSetting("ConnectionStrings:Attractions", "Host=db.example.test;Database=unused;Username=runtime;SSL Mode=VerifyFull");
            builder.UseSetting("Users:InternalBaseUrl", "https://users.example.test");
            builder.UseSetting("Users:ServiceAccessToken", "fixture");
            builder.UseSetting("Authentication:Bearer:PublicKey", publicKey);
            builder.UseSetting("Authentication:Bearer:Issuer", ApiFactory.Issuer);
            builder.UseSetting("Authentication:Bearer:Audience", ApiFactory.Audience);
        });
    }
}
