using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace TravelTracker.Security.Hosting;

/** Applies transport and response protections across the API hosts. */
public static class ApiHttpSecurityExtensions
{
    /**
     * Adds secure response headers and enforces HTTPS in deployed environments.
     * @param app The API application with forwarded headers already configured by the host when behind ingress.
     */
    public static void UseApiHttpSecurity(this WebApplication app)
    {
        var deployed = !app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing");
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Referrer-Policy", "no-referrer");
                if (deployed)
                    headers.TryAdd("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'; base-uri 'none'");
                return Task.CompletedTask;
            });
            await next(context);
        });
        if (deployed)
        {
            app.UseHsts();
            app.UseHttpsRedirection();
        }
    }
}
