using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// shared by DeployDemo.cs and scripts/TestAzureDeployment.cs through #:include.

/**
 * A verified Supabase service session.
 * @param Token The service access token.
 * @param Password The service account password that signed in successfully.
 * @param Subject The verified token subject.
 * @param Expires When the token expires.
 */
sealed record ServiceSessionResult(string Token, string Password, string Subject, DateTimeOffset Expires);

/** Signs in the Supabase service account and verifies the resulting JWT before the deployment trusts it. */
static class ServiceSessionVerifier
{
    /**
     * Signs in, then checks signature, identity, permissions, issuer, audience, lifetime and the live user.
     * @param http Client used for every Supabase call; redirects must be disabled by the caller.
     * @param supabaseUrl Trusted HTTPS project origin.
     * @param publishableKey Publishable or legacy anon key, never a secret key.
     * @param serviceEmail Dedicated service account email.
     * @param readPassword Prompts privately for the service password.
     * @return The verified session.
     */
    public static async Task<ServiceSessionResult> SignInAsync(HttpClient http, string supabaseUrl, string publishableKey, string serviceEmail, Func<string, string> readPassword)
    {
        var origin = new Uri(supabaseUrl).GetLeftPart(UriPartial.Authority);
        if (origin != supabaseUrl.TrimEnd('/') || !origin.StartsWith("https://", StringComparison.Ordinal))
            throw new InvalidOperationException("The Supabase URL must be a trusted HTTPS origin.");
        if (!publishableKey.StartsWith("sb_publishable_", StringComparison.Ordinal) && !publishableKey.StartsWith("eyJ", StringComparison.Ordinal))
            throw new InvalidOperationException("A publishable or legacy anon key is required, never a secret key.");
        if (publishableKey.StartsWith("eyJ", StringComparison.Ordinal))
        {
            using var keyClaims = JsonDocument.Parse(DecodePart(publishableKey.Split('.')[1]));
            if (Text(keyClaims.RootElement, "role") != "anon")
                throw new InvalidOperationException("Only a legacy anon key is allowed.");
        }

        var password = readPassword("Supabase dedicated Auth SERVICE ACCOUNT password (not database password)");
        string accessToken;
        JsonElement signingKeys;
        try
        {
            using var signIn = new HttpRequestMessage(HttpMethod.Post, $"{origin}/auth/v1/token?grant_type=password")
            {
                Content = JsonContent.Create(new { email = serviceEmail, password })
            };
            signIn.Headers.Add("apikey", publishableKey);
            using var signInResponse = await http.SendAsync(signIn);
            signInResponse.EnsureSuccessStatusCode();
            accessToken = Text(await ReadJson(signInResponse), "access_token") ?? "";
            using var keysRequest = new HttpRequestMessage(HttpMethod.Get, $"{origin}/auth/v1/.well-known/jwks.json");
            keysRequest.Headers.Add("apikey", publishableKey);
            using var keysResponse = await http.SendAsync(keysRequest);
            keysResponse.EnsureSuccessStatusCode();
            signingKeys = await ReadJson(keysResponse);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            // never include the provider response body; the status code alone is safe to show.
            throw new InvalidOperationException($"Supabase service sign-in or signing-key retrieval failed{StatusOf(exception)}. No provider response body is logged.");
        }

        var parts = accessToken.Split('.');
        if (parts.Length != 3)
            throw new InvalidOperationException("Service sign-in did not return a JWT.");
        using var headerDocument = JsonDocument.Parse(DecodePart(parts[0]));
        using var claimsDocument = JsonDocument.Parse(DecodePart(parts[1]));
        var header = headerDocument.RootElement;
        var claims = claimsDocument.RootElement;
        var algorithm = Text(header, "alg");
        var matching = signingKeys.TryGetProperty("keys", out var keyList) && keyList.ValueKind == JsonValueKind.Array
            ? keyList.EnumerateArray().Where(key => Text(key, "kid") is { } kid && kid == Text(header, "kid")).ToArray()
            : [];
        if (matching.Length != 1 || algorithm is not ("ES256" or "RS256"))
            throw new InvalidOperationException("Service JWT must use one matching asymmetric signing key.");
        var jwk = matching[0];
        if ((jwk.TryGetProperty("alg", out _) && Text(jwk, "alg") != algorithm) || (jwk.TryGetProperty("use", out _) && Text(jwk, "use") != "sig"))
            throw new InvalidOperationException("Signing-key purpose or algorithm mismatch.");

        var data = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        var signature = DecodePart(parts[2]);
        var valid = false;
        if (algorithm == "RS256" && Text(jwk, "kty") == "RSA")
        {
            using var verifier = RSA.Create();
            verifier.ImportParameters(new RSAParameters { Modulus = DecodeKey(jwk, "n"), Exponent = DecodeKey(jwk, "e") });
            valid = verifier.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        else if (algorithm == "ES256" && Text(jwk, "kty") == "EC" && Text(jwk, "crv") == "P-256")
        {
            using var verifier = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = DecodeKey(jwk, "x"), Y = DecodeKey(jwk, "y") }
            });
            valid = verifier.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var subject = Text(claims, "sub") ?? "";
        var expires = claims.TryGetProperty("exp", out var expiry) && expiry.ValueKind == JsonValueKind.Number ? expiry.GetInt64() : 0;
        var audienceOk = claims.TryGetProperty("aud", out var audience) && (audience.ValueKind == JsonValueKind.Array
            ? audience.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "authenticated")
            : audience.ValueKind == JsonValueKind.String && audience.GetString() == "authenticated");
        var notBeforeOk = !claims.TryGetProperty("nbf", out var notBefore) || (notBefore.ValueKind == JsonValueKind.Number && notBefore.GetInt64() <= now);
        var anonymous = claims.TryGetProperty("is_anonymous", out var anonymousClaim) && anonymousClaim.ValueKind != JsonValueKind.False;
        if (!valid || Text(claims, "iss") != $"{origin}/auth/v1" || !audienceOk || Text(claims, "role") != "authenticated"
            || Text(claims, "scope") != "users.access" || !Guid.TryParse(subject, out var subjectGuid) || subjectGuid == Guid.Empty
            || expires <= now + 600 || !notBeforeOk || anonymous)
            throw new InvalidOperationException("Service JWT signature, identity, permissions, issuer, audience or lifetime is invalid.");

        JsonElement identity;
        try
        {
            using var identityRequest = new HttpRequestMessage(HttpMethod.Get, $"{origin}/auth/v1/user");
            identityRequest.Headers.Add("apikey", publishableKey);
            identityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var identityResponse = await http.SendAsync(identityRequest);
            identityResponse.EnsureSuccessStatusCode();
            identity = await ReadJson(identityResponse);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new InvalidOperationException($"Supabase could not verify the service session{StatusOf(exception)}.");
        }
        if (Text(identity, "id") != subject || string.IsNullOrEmpty(Text(identity, "email_confirmed_at")))
            throw new InvalidOperationException("The service user must be confirmed and match the verified JWT.");
        return new ServiceSessionResult(accessToken, password, subject, DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    // clones so the element outlives the response and its document.
    static async Task<JsonElement> ReadJson(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();

    static string StatusOf(Exception exception) => exception is HttpRequestException { StatusCode: { } code } ? $" (HTTP {(int)code})" : "";

    static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static byte[] DecodePart(string part) => Base64Url.DecodeFromChars(part.TrimEnd('='));

    static byte[] DecodeKey(JsonElement key, string name) => DecodePart(Text(key, name) ?? throw new InvalidOperationException($"Signing key is missing {name}."));
}
