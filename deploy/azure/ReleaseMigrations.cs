using System.Text.RegularExpressions;

internal static class ReleaseMigrations
{
    /**
     * Reads the migration IDs declared to EF Core in generated or hand-written migrations.
     * @param directory The service's migration source directory.
     * @return All declared migration IDs in the release.
     */
    public static HashSet<string> Read(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), """\[\s*Migration(?:Attribute)?\s*\(\s*"([^"]+)"\s*\)\s*\]"""))
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
}
