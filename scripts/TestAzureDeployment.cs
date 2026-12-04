#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ../deploy/azure/ServiceSession.cs
#:include ../deploy/azure/AzureDeploymentMode.cs
#:include ../deploy/azure/ReleaseMigrations.cs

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

if (AzureDeploymentMode.AllowsLegacyDeployment("aspire") || AzureDeploymentMode.AllowsLegacyDeployment("unknown") ||
    !AzureDeploymentMode.AllowsLegacyDeployment(null) || !AzureDeploymentMode.AllowsLegacyDeployment("legacy"))
    throw new InvalidOperationException("The Azure cutover marker must block legacy deployment and refresh.");

var repositories = new Dictionary<string, string>
{
    ["traveltracker-users"] = "fixture.azurecr.io/traveltracker-users:",
    ["traveltracker-frontend"] = "fixture.azurecr.io/traveltracker-frontend:"
};
var users = new { name = "traveltracker-users", state = "Succeeded", latest = "users--002", ready = "users--002",
    mode = "Single", images = new[] { repositories["traveltracker-users"] + "new-live-tag" }, probes = new[] { "/health" } };
var frontend = users with { name = "traveltracker-frontend", latest = "frontend--002", ready = "frontend--002",
    images = [repositories["traveltracker-frontend"] + "new-live-tag"], probes = ["/"] };
var legacy = AzureDeploymentMode.ReadLegacyRevisions(Inventory(users, frontend), repositories);
if (legacy is null || legacy.Count != 2 || legacy[users.name] != users.latest || legacy[frontend.name] != frontend.latest)
    throw new InvalidOperationException("Azure legacy refresh must use the live ready revisions.");

foreach (var (name, inventory) in new[]
{
    ("mixed Aspire template", Inventory(users, frontend with { probes = ["/ready"] })),
    ("Aspire image before readiness", Inventory(users with { images = ["fixture.azurecr.io/users:new"] }, frontend)),
    ("partially provisioned group", Inventory(users)),
    ("revision in progress", Inventory(users with { ready = "users--001" }, frontend))
})
{
    if (AzureDeploymentMode.ReadLegacyRevisions(inventory, repositories) is not null)
        throw new InvalidOperationException($"Azure legacy refresh accepted {name}.");
    Console.WriteLine($"PASS rejects {name}");
}

var configuredUserApp = JsonSerializer.SerializeToElement(new
{
    provider = new[] { origin },
    subject = new[] { subject },
    secretNames = new[] { "publishable-key", "database", "database-certificate" }
});
string[] usersSecretNames = ["publishable-key", "database", "database-certificate"];
if (!AzureDeploymentMode.MatchesRefreshConfiguration(configuredUserApp, "Users", origin, "", subject, usersSecretNames) ||
    AzureDeploymentMode.MatchesRefreshConfiguration(configuredUserApp, "Users", origin, "", Guid.Empty.ToString(), usersSecretNames) ||
    AzureDeploymentMode.MatchesRefreshConfiguration(configuredUserApp, "Users", "https://other.supabase.test", "", subject, usersSecretNames) ||
    AzureDeploymentMode.MatchesRefreshConfiguration(configuredUserApp, "Users", origin, "", subject, ["publishable-key"]))
    throw new InvalidOperationException("Azure refresh must preserve the live provider, service identity and secret bindings.");
Console.WriteLine("PASS Azure mode and credential binding guards");

var usersMigrations = ReleaseMigrations.Read(Path.Combine("src", "TravelTracker.Users.Data", "Migrations"));
foreach (var id in new[] { "20261119212111_PasswordCredentials", "20261120022021_UsernameAsLogin",
    "20261203090000_SharedLoginThrottle", "20261203172229_PasswordRecoveryCode", "20261203172752_AdministratorOtpReplayGuard" })
{
    if (!usersMigrations.Contains(id))
        throw new InvalidOperationException($"Azure preflight did not inventory {id}.");
}
Console.WriteLine("PASS live legacy revision inventory and security migrations");

var deploy = new ProcessStartInfo("dotnet") { RedirectStandardError = true };
foreach (var argument in new[] { "run", "--file", "deploy/azure/DeployDemo.cs", "--", "--apply-migrations", "--routing-url", "https://routing.example.test" })
    deploy.ArgumentList.Add(argument);
using var deployment = Process.Start(deploy) ?? throw new InvalidOperationException("Could not start the deployment guard test.");
var errorOutput = await deployment.StandardError.ReadToEndAsync();
await deployment.WaitForExitAsync();
if (deployment.ExitCode != 2 || !errorOutput.Contains("preserve Users rollback compatibility", StringComparison.Ordinal))
    throw new InvalidOperationException("Legacy deployment must refuse automatic migrations before connecting to Azure.");
Console.WriteLine("PASS rejects automatic Azure migrations before connecting to Azure");
return 0;

static JsonElement Inventory(params object[] apps) => JsonSerializer.SerializeToElement(new { next = (string?)null, apps });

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
