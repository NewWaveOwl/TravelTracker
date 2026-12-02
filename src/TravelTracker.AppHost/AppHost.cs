var builder = DistributedApplication.CreateBuilder(args);

string[] services = ["Users", "Attractions", "Transport", "Accommodations", "Settings", "Trips"];
var apps = services.ToDictionary(
    name => name.ToLowerInvariant(),
    name => builder.AddDotnetProject(name.ToLowerInvariant(),
        $"../TravelTracker.{name}.Api/TravelTracker.{name}.Api.csproj"));

apps.Add("frontend", builder.AddDotnetProject("frontend", "../TravelTracker.Frontend/TravelTracker.Frontend.csproj")
    .WithExternalHttpEndpoints());

if (builder.ExecutionContext.IsRunMode)
{
    var postgres = builder.AddPostgres("postgres").WithDataVolume("traveltracker-aspire-pgdata");
    foreach (var service in services)
    {
        var name = service.ToLowerInvariant();
        var database = postgres.AddDatabase($"{name}-db", $"traveltracker_{name}");
        apps[name].WithReference(database, connectionName: service)
            .WaitFor(database)
            .WithEnvironment("Database__ApplyMigrations", "true");
    }
}

builder.Build().Run();
