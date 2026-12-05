#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ServiceSession.cs
#:include AspireDeployment.cs
#:include AzureDeploymentMode.cs
#:include ReleaseMigrations.cs
#:package Npgsql@11.0.0

using Npgsql;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// builds and deploys the single-replica Azure demo, or refreshes its expiring service token.
// run from the repository root in your own terminal. passwords are prompted privately and are never arguments.
// infrastructure must already have been provisioned from subscription.bicep.

const string usage = "dotnet run --file deploy/azure/DeployDemo.cs -- --routing-url <https-url> [--resource-group <name>] [--prefix <name>] [--subscription <name>] [--image-tag <tag> [--rollback] | --refresh-only] [--api-min-replicas 0|1] [--aspire-deploy | --aspire-check]";
string[] services = ["Users", "Attractions", "Transport", "Accommodations", "Settings", "Trips", "Frontend"];

if (args is ["--help"])
{
    Console.WriteLine(usage);
    return 0;
}

// argument handling: every option at most once, values never start with "--"
string[] valueOptions = ["--resource-group", "--prefix", "--subscription", "--routing-url", "--image-tag", "--api-min-replicas"];
string[] switchOptions = ["--refresh-only", "--rollback", "--apply-migrations", "--aspire-deploy", "--aspire-check"];
var values = new Dictionary<string, string>();
var switches = new HashSet<string>();
for (var index = 0; index < args.Length; index++)
{
    var argument = args[index];
    if (switchOptions.Contains(argument) && switches.Add(argument))
        continue;
    if (valueOptions.Contains(argument) && index + 1 < args.Length && !args[index + 1].StartsWith("--") && values.TryAdd(argument, args[++index]))
        continue;
    Console.Error.WriteLine(usage);
    return 2;
}

var resourceGroup = values.GetValueOrDefault("--resource-group", "rg-traveltracker-demo");
var prefix = values.GetValueOrDefault("--prefix", "traveltracker");
var subscription = values.GetValueOrDefault("--subscription", "Azure for Students");
var imageTagArgument = values.GetValueOrDefault("--image-tag");
var refreshOnly = switches.Contains("--refresh-only");
var rollback = switches.Contains("--rollback");
if (switches.Contains("--apply-migrations"))
{
    Console.Error.WriteLine("Automatic database migrations are disabled for the Azure demo to preserve Users rollback compatibility. Prepare and verify the schema before deploying.");
    return 2;
}
var apiMinReplicas = values.GetValueOrDefault("--api-min-replicas", "1");
if (!values.TryGetValue("--routing-url", out var routingUrlArgument)
    || apiMinReplicas is not ("0" or "1")
    || rollback && imageTagArgument is null
    || refreshOnly && (imageTagArgument is not null || values.ContainsKey("--api-min-replicas"))
    || imageTagArgument is not null && !Regex.IsMatch(imageTagArgument, @"^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127}\z"))
{
    Console.Error.WriteLine(usage);
    return 2;
}

var useAspire = switches.Contains("--aspire-deploy") || switches.Contains("--aspire-check");
if (useAspire && (switches.Count != 1 || imageTagArgument is not null ||
    values.ContainsKey("--api-min-replicas") || prefix != "traveltracker"))
{
    Console.Error.WriteLine("Aspire uses the existing traveltracker apps and manages their images and scaling.");
    return 2;
}

var repo = Directory.GetCurrentDirectory();
string? privateDirectory = null;
try
{
    if (!Uri.TryCreate(routingUrlArgument, UriKind.Absolute, out var routingUrl)
        || routingUrl.Scheme != "https" || routingUrl.UserInfo.Length > 0 || routingUrl.Query.Length > 0 || routingUrl.Fragment.Length > 0)
        throw new InvalidOperationException("RoutingUrl must be the credential-free HTTPS base address of the Windows routing API.");
    if (!Regex.IsMatch(prefix, @"^[a-z][a-z0-9-]{2,15}\z"))
        throw new InvalidOperationException("Prefix must be 3-16 lowercase letters, digits or hyphens, beginning with a letter.");
    if (!File.Exists(Path.Combine(repo, "deploy/azure/apps.bicep")))
        throw new InvalidOperationException("Run this script from the repository root.");

    var statePath = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAVELTRACKER_DEPLOY_STATE") ?? Path.Combine(repo, ".artifacts/azure/demo-state.json"));
    var azure = FindAzure() ?? throw new InvalidOperationException("Install Azure CLI and sign in first.");
    InvokeAzure(["account", "set", "--subscription", subscription]);
    using var infrastructureDocument = JsonDocument.Parse(InvokeAzure(["deployment", "group", "show", "--resource-group", resourceGroup, "--name", "traveltracker-infrastructure", "--query", "properties.outputs", "--output", "json"]));
    var infrastructure = infrastructureDocument.RootElement;
    var launchPath = Environment.GetEnvironmentVariable("TRAVELTRACKER_LAUNCH_CONFIG") ?? Path.Combine(repo, ".traveltracker-launch.json");
    if (!File.Exists(launchPath))
        throw new InvalidOperationException("Missing .traveltracker-launch.json; complete the local launcher setup first.");
    var config = JsonSerializer.Deserialize<LaunchConfig>(File.ReadAllText(launchPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidOperationException(".traveltracker-launch.json is empty.");
    var registry = Output("registryName");
    var server = Output("registryServer");
    var environmentName = Output("environmentName");
    var pullIdentityName = Output("pullIdentityName");
    var subscriptionId = InvokeAzure(["account", "show", "--query", "id", "--output", "tsv"]).Trim();
    var groupId = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}";
    var appsUri = $"https://management.azure.com{groupId}/providers/Microsoft.App/containerApps";
    var legacyImages = services.ToDictionary(service => $"{prefix}-{service.ToLowerInvariant()}",
        service => $"{server}/traveltracker-{service.ToLowerInvariant()}:", StringComparer.Ordinal);
    var group = ReadGroup();
    if (!useAspire && !rollback)
        RequireLegacyDeployment(group.Mode);
    var environmentUrl = $"https://management.azure.com/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.App/managedEnvironments/{environmentName}?api-version=2026-07-01";
    using var environmentDocument = JsonDocument.Parse(InvokeAzure(["rest", "--method", "get", "--url", environmentUrl, "--query", "{mode:properties.environmentMode,state:properties.provisioningState}", "--output", "json"]));
    if (environmentDocument.RootElement.GetProperty("mode").GetString() != "WorkloadProfiles")
        throw new InvalidOperationException("This deployment requires a Standard WorkloadProfiles environment. Deploy the corrected infrastructure template before entering credentials.");
    if (environmentDocument.RootElement.GetProperty("state").GetString() != "Succeeded")
        throw new InvalidOperationException("The Standard environment is not ready yet. Wait for infrastructure provisioning to succeed before entering credentials.");

    if (useAspire)
    {
        var checkOnly = switches.Contains("--aspire-check");
        var exitCode = await AspireDeployment.RunAsync(config, subscriptionId, resourceGroup, group.Location, registry, routingUrl,
            services.Where(service => service != "Frontend"), ReadSecret, checkOnly, () => SetAzureMode("aspire"));
        if (exitCode == 0 && !checkOnly)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, JsonSerializer.Serialize(new { deploymentMode = "aspire", updatedAt = DateTime.UtcNow.ToString("O") }));
        }
        return exitCode;
    }

    var databasePassword = ReadSecret("Supabase PostgreSQL DATABASE password");
    var connections = new Dictionary<string, string>();
    foreach (var service in services.Where(service => service != "Frontend"))
    {
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = config.PoolerHost,
            Port = 5432,
            Username = config.DatabaseUser,
            Password = databasePassword,
            Database = "traveltracker_" + service.ToLowerInvariant(),
            SslMode = SslMode.VerifyFull,
            RootCertificate = "/app/certs/supabase.crt",
            MaxPoolSize = 5
        };
        if (!refreshOnly && !rollback)
        {
            connection.RootCertificate = config.RootCertificate;
            await AspireDeployment.VerifyMigrationsAsync(service, connection.ConnectionString);
            connection.RootCertificate = "/app/certs/supabase.crt";
        }
        connections[service] = connection.ConnectionString;
    }

    string? imageTag = null;
    if (imageTagArgument is not null)
    {
        imageTag = imageTagArgument;
        foreach (var service in services)
            InvokeAzure(["acr", "repository", "show", "--name", registry, "--image", $"traveltracker-{service.ToLowerInvariant()}:{imageTag}", "--query", "digest", "--output", "none"]);
        Console.WriteLine($"Reusing existing image tag {imageTag}.");
    }
    else if (!refreshOnly)
    {
        imageTag = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        Console.WriteLine($"Publishing images with tag {imageTag}.");
        using var loginDocument = JsonDocument.Parse(InvokeAzure(["acr", "login", "--name", registry, "--expose-token", "--output", "json"]));
        var accessToken = loginDocument.RootElement.GetProperty("accessToken").GetString() ?? throw new InvalidOperationException("Azure did not return a registry token.");
        foreach (var service in services)
        {
            var project = service == "Frontend" ? "TravelTracker.Frontend" : $"TravelTracker.{service}.Api";
            // the registry token travels in the child's environment only, never in arguments or output.
            var publish = new ProcessStartInfo("dotnet") { WorkingDirectory = repo };
            foreach (var argument in new[]
            {
                "publish", $"src/{project}/{project}.csproj", "--configuration", "Release", "--os", "linux", "--arch", "x64", "-t:PublishContainer",
                $"-p:ContainerRegistry={server}", $"-p:ContainerRepository=traveltracker-{service.ToLowerInvariant()}", $"-p:ContainerImageTag={imageTag}",
                "-p:ContainerUser=app"
            })
                publish.ArgumentList.Add(argument);
            publish.Environment["DOTNET_CONTAINER_REGISTRY_UNAME"] = "00000000-0000-0000-0000-000000000000";
            publish.Environment["DOTNET_CONTAINER_REGISTRY_PWORD"] = accessToken;
            using var process = Process.Start(publish) ?? throw new InvalidOperationException("Could not start dotnet.");
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Container publishing failed for {service}.");
        }
    }

    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    var serviceSession = await ServiceSessionVerifier.SignInAsync(http, config.SupabaseUrl, config.PublishableKey, config.ServiceEmail, ReadSecret);
    var certificate = File.ReadAllText(config.RootCertificate);
    // a private ephemeral parameter file avoids secrets in shell arguments and source control.
    privateDirectory = Path.Combine(repo, ".artifacts/azure", "private-" + Guid.NewGuid().ToString("N"));
    if (OperatingSystem.IsWindows())
    {
        var directory = Directory.CreateDirectory(privateDirectory);
        var security = directory.GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().Name, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }
    else
        Directory.CreateDirectory(privateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    if (refreshOnly)
    {
        // Update only app-scoped secrets. A cutover starting after the check still cannot have its images replaced here.
        var credentials = services.ToDictionary(service => service, service =>
        {
            var secrets = new Dictionary<string, string> { ["publishable-key"] = config.PublishableKey };
            if (service != "Frontend")
            {
                secrets.Add("database", connections[service]);
                secrets.Add("database-certificate", certificate);
            }
            if (service is not ("Frontend" or "Users"))
            {
                secrets.Add("users-token", serviceSession.Token);
                secrets.Add("service-password", serviceSession.Password);
            }
            return secrets;
        });
        foreach (var (service, connectionString) in connections)
            await VerifyRefreshDatabaseAsync(service, connectionString, config.RootCertificate);
        Console.WriteLine("Verified PostgreSQL credentials over TLS for all six databases.");

        var revisions = RequireLegacyDeployment(ReadGroup().Mode, credentials, serviceSession.Subject);
        var patchPath = Path.Combine(privateDirectory, "secrets.json");
        foreach (var service in services)
        {
            var app = $"{prefix}-{service.ToLowerInvariant()}";
            var appId = $"{groupId}/providers/Microsoft.App/containerApps/{app}";
            var secrets = credentials[service].Select(entry => new { name = entry.Key, value = entry.Value });
            File.WriteAllText(patchPath, JsonSerializer.Serialize(new { location = group.Location, properties = new { configuration = new { secrets } } }));
            InvokeAzure(["resource", "patch", "--ids", appId, "--api-version", AzureDeploymentMode.ApiVersion,
                "--is-full-object", "--properties", $"@{patchPath}", "--output", "none"], suppressErrorDetails: true);
            InvokeAzure(["containerapp", "revision", "restart", "--resource-group", resourceGroup, "--name", app,
                "--revision", revisions[app], "--output", "none"]);
        }
        Console.WriteLine("Refreshed Azure Container Apps credentials and restarted existing legacy revisions.");
        return 0;
    }

    var parameters = new Dictionary<string, object>
    {
        ["prefix"] = prefix,
        ["registryName"] = registry,
        ["environmentName"] = environmentName,
        ["pullIdentityName"] = pullIdentityName,
        ["imageTag"] = imageTag!,
        ["supabaseUrl"] = config.SupabaseUrl.TrimEnd('/'),
        ["publishableKey"] = config.PublishableKey,
        ["databaseConnections"] = connections,
        ["databaseCertificate"] = certificate,
        ["serviceAccessToken"] = serviceSession.Token,
        ["serviceEmail"] = config.ServiceEmail,
        ["servicePassword"] = serviceSession.Password,
        ["serviceSubject"] = serviceSession.Subject,
        ["routingUrl"] = routingUrl.AbsoluteUri.TrimEnd('/'),
        ["applyMigrations"] = false,
        ["apiMinReplicas"] = int.Parse(apiMinReplicas)
    };

    var parameterPath = Path.Combine(privateDirectory, "parameters.json");
    var wrapped = parameters.ToDictionary(entry => entry.Key, entry => new { value = entry.Value });
    File.WriteAllText(parameterPath, JsonSerializer.Serialize(new { parameters = wrapped }));
    if (!rollback)
        RequireLegacyDeployment(ReadGroup().Mode);
    InvokeAzure(["deployment", "group", "create", "--resource-group", resourceGroup, "--name", "traveltracker-apps", "--template-file", "deploy/azure/apps.bicep", "--parameters", $"@{parameterPath}", "--output", "none"]);
    if (rollback)
        SetAzureMode("legacy");
    Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
    File.WriteAllText(statePath, JsonSerializer.Serialize(new { imageTag, tokenExpires = serviceSession.Expires.ToString("O") }));
    var website = InvokeAzure(["deployment", "group", "show", "--resource-group", resourceGroup, "--name", "traveltracker-apps", "--query", "properties.outputs.websiteUrl.value", "--output", "tsv"]).Trim();
    Console.WriteLine($"Website: {website}");
    Console.WriteLine("Backend services are configured to auto-refresh their Supabase service token automatically.");
    return 0;

    (string Location, string? Mode) ReadGroup()
    {
        using var document = JsonDocument.Parse(InvokeAzure(["group", "show", "--name", resourceGroup,
            "--query", "{location:location,tags:tags}", "--output", "json"]));
        var root = document.RootElement;
        var tags = root.GetProperty("tags");
        var mode = tags.ValueKind == JsonValueKind.Object
            ? tags.EnumerateObject().FirstOrDefault(tag => string.Equals(tag.Name, AzureDeploymentMode.Tag, StringComparison.OrdinalIgnoreCase))
            : default;
        return (root.GetProperty("location").GetString()!,
            mode.Value.ValueKind == JsonValueKind.Undefined ? null : mode.Value.GetString());
    }

    string AppApi(string url) => $"{url}?api-version={AzureDeploymentMode.ApiVersion}";

    Dictionary<string, string> RequireLegacyDeployment(string? mode,
        IReadOnlyDictionary<string, Dictionary<string, string>>? credentials = null, string? subject = null)
    {
        const string managed = "Azure is Aspire-managed or mid-cutover. Use --aspire-deploy to rotate credentials, or --rollback with an explicit --image-tag to restore legacy images.";
        if (!AzureDeploymentMode.AllowsLegacyDeployment(mode))
            throw new InvalidOperationException(managed);
        using var inventory = JsonDocument.Parse(InvokeAzure(["rest", "--method", "get", "--url", AppApi(appsUri),
            "--query", AzureDeploymentMode.InventoryQuery, "--output", "json"]));
        var revisions = AzureDeploymentMode.ReadLegacyRevisions(inventory.RootElement, legacyImages)
            ?? throw new InvalidOperationException(managed);
        if (refreshOnly && revisions.Count == 0)
            throw new InvalidOperationException("Azure has no legacy deployment to refresh.");
        if (credentials is not null)
        {
            var apps = inventory.RootElement.GetProperty("apps").EnumerateArray()
                .ToDictionary(app => app.GetProperty("name").GetString()!);
            foreach (var service in services)
            {
                if (!AzureDeploymentMode.MatchesRefreshConfiguration(apps[$"{prefix}-{service.ToLowerInvariant()}"], service,
                    config.SupabaseUrl.TrimEnd('/'), config.ServiceEmail, subject!, credentials[service].Keys))
                    throw new InvalidOperationException($"The live {service} provider, service identity or secret names differ from this refresh. Verify the launcher settings and use the matching credentials.");
            }
        }
        return revisions;
    }

    void SetAzureMode(string mode) =>
        InvokeAzure(["tag", "update", "--resource-id", groupId, "--operation", "merge",
            "--tags", $"{AzureDeploymentMode.Tag}={mode}", "--output", "none"]);

    string Output(string name) => infrastructure.GetProperty(name).GetProperty("value").GetString() ?? throw new InvalidOperationException($"Infrastructure output {name} is empty.");

    /**
     * Runs az from the repository root and returns its standard output; errors from az pass through to the terminal.
     * @param azureArguments Arguments, never containing secrets.
     * @param suppressErrorDetails Discards CLI errors for requests that contain secret values.
     * @return Standard output.
     */
    string InvokeAzure(string[] azureArguments, bool suppressErrorDetails = false)
    {
        var start = new ProcessStartInfo(azure)
        {
            RedirectStandardOutput = true, RedirectStandardError = suppressErrorDetails, WorkingDirectory = repo
        };
        foreach (var argument in azureArguments.Append("--only-show-errors"))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Azure CLI.");
        var discardedErrors = suppressErrorDetails ? process.StandardError.ReadToEndAsync() : null;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        discardedErrors?.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Azure operation failed. Stop and inspect the resource deployment status.");
        return output;
    }
}
catch (Exception exception)
{
    Console.Error.WriteLine($"error: {exception.Message}");
    return 1;
}
finally
{
    if (privateDirectory is not null && Directory.Exists(privateDirectory))
        try
        {
            // this exact guid directory was created by this invocation under the repo's ignored artifacts.
            var resolved = Path.GetFullPath(privateDirectory);
            var expectedParent = Path.GetFullPath(Path.Combine(repo, ".artifacts/azure")) + Path.DirectorySeparatorChar;
            if (!resolved.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) || !Regex.IsMatch(Path.GetFileName(resolved), @"^private-[0-9a-f]{32}\z"))
                throw new InvalidOperationException("Refusing to remove an unexpected parameter directory.");
            Directory.Delete(resolved, recursive: true);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"error: could not remove the private parameter directory {privateDirectory}: {exception.Message}");
        }
}

/**
 * Opens a fresh verified-TLS database connection with the proposed Azure credentials.
 * @param service The service whose database is checked.
 * @param connectionString The proposed connection string for the container.
 * @param rootCertificate The same root certificate at its local path.
 * @return Completion once PostgreSQL accepts the proposed credentials.
 */
static async Task VerifyRefreshDatabaseAsync(string service, string connectionString, string rootCertificate)
{
    try
    {
        var local = new NpgsqlConnectionStringBuilder(connectionString)
        {
            RootCertificate = rootCertificate,
            Pooling = false,
            Timeout = 10
        };
        await using var connection = new NpgsqlConnection(local.ConnectionString);
        await connection.OpenAsync();
    }
    catch (Exception error) when (error is NpgsqlException or TimeoutException or IOException
        or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
    {
        throw new InvalidOperationException($"Could not connect to the {service} PostgreSQL database over verified TLS with the proposed credentials. Verify the database credentials and root certificate before refreshing.");
    }
}

/**
 * Finds the Azure CLI on PATH, falling back to the default Windows install.
 * @return The executable path, or null when not installed.
 */
static string? FindAzure()
{
    string[] names = OperatingSystem.IsWindows() ? ["az.cmd", "az.exe", "az.bat"] : ["az"];
    var found = (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .SelectMany(folder => names.Select(name => Path.Combine(folder, name)))
        .FirstOrDefault(File.Exists);
    if (found is null && OperatingSystem.IsWindows() && File.Exists(@"C:/Program Files/Microsoft SDKs/Azure/CLI2/wbin/az.cmd"))
        return @"C:/Program Files/Microsoft SDKs/Azure/CLI2/wbin/az.cmd";
    return found;
}

/**
 * Reads terminal input without echoing credentials.
 * @param prompt Instructions containing no secret values.
 * @return The entered value.
 */
static string ReadSecret(string prompt)
{
    if (Console.IsInputRedirected)
        throw new InvalidOperationException("Run the deployment in an interactive terminal so it can prompt for secrets.");

    Console.Write($"{prompt}: ");
    var value = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
            break;
        if (key.Key == ConsoleKey.Backspace && value.Length > 0)
            value.Length--;
        else if (!char.IsControl(key.KeyChar))
            value.Append(key.KeyChar);
    }
    Console.WriteLine();
    return value.Length > 0 ? value.ToString() : throw new InvalidOperationException($"{prompt} is required.");
}

/**
 * Non-secret settings saved by the local launcher.
 * @param SupabaseUrl Trusted project origin.
 * @param PublishableKey Public project key.
 * @param ServiceEmail Dedicated service account email.
 * @param PoolerHost Session pooler host.
 * @param DatabaseUser Runtime database role.
 * @param RootCertificate Local path of the Supabase root certificate.
 */
sealed record LaunchConfig(string SupabaseUrl, string PublishableKey, string ServiceEmail, string PoolerHost, string DatabaseUser, string RootCertificate);
