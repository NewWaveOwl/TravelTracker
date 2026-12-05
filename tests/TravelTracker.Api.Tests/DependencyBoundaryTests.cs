using System.Text.Json;
using System.Xml.Linq;

namespace TravelTracker.Api.Tests;

/**
 * Guards the one-way layer dependencies: Domain depends on nothing, Data is not a web project.
 * Direct references come from the project file; transitive ones come from the restored graph in obj/project.assets.json.
 */
public sealed class DependencyBoundaryTests
{
    /**
     * Walks up from the test output to the repository root, which holds the test solution.
     * @return The repository root directory.
     */
    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "TravelTracker.Tests.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory.FullName;
    }

    /**
     * Loads a source project file by walking up from the test output to the repository root.
     * @param project Project folder name under src.
     * @return The parsed project file.
     */
    private static XDocument LoadProject(string project) =>
        XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", project, project + ".csproj"));

    /**
     * Lists every project the restored graph reaches from a source project, directly or transitively.
     * @param project Project folder name under src.
     * @return Names of the referenced projects, without versions.
     */
    private static string[] ReachableProjectNames(string project)
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", project, "obj", "project.assets.json");
        Assert.True(File.Exists(path), $"restore and build first: {path} is missing.");
        using var assets = JsonDocument.Parse(File.ReadAllText(path));
        return assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "project")
            .Select(library => library.Name.Split('/')[0])
            .ToArray();
    }

    /**
     * Checks that every Domain project has no project or package references, direct or transitive.
     * @param project Domain project folder name under src.
     */
    [Theory]
    [InlineData("TravelTracker.Attractions.Domain")]
    [InlineData("TravelTracker.Accommodations.Domain")]
    [InlineData("TravelTracker.Users.Domain")]
    [InlineData("TravelTracker.Transport.Domain")]
    [InlineData("TravelTracker.Trips.Domain")]
    [InlineData("TravelTracker.Settings.Domain")]
    public void Domain_HasNoReferences(string project)
    {
        var document = LoadProject(project);
        Assert.Empty(document.Descendants("ProjectReference"));
        Assert.Empty(document.Descendants("PackageReference"));
        Assert.Empty(document.Descendants("FrameworkReference"));
        Assert.Empty(ReachableProjectNames(project));
    }

    /**
     * Checks that every Data project uses the plain SDK and reaches only its own Domain, directly or transitively.
     * @param project Data project folder name under src.
     * @param domain The only project it may reference.
     */
    [Theory]
    [InlineData("TravelTracker.Attractions.Data", "TravelTracker.Attractions.Domain")]
    [InlineData("TravelTracker.Accommodations.Data", "TravelTracker.Accommodations.Domain")]
    [InlineData("TravelTracker.Users.Data", "TravelTracker.Users.Domain")]
    [InlineData("TravelTracker.Transport.Data", "TravelTracker.Transport.Domain")]
    [InlineData("TravelTracker.Trips.Data", "TravelTracker.Trips.Domain")]
    [InlineData("TravelTracker.Settings.Data", "TravelTracker.Settings.Domain")]
    public void Data_IsNotWebAndOnlyReachesDomain(string project, string domain)
    {
        var document = LoadProject(project);
        Assert.DoesNotContain("Web", document.Root!.Attribute("Sdk")!.Value);
        Assert.Empty(document.Descendants("FrameworkReference"));
        var references = document.Descendants("ProjectReference").Select(reference => (string)reference.Attribute("Include")!).ToList();
        Assert.Single(references);
        Assert.EndsWith(domain + ".csproj", references[0]);
        Assert.Equal(new[] { domain }, ReachableProjectNames(project));
    }

    /**
     * Checks that each standalone API reaches its own layers, shared security and optional shared hosting.
     * @param service The business service name.
     */
    [Theory]
    [InlineData("Accommodations")]
    [InlineData("Attractions")]
    [InlineData("Settings")]
    [InlineData("Transport")]
    [InlineData("Trips")]
    [InlineData("Users")]
    public void Api_HasIndependentEntrypointAndOnlyOwnLayers(string service)
    {
        var project = $"TravelTracker.{service}.Api";
        var required = new[] { $"TravelTracker.{service}.Data", $"TravelTracker.{service}.Domain", "TravelTracker.Security" };
        const string optionalHosting = "TravelTracker.ServiceDefaults";
        var document = LoadProject(project);
        Assert.Equal("Microsoft.NET.Sdk.Web", (string?)document.Root?.Attribute("Sdk"));
        var direct = document.Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(((string)reference.Attribute("Include")!).Replace('\\', '/')));
        foreach (var references in new[] { direct.ToArray(), ReachableProjectNames(project) })
        {
            var expected = references.Contains(optionalHosting, StringComparer.Ordinal)
                ? required.Append(optionalHosting)
                : required;
            Assert.Equal(expected.Order(StringComparer.Ordinal), references.Order(StringComparer.Ordinal));
        }
        var folder = Path.Combine(FindRepositoryRoot(), "src", project);
        Assert.True(File.Exists(Path.Combine(folder, "Program.cs")));
        Assert.True(File.Exists(Path.Combine(folder, "appsettings.json")));
    }

    /**
     * Checks that the frontend reaches APIs over HTTP and shares only the hosting defaults.
     */
    [Fact]
    public void Frontend_OnlyReferencesServiceDefaults()
    {
        const string defaults = "TravelTracker.ServiceDefaults";
        var reference = Assert.Single(LoadProject("TravelTracker.Frontend").Descendants("ProjectReference"));
        Assert.EndsWith(defaults + ".csproj", (string)reference.Attribute("Include")!);
        Assert.Equal(new[] { defaults }, ReachableProjectNames("TravelTracker.Frontend"));
    }
}
