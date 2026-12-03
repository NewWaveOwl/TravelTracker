using System.Security.Cryptography;

var builder = DistributedApplication.CreateBuilder(args);

string[] services = ["Users", "Attractions", "Transport", "Accommodations", "Settings", "Trips"];
var apps = services.ToDictionary(
    name => name.ToLowerInvariant(),
    name => builder.AddDotnetProject(name.ToLowerInvariant(),
        $"../TravelTracker.{name}.Api/TravelTracker.{name}.Api.csproj", options => options.ExcludeLaunchProfile = true));

apps.Add("frontend", builder.AddDotnetProject("frontend", "../TravelTracker.Frontend/TravelTracker.Frontend.csproj", options => options.ExcludeLaunchProfile = true)
    .WithExternalHttpEndpoints());

if (builder.ExecutionContext.IsRunMode)
{
    using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var privateKey = builder.AddParameter("local-signing-key", signingKey.ExportPkcs8PrivateKeyPem(), secret: true);
    var publicKey = signingKey.ExportSubjectPublicKeyInfoPem();
    var exchangeSecret = builder.AddParameter("local-token-exchange",
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)), secret: true);

    foreach (var app in apps.Values)
    {
        app.WithHttpsEndpoint().WithHttpHealthCheck("/ready", endpointName: "https")
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development");
    }

    var users = apps["users"];
    users.WithEnvironment("Authentication__Issuer__PrivateKey", privateKey)
        .WithEnvironment("UsersAccess__ServiceToken", exchangeSecret);
    var frontend = apps["frontend"].WithEnvironment("TravelTracker__UseServiceDiscovery", "true");
    if ((builder.Configuration["RoutingUrl"] ?? builder.Configuration["Services:Routing"]) is { } routing)
        frontend.WithEnvironment("Services__Routing", routing);

    var postgres = builder.AddPostgres("postgres").WithDataVolume("traveltracker-aspire-pgdata");
    foreach (var service in services)
    {
        var name = service.ToLowerInvariant();
        var database = postgres.AddDatabase($"{name}-db", $"traveltracker_{name}");
        var api = apps[name];
        frontend.WithReference(api).WaitFor(api);
        api.WithEnvironment("Authentication__Bearer__Issuer", "https://users")
            .WithEnvironment("Authentication__Bearer__Audience", "traveltracker-api")
            .WithEnvironment("Authentication__Bearer__PublicKey", publicKey)
            .WithEnvironment("Authentication__Bearer__ScopeClaimType", "scope")
            .WithEnvironment("Authentication__Bearer__ValidAlgorithms__0", "ES256");
        if (name != "users")
        {
            api.WithReference(users).WaitFor(users)
                .WithEnvironment("Users__InternalBaseUrl", "https+http://users")
                .WithEnvironment("Users__TokenExchangeSecret", exchangeSecret);
        }
        api.WithReference(database, connectionName: service)
            .WaitFor(database)
            .WithEnvironment("Database__ApplyMigrations", "true");
    }

    var trips = apps["trips"].WithEnvironment("TripReferences__UsersBaseUrl", "https+http://users");
    foreach (var service in new[] { "Attractions", "Accommodations", "Transport" })
    {
        var name = service.ToLowerInvariant();
        trips.WithReference(apps[name]).WaitFor(apps[name])
            .WithEnvironment($"TripReferences__{service}BaseUrl", $"https+http://{name}");
    }
}
else
{
    CloudDeployment.Configure(builder, apps);
}

builder.Build().Run();
