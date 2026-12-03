#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ServiceSession.cs
#:include AspireDeployment.cs
#:package Npgsql@11.0.0

using System.Data.Common;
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

const string usage = "dotnet run --file deploy/azure/DeployDemo.cs -- --routing-url <https-url> [--resource-group <name>] [--prefix <name>] [--subscription <name>] [--image-tag <tag> | --refresh-only] [--api-min-replicas 0|1] [--apply-migrations] [--aspire-deploy | --aspire-check]";
string[] services = ["Users", "Attractions", "Transport", "Accommodations", "Settings", "Trips", "Frontend"];

if (args is ["--help"])
{
    Console.WriteLine(usage);
    return 0;
}

// argument handling: every option at most once, values never start with "--"
string[] valueOptions = ["--resource-group", "--prefix", "--subscription", "--routing-url", "--image-tag", "--api-min-replicas"];
string[] switchOptions = ["--refresh-only", "--apply-migrations", "--aspire-deploy", "--aspire-check"];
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
var applyMigrations = switches.Contains("--apply-migrations");
var apiMinReplicas = values.GetValueOrDefault("--api-min-replicas", "1");
if (!values.TryGetValue("--routing-url", out var routingUrlArgument)
    || apiMinReplicas is not ("0" or "1")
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
    string? restoredImageTag = null;
    if (refreshOnly)
    {
        if (imageTagArgument is not null)
            throw new InvalidOperationException("Use either --refresh-only or --image-tag, not both.");
        if (!File.Exists(statePath))
            throw new InvalidOperationException($"No saved deployment state at {statePath}; deploy once without --refresh-only first.");
        using var stateDocument = JsonDocument.Parse(File.ReadAllText(statePath));
        if (stateDocument.RootElement.TryGetProperty("deploymentMode", out var mode) && mode.GetString() == "aspire")
            throw new InvalidOperationException("This environment is managed by Aspire; rotate credentials with --aspire-deploy, or pass an explicit --image-tag to roll back.");
        if (!stateDocument.RootElement.TryGetProperty("imageTag", out var savedTag) || savedTag.GetString() is not { Length: > 0 } parsedTag)
            throw new InvalidOperationException("Saved deployment state has no imageTag.");
        restoredImageTag = parsedTag;
    }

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
    var resourceGroupLocation = InvokeAzure(["group", "show", "--name", resourceGroup, "--query", "location", "--output", "tsv"]).Trim();
    var environmentUrl = $"https://management.azure.com/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.App/managedEnvironments/{environmentName}?api-version=2026-07-01";
    using var environmentDocument = JsonDocument.Parse(InvokeAzure(["rest", "--method", "get", "--url", environmentUrl, "--query", "{mode:properties.environmentMode,state:properties.provisioningState}", "--output", "json"]));
    if (environmentDocument.RootElement.GetProperty("mode").GetString() != "WorkloadProfiles")
        throw new InvalidOperationException("This deployment requires a Standard WorkloadProfiles environment. Deploy the corrected infrastructure template before entering credentials.");
    if (environmentDocument.RootElement.GetProperty("state").GetString() != "Succeeded")
        throw new InvalidOperationException("The Standard environment is not ready yet. Wait for infrastructure provisioning to succeed before entering credentials.");

    if (useAspire)
    {
        var checkOnly = switches.Contains("--aspire-check");
        var exitCode = await AspireDeployment.RunAsync(config, subscriptionId, resourceGroup, resourceGroupLocation, registry, routingUrl,
            services.Where(service => service != "Frontend"), ReadSecret, checkOnly);
        if (exitCode == 0 && !checkOnly)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, JsonSerializer.Serialize(new { deploymentMode = "aspire", updatedAt = DateTime.UtcNow.ToString("O") }));
        }
        return exitCode;
    }

    string imageTag;
    if (refreshOnly)
    {
        imageTag = restoredImageTag!;
        Console.WriteLine($"Refreshing credentials for saved image tag {imageTag}.");
    }
    else if (imageTagArgument is not null)
    {
        imageTag = imageTagArgument;
        foreach (var service in services)
            InvokeAzure(["acr", "repository", "show", "--name", registry, "--image", $"traveltracker-{service.ToLowerInvariant()}:{imageTag}", "--query", "digest", "--output", "none"]);
        Console.WriteLine($"Reusing existing image tag {imageTag}.");
    }
    else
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
    var databasePassword = ReadSecret("Supabase PostgreSQL DATABASE password");
    var connections = new Dictionary<string, string>();
    foreach (var service in services.Where(service => service != "Frontend"))
    {
        var connection = new DbConnectionStringBuilder
        {
            ["Host"] = config.PoolerHost,
            ["Port"] = "5432",
            ["Username"] = config.DatabaseUser,
            ["Password"] = databasePassword,
            ["Database"] = "traveltracker_" + service.ToLowerInvariant(),
            ["SSL Mode"] = "VerifyFull",
            ["Root Certificate"] = "/app/certs/supabase.crt",
            ["Maximum Pool Size"] = "5"
        };
        connections[service] = connection.ConnectionString;
    }
    var parameters = new Dictionary<string, object>
    {
        ["prefix"] = prefix,
        ["registryName"] = registry,
        ["environmentName"] = environmentName,
        ["pullIdentityName"] = pullIdentityName,
        ["imageTag"] = imageTag,
        ["supabaseUrl"] = config.SupabaseUrl.TrimEnd('/'),
        ["publishableKey"] = config.PublishableKey,
        ["databaseConnections"] = connections,
        ["databaseCertificate"] = File.ReadAllText(config.RootCertificate),
        ["serviceAccessToken"] = serviceSession.Token,
        ["serviceEmail"] = config.ServiceEmail,
        ["servicePassword"] = serviceSession.Password,
        ["serviceSubject"] = serviceSession.Subject,
        ["routingUrl"] = routingUrl.AbsoluteUri.TrimEnd('/'),
        ["applyMigrations"] = applyMigrations,
        ["apiMinReplicas"] = int.Parse(apiMinReplicas)
    };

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
    var parameterPath = Path.Combine(privateDirectory, "parameters.json");
    var wrapped = parameters.ToDictionary(entry => entry.Key, entry => new { value = entry.Value });
    File.WriteAllText(parameterPath, JsonSerializer.Serialize(new { parameters = wrapped }));
    InvokeAzure(["deployment", "group", "create", "--resource-group", resourceGroup, "--name", "traveltracker-apps", "--template-file", "deploy/azure/apps.bicep", "--parameters", $"@{parameterPath}", "--output", "none"]);
    File.WriteAllText(statePath, JsonSerializer.Serialize(new { imageTag, tokenExpires = serviceSession.Expires.ToString("O") }));
    var website = InvokeAzure(["deployment", "group", "show", "--resource-group", resourceGroup, "--name", "traveltracker-apps", "--query", "properties.outputs.websiteUrl.value", "--output", "tsv"]).Trim();
    Console.WriteLine($"Website: {website}");
    Console.WriteLine("Backend services are configured to auto-refresh their Supabase service token automatically.");
    return 0;

    string Output(string name) => infrastructure.GetProperty(name).GetProperty("value").GetString() ?? throw new InvalidOperationException($"Infrastructure output {name} is empty.");

    /**
     * Runs az from the repository root and returns its standard output; errors from az pass through to the terminal.
     * @param azureArguments Arguments, never containing secrets.
     * @return Standard output.
     */
    string InvokeAzure(string[] azureArguments)
    {
        var start = new ProcessStartInfo(azure) { RedirectStandardOutput = true, WorkingDirectory = repo };
        foreach (var argument in azureArguments.Append("--only-show-errors"))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Azure CLI.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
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
