using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace TravelTracker.Attractions.Api.Tests;

/** Verifies the real API accepts both local signing keys during a bounded rotation. */
public sealed class SigningKeyRotationTests
{
    [Fact]
    public async Task BothKeysValidateDuringOverlapAndRetiredKeyFailsAfterRemoval()
    {
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nextKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unrelatedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var overlappingHost = new ApiFactory { ValidAlgorithms = ["ES256"], SeedExamples = false };
        using var rotatedHost = new ApiFactory { ValidAlgorithms = ["ES256"], SeedExamples = false };
        using var overlap = overlappingHost.WithWebHostBuilder(builder => ConfigureKeys(builder, oldKey, nextKey));
        using var afterRotation = rotatedHost.WithWebHostBuilder(builder => ConfigureKeys(builder, nextKey, null));
        using var overlappingApi = overlap.CreateClient();
        using var rotatedApi = afterRotation.CreateClient();
        var oldToken = Sign(oldKey);
        var nextToken = Sign(nextKey);

        Assert.Equal(HttpStatusCode.OK, await StatusForAsync(overlappingApi, oldToken));
        Assert.Equal(HttpStatusCode.OK, await StatusForAsync(overlappingApi, nextToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusForAsync(overlappingApi, Sign(unrelatedKey)));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusForAsync(rotatedApi, oldToken));
        Assert.Equal(HttpStatusCode.OK, await StatusForAsync(rotatedApi, nextToken));
    }

    private static void ConfigureKeys(IWebHostBuilder builder, ECDsa primary, ECDsa? secondary) =>
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var keys = new Dictionary<string, string?>
            {
                ["Authentication:Bearer:PublicKey"] = primary.ExportSubjectPublicKeyInfoPem(),
            };
            if (secondary is not null)
                keys["Authentication:Bearer:AdditionalPublicKeys:0"] = secondary.ExportSubjectPublicKeyInfoPem();
            configuration.AddInMemoryCollection(keys);
        });

    private static string Sign(ECDsa key)
    {
        var token = new JwtSecurityToken(ApiFactory.Issuer, ApiFactory.Audience,
            [new Claim("sub", "test-traveller"), new Claim("scope", "catalogue.read")],
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new ECDsaSecurityKey(key), SecurityAlgorithms.EcdsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpStatusCode> StatusForAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/identity");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
