using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace TravelTracker.Security.Authentication;

/**
 * Dependency-injection helpers for registering the internal Users service access-token provider.
 */
public static class ServiceAccessTokenExtensions
{
    /**
     * Exchanges the development-only launch secret at the discovered Users API.
     * @param builder The API host consuming the Users service.
     */
    public static void AddLocalUsersTokenExchange(this WebApplicationBuilder builder)
    {
        if (builder.Configuration["Users:TokenExchangeSecret"] is not { } secret)
            return;
        if (!builder.Environment.IsDevelopment() || secret.Length < 32 || secret.Any(char.IsWhiteSpace) ||
            builder.Configuration["Users:InternalBaseUrl"] != "https://users")
            throw new InvalidOperationException("Users:TokenExchangeSecret requires Development, a strong single credential and HTTPS discovery for users.");
        builder.Services.AddHttpClient(nameof(LocalUsersTokenProvider), client => client.Timeout = TimeSpan.FromSeconds(5))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        builder.Services.AddSingleton<IServiceAccessTokenProvider, LocalUsersTokenProvider>();
    }

    /**
     * Registers a singleton service-token provider that refreshes from Supabase when configured or falls back to a static token key.
     *
     * @param services The host service collection.
     * @param staticTokenKey Configuration key holding a fallback static bearer token.
     * @param configuration Optional explicit configuration instance; defaults to the container's IConfiguration.
     * @return The service collection for chaining.
     */
    public static IServiceCollection AddServiceAccessTokenProvider(
        this IServiceCollection services,
        string staticTokenKey = "Users:ServiceAccessToken",
        IConfiguration? configuration = null)
    {
        services.TryAddSingleton<IServiceAccessTokenProvider>(provider =>
            new SupabaseServiceAccessTokenProvider(
                configuration ?? provider.GetRequiredService<IConfiguration>(),
                staticTokenKey,
                provider.GetRequiredService<ILogger<SupabaseServiceAccessTokenProvider>>(),
                timeProvider: provider.GetService<TimeProvider>()));
        return services;
    }
}
