using Microsoft.Net.Http.Headers;
using TravelTracker.Frontend.Tests.Support;

namespace TravelTracker.Frontend.Tests;

/** Verifies that both sign-in providers issue Secure, HttpOnly session cookies. */
public sealed class SessionCookieSecurityTests
{
    [Fact]
    public async Task LocalSessionCookieIsSecureEvenOnAnHttpTransport()
    {
        using var host = new FrontendFactory();
        using var browser = host.CreateBrowser();
        Assert.Equal("http", browser.BaseAddress!.Scheme);

        using var response = await host.SignInAsync(browser);

        AssertSecureSessionCookie(response);
    }

    [Fact]
    public async Task SupabaseSessionCookieIsSecureEvenOnAnHttpTransport()
    {
        using var host = new SupabaseFrontendFactory();
        using var browser = host.CreateBrowser();
        Assert.Equal("http", browser.BaseAddress!.Scheme);
        var page = await browser.GetStringAsync("/sign-in");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "traveller@example.test",
            ["password"] = "fixture-password",
            ["__RequestVerificationToken"] = FrontendFactory.AntiforgeryTokenFrom(page)
        });

        using var response = await browser.PostAsync("/auth/login", form);

        AssertSecureSessionCookie(response);
    }

    /**
     * Checks the authentication cookie rather than the antiforgery cookie.
     * @param response The successful sign-in response.
     */
    static void AssertSecureSessionCookie(HttpResponseMessage response)
    {
        var cookies = SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList());
        var session = Assert.Single(cookies, cookie => cookie.Name.Value == ".AspNetCore.Cookies");
        Assert.True(session.Secure);
        Assert.True(session.HttpOnly);
        Assert.Equal(SameSiteMode.Lax, session.SameSite);
    }
}
