#:property PublishAot=false

using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// inspects the published Aspire Azure templates. no Azure account or application credentials are needed.
// usage: dotnet run --file scripts/TestAspireCloud.cs -- <template directory> [path to a standalone bicep executable]
// without a bicep executable the check uses `az bicep build`.
if (args.Length is < 1 or > 2) {
    Console.Error.WriteLine("usage: TestAspireCloud.cs <template directory> [bicep executable]");
    return 2;
}
string templateDirectory = args[0];
string? bicep = args.Length == 2 ? args[1] : null;
string[] apis = ["users", "attractions", "transport", "accommodations", "settings", "trips"];
Regex parameterReference = new(@"^\[parameters\('([^']+)'\)\]$");

try {
    // resolve cross-module references, then inspect each independently deployed app
    ReadTemplate(Path.Combine(templateDirectory, "main.bicep"));
    foreach (string name in new[] { "frontend" }.Concat(apis)) {
        VerifyApp(name, ReadTemplate(Path.Combine(templateDirectory, name, $"{name}.bicep")));
        Console.WriteLine($"Verified {name}.");
    }
    return 0;
} catch (Exception exception) when (exception is InvalidOperationException or IOException) {
    Console.Error.WriteLine(exception.Message);
    return 1;
}

JsonNode ReadTemplate(string path){
    ProcessStartInfo start = bicep is null ? new(OperatingSystem.IsWindows() ? "az.cmd" : "az") : new(bicep);
    if (bicep is null) {
        foreach (string argument in new[] { "bicep", "build", "--file", path, "--stdout", "--only-show-errors" }) {
            start.ArgumentList.Add(argument);
        }
    } else {
        foreach (string argument in new[] { "build", path, "--stdout" }) {
            start.ArgumentList.Add(argument);
        }
    }
    start.RedirectStandardOutput = true;
    start.RedirectStandardError = true;
    using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {start.FileName}.");
    Task<string> errorOutput = process.StandardError.ReadToEndAsync();
    string json = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) {
        throw new InvalidOperationException($"Bicep build failed for {path}. {errorOutput.Result}");
    }
    return JsonNode.Parse(json) ?? throw new InvalidOperationException($"Bicep build produced no template for {path}.");
}

void Assert(bool condition, string description){
    if (!condition) {
        throw new InvalidOperationException($"Published template failed check for {description}.");
    }
}

bool IsBool(JsonNode? node, bool expected) => node is JsonValue value && value.TryGetValue(out bool actual) && actual == expected;

bool IsInt(JsonNode? node, int expected) => node is JsonValue value && value.TryGetValue(out int actual) && actual == expected;

bool IsText(JsonNode? node, string expected) => node is JsonValue value && value.TryGetValue(out string? actual) && actual == expected;

string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? actual) ? actual : "";

void VerifyApp(string name, JsonNode template){
    JsonNode[] apps = (template["resources"]?.AsArray() ?? [])
        .Where(resource => IsText(resource?["type"], "Microsoft.App/containerApps"))
        .Select(resource => resource!)
        .ToArray();
    Assert(apps.Length == 1 && IsText(apps[0]["name"], $"traveltracker-{name}"), $"{name} app name");
    JsonNode app = apps[0];
    JsonNode? properties = app["properties"];
    JsonNode? configuration = properties?["configuration"];
    JsonNode? containerTemplate = properties?["template"];
    JsonNode? container = containerTemplate?["containers"]?[0];
    JsonNode? ingress = configuration?["ingress"];
    bool frontend = name == "frontend";

    Assert(IsBool(ingress?["external"], frontend) && IsBool(ingress?["allowInsecure"], false), $"{name} HTTPS ingress");
    Assert(IsInt(ingress?["targetPort"], 8080), $"{name} ingress port");
    JsonNode? scale = containerTemplate?["scale"];
    Assert(IsText(configuration?["activeRevisionsMode"], "Single") && IsInt(scale?["maxReplicas"], 1) &&
        IsInt(scale?["minReplicas"], frontend ? 0 : 1), $"{name} replicas");
    Assert(IsText(app["identity"]?["type"], "UserAssigned") && configuration?["registries"]?[0]?["identity"] is not null, $"{name} managed registry access");
    JsonNode[] readiness = (container?["probes"]?.AsArray() ?? [])
        .Where(probe => IsText(probe?["type"], "Readiness"))
        .Select(probe => probe!)
        .ToArray();
    Assert(readiness.Length == 1 && IsText(readiness[0]["httpGet"]?["path"], "/ready") && IsInt(readiness[0]["httpGet"]?["port"], 8080), $"{name} readiness");

    HashSet<string> secrets = [];
    foreach (JsonNode? secret in configuration?["secrets"]?.AsArray() ?? []) {
        Match reference = parameterReference.Match(Text(secret?["value"]));
        Assert(reference.Success, $"{name} secret reference");
        Assert(IsText(template["parameters"]?[reference.Groups[1].Value]?["type"], "securestring"), $"{name} secure ARM parameter");
        secrets.Add(Text(secret?["name"]));
    }
    Dictionary<string, JsonNode?> settings = new(StringComparer.OrdinalIgnoreCase);
    foreach (JsonNode? setting in container?["env"]?.AsArray() ?? []) {
        settings[Text(setting?["name"])] = setting;
    }
    JsonNode? Setting(string settingName) => settings.GetValueOrDefault(settingName);

    Assert(IsText(Setting("Supabase__PublishableKey")?["secretRef"], "publishable-key"), $"{name} provider key");
    Assert(Text(Setting("Deployment__ServiceCredentialVersion")?["value"]).Length > 0, $"{name} credential rotation");
    if (frontend) {
        Assert(IsText(ingress?["stickySessions"]?["affinity"], "sticky"), "frontend session affinity");
        foreach (string api in apis) {
            Assert(Text(Setting($"Services__{api}")?["value"]).Contains($"https://traveltracker-{api}.internal.", StringComparison.OrdinalIgnoreCase), $"{api} internal origin");
        }
        return;
    }
    Assert(IsText(Setting($"ConnectionStrings__{name}")?["secretRef"], "database") &&
        IsText(Setting("Database__ApplyMigrations")?["value"], "false") &&
        IsText(Setting("Database__SeedExamples")?["value"], "false"), $"{name} database configuration");
    Assert(secrets.Contains("database-certificate") && IsText(containerTemplate?["volumes"]?[0]?["secrets"]?[0]?["path"], "supabase.crt") &&
        IsText(container?["volumeMounts"]?[0]?["mountPath"], "/app/certs"), $"{name} certificate mount");
    if (name != "users") {
        Assert(secrets.Contains("users-token") && secrets.Contains("service-password"), $"{name} service credentials");
    }
}
