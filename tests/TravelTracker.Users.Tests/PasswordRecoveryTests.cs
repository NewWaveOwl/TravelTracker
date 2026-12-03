using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TravelTracker.Users.Api.Services;
using TravelTracker.Users.Domain.Models;
using TravelTracker.Users.Tests.Support;

namespace TravelTracker.Users.Tests;

/** Verifies owner-only recovery setup and a one-use reset through the real HTTP routes. */
public sealed class PasswordRecoveryTests
{
    const string GeneratePath = "/api/v1/users/me/recovery-code";
    const string ResetPath = "/api/v1/auth/reset-password";
    const string Username = "original-traveller";
    const string Subject = "original-subject";
    const string Password = "correct horse";
    const string NewPassword = "battery staple";

    static UsersApiFactory Seeded()
    {
        var app = new UsersApiFactory { EnableLocalTokenIssuance = true };
        app.Credentials.Seed(Username, UsersApiFactory.Issuer, Subject, PasswordCredentials.Hash(Password));
        return app;
    }

    static async Task<string> GenerateAsync(HttpClient owner)
    {
        using var response = await owner.PostAsJsonAsync(GeneratePath, new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCode").GetString()!;
    }

    [Fact]
    public async Task PasswordConfirmationsAreLimitedPerAccountAcrossSessionsAndRoutes()
    {
        using var app = Seeded();
        app.Credentials.Seed("other", UsersApiFactory.Issuer, "other-subject", PasswordCredentials.Hash(Password));
        using var first = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        using var second = app.Browser(app.Token(subject: Subject, scope: "users.write users.read"));
        using var other = app.Browser(app.Token(subject: "other-subject", scope: "users.write"));

        for (var count = 0; count < LoginThrottle.MaxFailures; count++)
        {
            using var incorrect = await first.PostAsJsonAsync(GeneratePath, new { currentPassword = "incorrect" });
            Assert.Equal(HttpStatusCode.BadRequest, incorrect.StatusCode);
        }

        using var limited = await second.PostAsJsonAsync(GeneratePath, new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        using var change = await second.PostAsJsonAsync("/api/v1/users/me/password",
            new { currentPassword = Password, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.TooManyRequests, change.StatusCode);
        Assert.True(change.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Null(app.Credentials.For(Username).RecoveryCodeDigest);
        _ = await GenerateAsync(other);
    }

    [Fact]
    public async Task AResetChangesThePasswordAndConsumesTheCode()
    {
        using var app = Seeded();
        using var owner = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        using var anonymous = app.Browser();
        var code = await GenerateAsync(owner);
        Assert.Equal(64, code.Length);
        Assert.NotEqual(code, app.Credentials.For(Username).RecoveryCodeDigest);

        using var reset = await anonymous.PostAsJsonAsync(ResetPath, new { username = Username, recoveryCode = code, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        var hash = app.Credentials.For(Username).PasswordHash;
        Assert.NotEqual(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed, PasswordCredentials.Verify(hash, NewPassword));
        Assert.Null(app.Credentials.For(Username).RecoveryCodeDigest);

        using var repeated = await anonymous.PostAsJsonAsync(ResetPath, new { username = Username, recoveryCode = code, newPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.Equal(hash, app.Credentials.For(Username).PasswordHash);
        Assert.DoesNotContain(app.Logs.Entries, entry => entry.Contains(code, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResetBetweenPasswordReadAndVerificationRejectsTheStaleLogin()
    {
        using var app = Seeded();
        using var owner = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        using var anonymous = app.Browser();
        var code = await GenerateAsync(owner);
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        app.Credentials.AfterLoginLookup = async cancellationToken =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            fetched.SetResult();
            await continueLogin.Task.WaitAsync(cancellationToken);
        };
        var login = anonymous.PostAsJsonAsync("/api/v1/auth/login", new { username = Username, password = Password });
        try
        {
            await fetched.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var reset = await anonymous.PostAsJsonAsync(ResetPath,
                new { username = Username, recoveryCode = code, newPassword = NewPassword });
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        }
        finally
        {
            continueLogin.SetResult();
        }

        using var stale = await login;
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordInvalidatesThePreviouslyGeneratedCode()
    {
        using var app = Seeded();
        using var owner = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        using var anonymous = app.Browser();
        var code = await GenerateAsync(owner);
        using var changed = await owner.PostAsJsonAsync("/api/v1/users/me/password",
            new { currentPassword = Password, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        using var reset = await anonymous.PostAsJsonAsync(ResetPath, new { username = Username, recoveryCode = code, newPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, reset.StatusCode);
        Assert.Null(app.Credentials.For(Username).RecoveryCodeDigest);
    }

    [Fact]
    public async Task GeneratingAReplacementInvalidatesTheOldCode()
    {
        using var app = Seeded();
        using var owner = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        using var anonymous = app.Browser();
        var oldCode = await GenerateAsync(owner);
        var currentCode = await GenerateAsync(owner);

        using var expired = await anonymous.PostAsJsonAsync(ResetPath, new { username = Username, recoveryCode = oldCode, newPassword = NewPassword });
        using var substituted = await anonymous.PostAsJsonAsync(ResetPath, new { username = "not-the-owner", recoveryCode = currentCode, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(expired.StatusCode, substituted.StatusCode);
        var oldFailure = await expired.Content.ReadFromJsonAsync<JsonElement>();
        var otherFailure = await substituted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(oldFailure.GetProperty("title").GetString(), otherFailure.GetProperty("title").GetString());
        Assert.NotNull(app.Credentials.For(Username).RecoveryCodeDigest);
    }

    [Fact]
    public async Task GeneratingACodeRequiresWriteScopeAndTheCurrentPassword()
    {
        using var app = Seeded();
        using var anonymous = app.Browser();
        using var reader = app.Browser(app.Token(subject: Subject, scope: "users.read"));
        using var owner = app.Browser(app.Token(subject: Subject, scope: "users.write"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(GeneratePath, new { currentPassword = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(GeneratePath, new { currentPassword = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(GeneratePath, new { currentPassword = "wrong password" })).StatusCode);
        Assert.Null(app.Credentials.For(Username).RecoveryCodeDigest);

        app.Credentials.SetStatus(Username, UserStatus.Banned);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(GeneratePath, new { currentPassword = Password })).StatusCode);
    }
}
