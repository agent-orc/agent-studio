using System.Reflection;
using System.Text;
using System.Text.Json;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

internal sealed record InstalledSkillPackage(string Package, SkillSidecarV1? Sidecar,
    string? MainText, string? Bundle, string? Error);

/// <summary>Discovers and validates the packages embedded in this installation.</summary>
internal static class SkillCatalogue
{
    private const string Prefix = "RoleSkills.";
    private const string SidecarSuffix = "/skill.json";

    internal static IReadOnlyList<InstalledSkillPackage> Installed { get; } =
        Load(typeof(SkillCatalogue).Assembly);

    internal static IReadOnlyList<InstalledSkillPackage> Load(Assembly assembly)
    {
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal))
            .ToDictionary(name => name[Prefix.Length..].Replace('\\', '/'), StringComparer.Ordinal);
        string? Read(string path) => resources.TryGetValue(path, out var name) ? ReadResource(assembly, name) : null;

        var packages = resources.Keys.Where(path => path.EndsWith(SidecarSuffix, StringComparison.Ordinal))
            .Select(path => path[..^SidecarSuffix.Length])
            .Order(StringComparer.Ordinal)
            .Select(folder => LoadPackage(folder, Read)).ToArray();
        var duplicates = packages.Where(package => package.Sidecar is not null)
            .GroupBy(package => package.Sidecar!.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return packages.Select(package => package.Sidecar is { } sidecar && duplicates.Contains(sidecar.Id)
            ? package with { Error = "duplicate-skill-id" } : package).ToArray();
    }

    private static InstalledSkillPackage LoadPackage(string folder, Func<string, string?> read)
    {
        SkillSidecarV1 sidecar;
        try
        {
            sidecar = SkillSidecarValidator.Parse(read($"{folder}/skill.json") ?? "");
        }
        catch (JsonException ex)
        {
            return new(folder, null, null, null, ex.Message);
        }

        var main = read($"{folder}/SKILL.md");
        if (string.IsNullOrWhiteSpace(main))
            return new(folder, sidecar, main, null, "SKILL.md is missing or empty.");
        var bundle = new StringBuilder(main);
        foreach (var path in sidecar.DeliveryFiles)
        {
            var reference = read($"{folder}/{path}");
            if (reference is null)
                return new(folder, sidecar, main, null, $"Delivery file is missing: {path}");
            bundle.Append("\n\n## ").Append(path).Append("\n\n").Append(reference);
        }
        return new(folder, sidecar, main, bundle.ToString(), null);
    }

    internal static string? ReadDesignRules() => ReadResource(typeof(SkillCatalogue).Assembly, Prefix + "DesignRules");

    private static string? ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
