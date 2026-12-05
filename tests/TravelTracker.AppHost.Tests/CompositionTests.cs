using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace TravelTracker.AppHost.Tests;

/** Exercises the local application graph over its real HTTPS endpoints with disposable PostgreSQL storage. */
[TestClass]
public sealed class CompositionTests
{
    private static DistributedApplication app = null!;
    private static IResourceWithEnvironment frontend = null!;

    /**
     * Starts the actual AppHost after removing the developer database mount.
     * @param context Supplies cancellation from the test runner.
     * @return Completion once the frontend and all its dependencies are healthy.
     */
    [ClassInitialize]
    public static async Task StartAsync(TestContext context)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TravelTracker_AppHost>(deadline.Token);
        var postgres = builder.Resources.Single(resource => resource.Name == "postgres");
        var dataVolume = postgres.Annotations.OfType<ContainerMountAnnotation>()
            .Single(mount => mount.Source == "traveltracker-aspire-pgdata");
        postgres.Annotations.Remove(dataVolume);
        Assert.IsEmpty(postgres.Annotations.OfType<ContainerMountAnnotation>());
        frontend = (IResourceWithEnvironment)builder.Resources.Single(resource => resource.Name == "frontend");

        app = await builder.BuildAsync(deadline.Token);
        await app.StartAsync(deadline.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("frontend", deadline.Token);
    }

    /** @return Completion after the AppHost and its test resources are disposed. */
    [ClassCleanup]
    public static async Task StopAsync()
    {
        if (app is not null)
            await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMinutes(1));
    }

    [TestMethod]
    public async Task FrontendServesTheConfiguredSignInForm()
    {
        using var client = app.CreateHttpClient("frontend", "https");
        client.Timeout = TimeSpan.FromSeconds(20);
        var page = await client.GetStringAsync("/sign-in");
        Assert.Contains("action=\"/auth/login\"", page);
        Assert.Contains("Welcome back", page);
    }

    [TestMethod]
    public async Task RegisteredTravellerCanReadTheirEmptyTripHistory()
    {
        using var users = app.CreateHttpClient("users", "https");
        using var trips = app.CreateHttpClient("trips", "https");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var anonymous = await trips.GetAsync("/api/v1/trips", deadline.Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var username = $"test_{Guid.NewGuid():N}"[..28];
        var credentials = new { username, password = Guid.NewGuid().ToString("N") };
        using var registration = await users.PostAsJsonAsync("/api/v1/auth/register", credentials, deadline.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, registration.StatusCode);
        using var login = await users.PostAsJsonAsync("/api/v1/auth/login", credentials, deadline.Token);
        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        trips.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
        var history = await trips.GetFromJsonAsync<JsonElement[]>("/api/v1/trips", deadline.Token);
        Assert.IsNotNull(history);
        Assert.IsEmpty(history);
    }

    [TestMethod]
    public async Task FrontendReferencesEachRunningApiByItsHttpsEndpoint()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var configuration = await ExecutionConfigurationBuilder.Create(frontend)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), cancellationToken: deadline.Token);
        var variables = configuration.EnvironmentVariables.ToDictionary(StringComparer.OrdinalIgnoreCase);
        Assert.AreEqual("true", variables["TravelTracker__UseServiceDiscovery"]);
        foreach (var api in new[] { "users", "settings", "trips", "attractions", "transport", "accommodations" })
        {
            var expected = app.GetEndpoint(api, "https");
            Assert.AreEqual(expected, new Uri(variables[$"services__{api}__https__0"]), api);
        }
    }
}
