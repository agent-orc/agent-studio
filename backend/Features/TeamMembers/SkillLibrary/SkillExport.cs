using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Runner;

namespace AgentStudio.TeamMembers;

/// <summary>Where an exported skill version comes from: the product build or a workspace.</summary>
public sealed record SkillExportSource(string Kind, string? Commit, string? WorkspaceId = null)
{
    internal const string Product = "product";
}

/// <summary>One exported file of a package, relative to the package folder.</summary>
public sealed record SkillExportFileEntry(string Path, string Sha256, long Size);

/// <summary>One skill of the exported closure.</summary>
public sealed record SkillExportSkill(string Id, string Version, string Package, string ContentDigest,
    IReadOnlyList<SkillRequirementV1> Requires, SkillExportSource Source, IReadOnlyList<string> ChangeRecordIds,
    IReadOnlyList<SkillExportFileEntry> Files);

/// <summary>The <c>manifest.json</c> of a skill export archive (AGT-5268).</summary>
public sealed record SkillExportManifest(int FormatVersion, string Skill, string Version, IReadOnlyList<SkillExportSkill> Skills);

/// <summary>
/// AGT-5268: exports one skill package version with the packages it requires as a
/// deterministic zip. The archive holds only package files and <c>manifest.json</c>;
/// usage, receipts, cards, pins and credentials are never read. Entries are sorted
/// ordinally and carry a fixed timestamp, so the same versions give the same bytes.
/// </summary>
internal static class SkillExport
{
    internal const int FormatVersion = 1;
    internal const string ManifestName = "manifest.json";
    internal const string ContentType = "application/zip";

    /// <summary>The earliest time a zip entry can hold; every entry carries it.</summary>
    internal static readonly DateTimeOffset EntryTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The valid package of <paramref name="skillId"/> and every package it requires,
    /// directly or through another requirement, ordered by id. Null when the id has no
    /// valid installed package, the requested version is not the installed one, or a
    /// requirement has no valid package in range.
    /// </summary>
    internal static IReadOnlyList<InstalledSkillPackage>? Closure(IReadOnlyList<InstalledSkillPackage> catalogue,
        string skillId, string? version)
    {
        var valid = catalogue.Where(package => package is { Error: null, Sidecar: not null })
            .GroupBy(package => package.Sidecar!.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        if (!valid.TryGetValue(skillId, out var root)) return null;
        if (version is not null && !string.Equals(root.Sidecar!.Version, version, StringComparison.Ordinal)) return null;

        var closure = new Dictionary<string, InstalledSkillPackage>(StringComparer.Ordinal) { [skillId] = root };
        var pending = new Queue<InstalledSkillPackage>([root]);
        while (pending.TryDequeue(out var dependent))
        {
            foreach (var requirement in dependent.Sidecar!.RequiredSkills)
            {
                if (closure.ContainsKey(requirement.Id)) continue;
                if (!valid.TryGetValue(requirement.Id, out var required)
                    || !SkillVersionRange.Satisfies(requirement.Version, required.Sidecar!.Version)) return null;
                closure[requirement.Id] = required;
                pending.Enqueue(required);
            }
        }
        return closure.Values.OrderBy(package => package.Sidecar!.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The <c>sha256:</c> digest of the delivered text, as in version sets and change records.</summary>
    internal static string ContentDigest(string bundle) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bundle)));

    /// <summary>
    /// Builds the archive of <paramref name="skillId"/> and its manifest. <paramref name="files"/> answers the files of a
    /// package folder and <paramref name="changeRecords"/> the change record ids that made a
    /// skill id and content digest current.
    /// </summary>
    internal static (byte[] Archive, SkillExportManifest Manifest) Build(string skillId,
        IReadOnlyList<InstalledSkillPackage> closure, Func<string, IReadOnlyList<SkillPackageFile>> files, SkillExportSource source,
        Func<string, string, IReadOnlyList<string>> changeRecords)
    {
        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var skills = new List<SkillExportSkill>();
        foreach (var package in closure)
        {
            var sidecar = package.Sidecar!;
            var digest = ContentDigest(package.Bundle!);
            var packageFiles = files(package.Package).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            foreach (var file in packageFiles) entries.Add(package.Package + "/" + file.Path, file.Content);
            skills.Add(new(sidecar.Id, sidecar.Version, package.Package, digest, sidecar.RequiredSkills, source,
                changeRecords(sidecar.Id, digest).Order(StringComparer.Ordinal).ToArray(),
                packageFiles.Select(file => new SkillExportFileEntry(file.Path,
                    Convert.ToHexStringLower(SHA256.HashData(file.Content)), file.Content.LongLength)).ToArray()));
        }
        var manifest = new SkillExportManifest(FormatVersion, skillId,
            skills.Single(skill => skill.Id == skillId).Version, skills);
        entries.Add(ManifestName, JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson));
        return (Zip(entries), manifest);
    }

    private static byte[] Zip(SortedDictionary<string, byte[]> entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = EntryTime;
                using var stream = entry.Open();
                stream.Write(content);
            }
        }
        return buffer.ToArray();
    }
}
