using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace TravelTracker.Security.Authentication;

/** Obtains and renews the local users.access JWT issued by the Users development host. */
internal sealed class LocalUsersTokenProvider(IHttpClientFactory clients, IConfiguration configuration)
    : IServiceAccessTokenProvider, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt;

    /** @param cancellationToken Cancels waiting or exchange. @return A valid service token, or null on failure. */
    public async Task<string?> GetTokenAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _renewAt)
                return _token;

            using var client = clients.CreateClient(nameof(LocalUsersTokenProvider));
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://users/api/v1/auth/service-token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration["Users:TokenExchangeSecret"]);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var issued = await response.Content.ReadFromJsonAsync<IssuedToken>(cancellationToken);
            if (issued is null || string.IsNullOrWhiteSpace(issued.AccessToken) || issued.AccessToken.Any(char.IsWhiteSpace) ||
                issued.ExpiresIn <= 0)
                return null;
            _token = issued.AccessToken;
            _renewAt = now.AddSeconds(issued.ExpiresIn - Math.Min(60, issued.ExpiresIn / 2));
            return _token;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private sealed record IssuedToken(string AccessToken, int ExpiresIn);
}
