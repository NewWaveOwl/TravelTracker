#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ../deploy/azure/ServiceSession.cs

using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// deterministic checks of the deployment's service-token boundary; no Azure or Supabase calls.
const string origin = "https://project.supabase.test";
const string subject = "971b6b85-3393-4af0-a9af-bee91b8c0b5f";
string[] valid = ["rsa-valid", "ec-valid"];
string[] scenarios =
[
    "rsa-valid", "ec-valid", "bad-signature", "wrong-issuer", "wrong-audience", "expired", "future-nbf", "wrong-scope", "extra-scope",
    "anonymous", "wrong-role", "invalid-subject", "unconfirmed", "identity-mismatch", "provider-failure"
];

using var rsa = RSA.Create(2048);
using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
var passed = 0;
var failed = 0;
foreach (var scenario in scenarios)
{
    var claims = new Dictionary<string, object>
    {
        ["iss"] = $"{origin}/auth/v1", ["aud"] = "authenticated", ["exp"] = now + 3600, ["sub"] = subject,
        ["role"] = "authenticated", ["scope"] = "users.access", ["is_anonymous"] = false
    };
    switch (scenario)
    {
        case "wrong-issuer": claims["iss"] = "https://other.supabase.test/auth/v1"; break;
        case "wrong-audience": claims["aud"] = "other"; break;
        case "expired": claims["exp"] = now - 60; break;
        case "future-nbf": claims["nbf"] = now + 3600; break;
        case "wrong-scope": claims["scope"] = "users.write"; break;
        case "extra-scope": claims["scope"] = "users.access users.admin"; break;
        case "anonymous": claims["is_anonymous"] = true; break;
        case "wrong-role": claims["role"] = "anon"; break;
        case "invalid-subject": claims["sub"] = "not-an-id"; break;
    }

    var algorithm = scenario == "ec-valid" ? "ES256" : "RS256";
    var signing = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = algorithm, kid = "fixture-key" })) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(claims));
    var input = Encoding.ASCII.GetBytes(signing);
    byte[] signature;
    object jwk;
    if (algorithm == "RS256")
    {
        var publicKey = rsa.ExportParameters(false);
        signature = rsa.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        jwk = new { kid = "fixture-key", alg = "RS256", kty = "RSA", use = "sig", n = Encode(publicKey.Modulus!), e = Encode(publicKey.Exponent!) };
    }
    else
    {
        var publicKey = ec.ExportParameters(false);
        signature = ec.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        jwk = new { kid = "fixture-key", alg = "ES256", kty = "EC", use = "sig", crv = "P-256", x = Encode(publicKey.Q.X!), y = Encode(publicKey.Q.Y!) };
    }
    if (scenario == "bad-signature")
        signature[0] ^= 1;
    var fixtureToken = signing + "." + Encode(signature);

    using var http = new HttpClient(new FixtureHandler(scenario, fixtureToken, jwk, scenario == "identity-mismatch" ? "a5ec73c5-bebd-4d15-a837-2f117e090b93" : subject));
    var expected = valid.Contains(scenario);
    var accepted = false;
    string? failure = null;
    try
    {
        var session = await ServiceSessionVerifier.SignInAsync(http, origin, "sb_publishable_fixture", "service@example.test", _ => "fixture-password");
        if (session.Token != fixtureToken || session.Subject != subject)
            throw new InvalidOperationException("Wrong returned session.");
        accepted = true;
    }
    catch (Exception exception)
    {
        failure = exception.Message;
    }

    if (accepted == expected)
    {
        Console.WriteLine($"PASS {scenario}");
        passed++;
    }
    else
    {
        Console.Error.WriteLine($"FAIL {scenario}: unexpected acceptance result{(failure is null ? "" : $" ({failure})")}");
        failed++;
    }
}
Console.WriteLine($"{passed} passed, {failed} failed.");
if (failed != 0)
    return 1;

var tempState = Path.Combine(Path.GetTempPath(), $"tt-deploy-state-{Guid.NewGuid():N}.json");
try
{
    await File.WriteAllTextAsync(tempState, """{"deploymentMode":"aspire","updatedAt":"2026-12-03T00:00:00Z"}""");
    var start = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = Directory.GetCurrentDirectory(),
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    foreach (var argument in new[] { "run", "--file", "deploy/azure/DeployDemo.cs", "--", "--refresh-only", "--routing-url", "https://routing.example.test" })
        start.ArgumentList.Add(argument);
    start.Environment["TRAVELTRACKER_DEPLOY_STATE"] = tempState;
    using var process = Process.Start(start)!;
    var stderr = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 1 || !stderr.Contains("managed by Aspire; rotate credentials with --aspire-deploy", StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"FAIL aspire-state-guard: exit={process.ExitCode}, stderr={stderr}");
        return 1;
    }
    Console.WriteLine("PASS aspire-state-guard");
}
finally
{
    if (File.Exists(tempState))
        File.Delete(tempState);
}
return 0;

static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

/** Plays the Supabase endpoints with fixed answers for one scenario. */
sealed class FixtureHandler(string scenario, string token, object jwk, string identityId) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (scenario == "provider-failure")
            throw new HttpRequestException("fixture provider down");
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/token"))
            return Json(new { access_token = token });
        if (path.EndsWith("/jwks.json"))
            return Json(new { keys = new[] { jwk } });
        if (path.EndsWith("/user"))
        {
            if (request.Headers.Authorization?.ToString() != $"Bearer {token}")
                throw new InvalidOperationException("Missing bearer token.");
            return Json(new { id = identityId, email_confirmed_at = scenario == "unconfirmed" ? null : "2026-01-01T00:00:00Z" });
        }
        throw new InvalidOperationException("Unexpected provider endpoint.");
    }

    static Task<HttpResponseMessage> Json(object body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
}
