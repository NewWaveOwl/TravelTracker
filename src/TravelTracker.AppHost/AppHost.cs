var builder = DistributedApplication.CreateBuilder(args);

string[] services = ["Users", "Attractions", "Transport", "Accommodations", "Settings", "Trips"];
var apps = services.ToDictionary(
    name => name.ToLowerInvariant(),
    name => builder.AddDotnetProject(name.ToLowerInvariant(),
        $"../TravelTracker.{name}.Api/TravelTracker.{name}.Api.csproj"));

apps.Add("frontend", builder.AddDotnetProject("frontend", "../TravelTracker.Frontend/TravelTracker.Frontend.csproj")
    .WithExternalHttpEndpoints());

builder.Build().Run();
