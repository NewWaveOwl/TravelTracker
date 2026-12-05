using System.Text.Json;

internal static class AzureDeploymentMode
{
    public const string Tag = "traveltracker-deployment-mode";
    public const string ApiVersion = "2026-07-01";

    public static bool AllowsLegacyDeployment(string? mode) => mode is null or "legacy";

    /**
     * Verifies the requested credentials target the provider and service account already configured in Azure.
     * @param app The projected metadata for a live legacy application.
     * @param service The owning application name from the deployment plan.
     * @param provider The configured Supabase origin.
     * @param email The verified service account login.
     * @param subject The verified service account subject.
     * @param secretNames The names the refresh will update.
     * @return True when rotating credentials can preserve the live configuration.
     */
    public static bool MatchesRefreshConfiguration(JsonElement app, string service, string provider, string email, string subject,
        IEnumerable<string> secretNames)
    {
        var currentSecrets = app.GetProperty("secretNames");
        if (currentSecrets.ValueKind != JsonValueKind.Array || !Matches("provider", provider, StringComparison.OrdinalIgnoreCase) ||
            !secretNames.ToHashSet(StringComparer.Ordinal).SetEquals(currentSecrets.EnumerateArray().Select(secret => secret.GetString() ?? "")))
            return false;
        return service switch
        {
            "Frontend" => true,
            "Users" => Matches("subject", subject, StringComparison.OrdinalIgnoreCase),
            _ => Matches("email", email, StringComparison.OrdinalIgnoreCase)
        };

        bool Matches(string field, string expected, StringComparison comparison)
        {
            var value = app.GetProperty(field);
            return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1 &&
                string.Equals(value[0].GetString()?.TrimEnd('/'), expected, comparison);
        }
    }

    /**
     * Selects only the live metadata needed to recognize the legacy Bicep applications.
     * App templates also distinguish an Aspire rollout started without the group tag.
     */
    public const string InventoryQuery = "{next:nextLink,apps:value[].{name:name,state:properties.provisioningState," +
        "latest:properties.latestRevisionName,ready:properties.latestReadyRevisionName,mode:properties.configuration.activeRevisionsMode," +
        "images:properties.template.containers[].image,probes:properties.template.containers[].probes[] | [?type=='Readiness'].httpGet.path," +
        "provider:properties.template.containers[].env[] | [?name=='Supabase__Url'].value," +
        "email:properties.template.containers[].env[] | [?name=='Supabase__ServiceEmail'].value," +
        "subject:properties.template.containers[].env[] | [?name=='UsersAccess__AllowedServiceSubjects__0'].value," +
        "secretNames:properties.configuration.secrets[].name}}";

    /**
     * Reads a complete, stable legacy deployment from the Azure inventory.
     * @param inventory The projected Azure Container Apps list response.
     * @param legacyImages The expected app names and legacy registry/repository prefixes.
     * @return Active revisions by app name, empty for a fresh group, or null for a mixed or unrecognized deployment.
     */
    public static Dictionary<string, string>? ReadLegacyRevisions(JsonElement inventory, IReadOnlyDictionary<string, string> legacyImages)
    {
        if (inventory.GetProperty("next").ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException("Azure returned an incomplete Container Apps inventory.");

        var revisions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var app in inventory.GetProperty("apps").EnumerateArray())
        {
            var name = app.GetProperty("name").GetString();
            if (name is null || !legacyImages.TryGetValue(name, out var repository))
                continue;

            var revision = app.GetProperty("latest").GetString();
            var images = app.GetProperty("images");
            var probes = app.GetProperty("probes");
            var legacyPath = name.EndsWith("-frontend", StringComparison.Ordinal) ? "/" : "/health";
            if (app.GetProperty("state").GetString() != "Succeeded" ||
                app.GetProperty("mode").GetString() != "Single" ||
                string.IsNullOrWhiteSpace(revision) || revision != app.GetProperty("ready").GetString() ||
                images.ValueKind != JsonValueKind.Array || images.GetArrayLength() != 1 ||
                images[0].GetString()?.StartsWith(repository, StringComparison.OrdinalIgnoreCase) != true ||
                probes.ValueKind != JsonValueKind.Array || probes.GetArrayLength() != 1 || probes[0].GetString() != legacyPath)
                return null;

            revisions.Add(name, revision);
        }

        return revisions.Count == 0 || revisions.Count == legacyImages.Count ? revisions : null;
    }
}
