#:property PublishAot=false

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

// fails when a tracked appsettings or launchSettings file holds credential material.
// usage: dotnet run --file scripts/TestTrackedConfiguration.cs
Regex sensitiveContainer = new(@"(?:^|:)(?:ConnectionStrings|Secrets)(?:$|:)", RegexOptions.IgnoreCase);
Regex sensitiveName = new(@"(?:Password|Secret|PrivateKey|AccessToken|ServiceToken|ServiceRoleKey|ApiKey|ServiceEmail)$", RegexOptions.IgnoreCase);
Regex credentialContent = new(
    @"-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----|\bsb_secret_|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|[a-z][a-z0-9+.-]*://[^/\s?#]+:[^/\s?#]+@",
    RegexOptions.IgnoreCase);
JsonDocumentOptions lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

ProcessStartInfo listFiles = new("git") { RedirectStandardOutput = true, RedirectStandardError = true };
listFiles.ArgumentList.Add("ls-files");
listFiles.ArgumentList.Add("--");
listFiles.ArgumentList.Add(":(icase,glob)**/appsettings*.json");
listFiles.ArgumentList.Add(":(icase,glob)**/launchSettings.json");
using Process process = Process.Start(listFiles) ?? throw new InvalidOperationException("Could not start git.");
Task<string> errorOutput = process.StandardError.ReadToEndAsync();
string[] files = (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
await process.WaitForExitAsync();
if (process.ExitCode != 0 || files.Length == 0) {
    Console.Error.WriteLine($"Could not locate tracked application configuration. {await errorOutput}");
    return 1;
}

int failures = 0;
foreach (string file in files) {
    JsonDocument document;
    try {
        document = JsonDocument.Parse(File.ReadAllText(file), lenient);
    } catch (JsonException exception) {
        Console.Error.WriteLine($"Could not parse tracked configuration: {file}. {exception.Message}");
        return 1;
    }
    using (document) {
        if (FindCredential(document.RootElement, "") is { } setting) {
            Console.Error.WriteLine($"Credential material in tracked configuration: {file} ({setting}). Supply credentials at runtime.");
            failures++;
        }
    }
}

if (failures > 0) {
    return 1;
}
Console.WriteLine($"Checked {files.Length} tracked application configuration files.");
return 0;

// returns the setting path of the first credential found under the element, or null
string? FindCredential(JsonElement element, string setting){
    switch (element.ValueKind) {
        case JsonValueKind.Object:
            foreach (JsonProperty property in element.EnumerateObject()) {
                if (FindCredential(property.Value, $"{setting}:{property.Name.Replace("__", ":")}") is { } found) {
                    return found;
                }
            }
            return null;
        case JsonValueKind.Array:
            foreach (JsonElement item in element.EnumerateArray()) {
                if (FindCredential(item, setting) is { } found) {
                    return found;
                }
            }
            return null;
        case JsonValueKind.Null:
        case JsonValueKind.Undefined:
            return null;
        default:
            string value = element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.GetRawText();
            if (string.IsNullOrWhiteSpace(value)) {
                return null;
            }
            bool sensitiveSetting = sensitiveContainer.IsMatch(setting) || sensitiveName.IsMatch(setting);
            return sensitiveSetting || credentialContent.IsMatch(value) ? setting : null;
    }
}
