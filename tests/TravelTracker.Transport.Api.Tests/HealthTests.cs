using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;

namespace TravelTracker.Transport.Api.Tests;

/**
 * Verifies the shared API health endpoint through HTTP.
 */
public sealed class HealthTests
{
    /**
     * Checks the shared API health response.
     * @return Completion after checking service identity.
     */
    [Fact]
    public async Task Health_ReturnsServiceIdentity()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var value = await client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("ok", value.GetProperty("status").GetString());
        Assert.Equal("TravelTracker.Transport", value.GetProperty("service").GetString());
        Assert.Equal(0, factory.Users.Calls);
    }

    [Fact]
    public async Task MissingDatabase_FailsReadinessButAllowsAnonymousLiveness()
    {
        using var original = new ApiFactory();
        using var factory = original.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, settings) =>
            settings.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Transport"] = "" })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        using var ready = await client.GetAsync("/ready");
        using var alive = await client.GetAsync("/alive");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        Assert.Equal(0, original.Users.Calls);
    }

    [Fact]
    public async Task Health_RemainsPublicWithMalformedBearerAndSkipsUsersLookup()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", factory.CreateToken(failure: "malformed"));

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, factory.Users.Calls);
    }

    [Fact]
    public async Task TlsCertificateLoadFailure_FailsReadinessWithoutLoggingCertificatePath()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            await using var stream = socket.GetStream();
            var sslRequest = new byte[8];
            _ = await stream.ReadAsync(sslRequest);
            await stream.WriteAsync(new[] { (byte)'S' });
        });

        const string secretCertPath = "/private/certs/do-not-log-supabase.crt";
        var logs = new ConcurrentQueue<string>();
        using var original = new ApiFactory();
        using var factory = original.WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Transport"] =
                    $"Host=127.0.0.1;Port={port};Database=unused;Username=runtime;SSL Mode=VerifyFull;Root Certificate={secretCertPath};Timeout=2"
            }));
            host.ConfigureLogging(logging => logging.AddProvider(new CapturingLoggerProvider(logs)));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        using var ready = await client.GetAsync("/ready");
        await acceptTask;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var body = await ready.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretCertPath, body);
        Assert.All(logs, message => Assert.DoesNotContain(secretCertPath, message));
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(sink);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            sink.Enqueue($"{formatter(state, exception)} {exception}");
    }
}
