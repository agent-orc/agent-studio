using System.Reflection;
using System.Text;
using System.Text.Json;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

internal sealed record InstalledSkillPackage(string Package, SkillSidecarV1? Sidecar,
    string? MainText, string? Bundle, string? Error)
{
    /// <summary>
    /// <see cref="SkillCatalogue.ProductScope"/> for packages embedded in this installation,
    /// <see cref="SkillCatalogue.WorkspaceScope"/> for packages stored for one workspace (AGT-5259).
    /// </summary>
    public string Scope { get; init; } = SkillCatalogue.ProductScope;

    internal string? ReleaseStatus { get; init; }

    /// <summary>The product skill id a valid workspace package is delivered instead of, or null.</summary>
    internal string? Replacing => Scope == SkillCatalogue.WorkspaceScope && Error is null ? Sidecar?.Replaces : null;
}

/// <summary>A file of an installed package folder, with its path relative to the folder.</summary>
internal sealed record SkillPackageFile(string Path, byte[] Content);

/// <summary>Discovers and validates the packages embedded in this installation.</summary>
internal static class SkillCatalogue
{
    internal const string DuplicateId = "duplicate-skill-id";
    internal const string DependencyMissing = "skill-dependency-missing";
    internal const string DependencyCycle = "skill-dependency-cycle";
    internal const string IdTaken = "skill-id-taken";
    internal const string ReplacesWorkspaceOnly = "skill-replaces-workspace-only";
    internal const string ProductScope = "product";
    internal const string WorkspaceScope = "workspace";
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
        return ValidateRelations(packages.Select(package => package.Sidecar is { } sidecar && duplicates.Contains(sidecar.Id)
            ? package with { Error = DuplicateId }
            : package is { Error: null, Sidecar.Replaces: not null }
                ? package with { Error = $"{ReplacesWorkspaceOnly}: only a workspace package can replace a product skill." }
                : package).ToArray());
    }

    /// <summary>
    /// AGT-5259: the catalogue of runs in one workspace's projects, the product packages
    /// followed by that workspace's packages. A workspace package whose id a product
    /// package also uses has the error <c>skill-id-taken</c>, so an equal name never
    /// shadows a product skill; replacement needs <c>replaces</c>. Relations are checked
    /// over the merged set, so a workspace package can require a product package.
    /// </summary>
    internal static IReadOnlyList<InstalledSkillPackage> Merge(IReadOnlyList<InstalledSkillPackage> product,
        IEnumerable<InstalledSkillPackage> workspace)
    {
        var productIds = product.Select(package => package.Sidecar?.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var added = workspace.Select(package => package.Scope == WorkspaceScope && package.Error is null
                && package.Sidecar is { } sidecar && productIds.Contains(sidecar.Id)
                ? package with { Error = $"{IdTaken}: a product skill already uses {sidecar.Id}; declare replaces with another id." }
                : package).ToArray();
        return added.Length == 0 ? product : ValidateRelations([.. product, .. added]);
    }

    /// <summary>
    /// True when the catalogue refused the package as a whole: run selection
    /// skips it. Packages with a valid sidecar but missing content stay
    /// candidates and record <c>source-missing</c>. A workspace package with
    /// any error is rejected: its upload stored complete content, so an
    /// error means the stored package can no longer be read.
    /// </summary>
    internal static bool IsRejected(InstalledSkillPackage package) => package.Error is { } error
        && (error == DuplicateId || error.StartsWith(DependencyMissing, StringComparison.Ordinal)
            || error.StartsWith(DependencyCycle, StringComparison.Ordinal)
            || error.StartsWith(IdTaken, StringComparison.Ordinal)
            || error.StartsWith(ReplacesWorkspaceOnly, StringComparison.Ordinal)
            || package.Scope == WorkspaceScope);

    /// <summary>
    /// Rejects every package on a <c>requires</c> cycle and every package whose
    /// requirement no valid package provides in range for all of its roles.
    /// A requirement on a rejected package is missing, so rejection follows
    /// the dependency chain.
    /// </summary>
    internal static IReadOnlyList<InstalledSkillPackage> ValidateRelations(IReadOnlyList<InstalledSkillPackage> packages)
    {
        var result = packages.ToArray();
        var valid = Enumerable.Range(0, result.Length)
            .Where(index => result[index] is { Error: null, Sidecar: not null })
            .ToDictionary(index => result[index].Sidecar!.Id, StringComparer.Ordinal);

        foreach (var (id, index) in valid)
        {
            if (Reaches(id, id, valid, result, []))
                result[index] = result[index] with { Error = $"{DependencyCycle}: {id} requires itself through its dependencies." };
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var index in valid.Values.Where(index => result[index].Error is null))
            {
                var sidecar = result[index].Sidecar!;
                foreach (var requirement in sidecar.RequiredSkills)
                {
                    var provider = valid.TryGetValue(requirement.Id, out var target) && result[target].Error is null
                        ? result[target].Sidecar : null;
                    var problem = provider is null || !SkillVersionRange.Satisfies(requirement.Version, provider.Version)
                        ? $"no valid installed package provides {requirement.Id} {requirement.Version}."
                        : sidecar.Roles.FirstOrDefault(role => !provider.Roles.Contains(role, StringComparer.Ordinal)) is { } role
                            ? $"{requirement.Id} does not list role {role}."
                            : null;
                    if (problem is null) continue;
                    result[index] = result[index] with { Error = $"{DependencyMissing}: {problem}" };
                    changed = true;
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// The ids that conflict with <paramref name="id"/>: those it declares and
    /// those whose packages declare it. A conflict holds in both directions.
    /// </summary>
    internal static IReadOnlyList<string> ConflictsOf(IEnumerable<InstalledSkillPackage> packages, string id) =>
        packages.Select(package => package.Sidecar).OfType<SkillSidecarV1>()
            .SelectMany(sidecar => sidecar.Id == id ? sidecar.ConflictingSkills
                : sidecar.ConflictingSkills.Contains(id, StringComparer.Ordinal) ? [sidecar.Id] : [])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static bool Reaches(string from, string target, IReadOnlyDictionary<string, int> valid,
        IReadOnlyList<InstalledSkillPackage> packages, HashSet<string> visited)
    {
        if (!valid.TryGetValue(from, out var index)) return false;
        foreach (var requirement in packages[index].Sidecar!.RequiredSkills)
        {
            if (requirement.Id == target) return true;
            if (visited.Add(requirement.Id) && Reaches(requirement.Id, target, valid, packages, visited)) return true;
        }
        return false;
    }

    internal static InstalledSkillPackage LoadPackage(string folder, Func<string, string?> read)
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

    /// <summary>
    /// The embedded files of one package folder, ordered by path. Files of a package folder
    /// nested inside it belong to that package. <c>scripts/</c> and <c>tests/</c> subtrees
    /// are never embedded.
    /// </summary>
    internal static IReadOnlyList<SkillPackageFile> PackageFiles(string package) =>
        PackageFiles(typeof(SkillCatalogue).Assembly, package);

    internal static IReadOnlyList<SkillPackageFile> PackageFiles(Assembly assembly, string package)
    {
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal))
            .ToDictionary(name => name[Prefix.Length..].Replace('\\', '/'), StringComparer.Ordinal);
        var nested = resources.Keys.Where(path => path.EndsWith(SidecarSuffix, StringComparison.Ordinal))
            .Select(path => path[..^SidecarSuffix.Length] + "/")
            .Where(folder => folder != package + "/" && folder.StartsWith(package + "/", StringComparison.Ordinal))
            .ToArray();
        return resources.Where(pair => pair.Key.StartsWith(package + "/", StringComparison.Ordinal)
                && !nested.Any(folder => pair.Key.StartsWith(folder, StringComparison.Ordinal)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new SkillPackageFile(pair.Key[(package.Length + 1)..], ReadBytes(assembly, pair.Value)))
            .ToArray();
    }

    private static byte[] ReadBytes(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded skill resource is missing: {name}");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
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
