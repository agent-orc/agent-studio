using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AgentStudio.Git;
using AgentStudio.Review;

namespace AgentStudio.Gates;

/// <summary>Package versions from the two immutable trees of a gate diff.</summary>
public sealed record PackageVersionChanges(IReadOnlyList<string> Paths, IReadOnlyList<string> Reasons, bool Uncertain)
{
    internal bool RequiresVerification => Uncertain || Paths.Count > 0;

    internal static PackageVersionChanges None { get; } = new([], [], false);

    internal static PackageVersionChanges Read(string repository, string? baseline, string? subject,
        IReadOnlyList<string>? changedPaths)
    {
        var paths = (changedPaths ?? []).Select(path => path.Replace('\\', '/'))
            .Where(IsManifest).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) return None;
        if (!ReviewSubjectStore.IsValidResultSha(baseline) || !ReviewSubjectStore.IsValidResultSha(subject))
            return new([], ["package version comparison unavailable: immutable diff revisions are missing"], true);

        var before = GitService.ReadTextFilesAtRevision(repository, baseline!, paths);
        var after = GitService.ReadTextFilesAtRevision(repository, subject!, paths);
        if (before.Failure is not null || after.Failure is not null)
            return new([], ["package version comparison unavailable: " + (before.Failure ?? after.Failure)], true);

        return Compare(paths, before.Files, after.Files);
    }

    internal static PackageVersionChanges Compare(IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after)
    {
        var impacted = new List<string>();
        var reasons = new List<string>();
        var uncertain = false;
        foreach (var path in paths)
        {
            var oldText = before[path];
            var newText = after[path];
            if (oldText == newText)
            {
                if (oldText is null)
                {
                    uncertain = true;
                    reasons.Add($"package version comparison unavailable in {path}: manifest missing from both revisions");
                }
                continue;
            }

            try
            {
                var oldVersions = Versions(path, oldText, out var oldProject);
                var newVersions = Versions(path, newText, out var newProject);
                var changes = oldVersions.Keys.Union(newVersions.Keys).OrderBy(key => key.Location, StringComparer.Ordinal)
                    .ThenBy(key => key.Package, StringComparer.Ordinal)
                    .Select(key => (key.Package, Old: oldVersions.GetValueOrDefault(key), New: newVersions.GetValueOrDefault(key)))
                    .Where(change => change.Old != change.New).ToArray();
                if (changes.Length == 0) continue;
                impacted.Add(path);
                reasons.AddRange(changes.Select(change =>
                    $"package version changed: {change.Package} {change.Old ?? "(absent)"} -> {change.New ?? "(absent)"} in {path}"));
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && !XNode.DeepEquals(oldProject, newProject))
                {
                    uncertain = true;
                    reasons.Add($"package consumers cannot be determined from the unchanged project graph in {path}: other project content changed");
                }
            }
            catch (Exception exception) when (exception is JsonException or XmlException or InvalidDataException)
            {
                uncertain = true;
                reasons.Add($"package version comparison unavailable in {path}: {exception.Message}");
            }
        }

        return new(impacted, reasons.Distinct(StringComparer.Ordinal).ToArray(), uncertain);
    }

    private static bool IsManifest(string path)
        => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path) is "Directory.Packages.props" or "Directory.Build.props"
                or "packages.lock.json" or "package.json" or "package-lock.json";

    private readonly record struct Entry(string Location, string Package);

    private static Dictionary<Entry, string> Versions(string path, string? content, out XElement? project)
    {
        var versions = new Dictionary<Entry, string>();
        project = null;
        if (content is null) return versions;
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            project = XElement.Parse(content);
            foreach (var item in project.Descendants()
                         .Where(item => item.Name.LocalName is "PackageReference" or "PackageVersion"))
            {
                var package = (string?)item.Attribute("Include") ?? (string?)item.Attribute("Update");
                if (package is null) continue;
                var conditions = string.Join("\n", item.AncestorsAndSelf().Select(node => (string?)node.Attribute("Condition")));
                foreach (var name in new[] { "Version", "VersionOverride" })
                {
                    if (item.Attribute(name) is { } attribute)
                    {
                        Add(versions, new Entry(item.Name.LocalName + name + conditions, package), attribute.Value.Trim());
                        attribute.Remove();
                    }
                    foreach (var element in item.Elements(item.Name.Namespace + name).ToArray())
                    {
                        Add(versions, new Entry(item.Name.LocalName + name + conditions + (string?)element.Attribute("Condition"),
                            package), element.Value.Trim());
                        element.Remove();
                    }
                }
            }
            return versions;
        }

        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (Path.GetFileName(path) == "packages.lock.json")
        {
            foreach (var framework in Properties(root, "dependencies"))
                foreach (var package in ObjectProperties(framework.Value))
                    if (Property(package.Value, "resolved") is { } resolved)
                        Add(versions, new Entry(framework.Name, package.Name), StringValue(resolved));
        }
        else if (Path.GetFileName(path) == "package.json")
            ReadNpmDeclarations(root, versions);
        else if (Property(root, "packages") is { } packages)
        {
            foreach (var package in ObjectProperties(packages))
            {
                if (package.Name.Length == 0) ReadNpmDeclarations(package.Value, versions);
                else if (Property(package.Value, "version") is { } version)
                {
                    const string marker = "node_modules/";
                    var segment = package.Name.LastIndexOf(marker, StringComparison.Ordinal);
                    var name = segment < 0 ? package.Name : package.Name[(segment + marker.Length)..];
                    Add(versions, new Entry(package.Name, name), StringValue(version));
                }
            }
        }
        else ReadLegacyNpmLock(root, "", versions);

        return versions;
    }

    private static void ReadNpmDeclarations(JsonElement root, Dictionary<Entry, string> versions)
    {
        foreach (var kind in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
            foreach (var package in Properties(root, kind))
                Add(versions, new Entry(kind, package.Name), StringValue(package.Value));
    }

    private static void ReadLegacyNpmLock(JsonElement root, string parent, Dictionary<Entry, string> versions)
    {
        foreach (var package in Properties(root, "dependencies"))
        {
            var location = parent + "/" + package.Name;
            if (Property(package.Value, "version") is { } version)
                Add(versions, new Entry(location, package.Name), StringValue(version));
            ReadLegacyNpmLock(package.Value, location, versions);
        }
    }

    private static JsonElement? Property(JsonElement value, string name)
        => value.ValueKind != JsonValueKind.Object ? throw new InvalidDataException("Expected a JSON object.")
            : value.TryGetProperty(name, out var property) ? property : null;

    private static IEnumerable<JsonProperty> Properties(JsonElement value, string name)
        => Property(value, name) is { } property ? ObjectProperties(property) : [];

    private static JsonElement.ObjectEnumerator ObjectProperties(JsonElement value)
        => value.ValueKind == JsonValueKind.Object ? value.EnumerateObject()
            : throw new InvalidDataException("Expected a JSON object.");

    private static string StringValue(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new InvalidDataException("Expected a package version string.");

    private static void Add(Dictionary<Entry, string> versions, Entry entry, string version)
    {
        if (!versions.TryAdd(entry, version) && versions[entry] != version)
            throw new InvalidDataException($"Ambiguous versions for {entry.Package}.");
    }
}
