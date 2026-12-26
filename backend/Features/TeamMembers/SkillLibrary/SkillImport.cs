using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Runner;

namespace AgentStudio.TeamMembers;

internal sealed record SkillImportRequest(byte[] Archive, bool DryRun = true, string? Trust = null)
{
    internal WorkspaceSkillRefusal? Validate()
    {
        if (Trust != "local" && (!DryRun || Trust is not null))
            return new(400, "skill-trust-required", "Confirm local trust before importing.");
        return Archive.Length > SkillImport.MaxBytes ? SkillImport.Limit() : null;
    }
}

internal sealed record SkillImportEntry(string Id, string Version, string ContentDigest, bool DigestVerified,
    string? Replaces, string? InstalledVersion, IReadOnlyList<string> ConflictsWith, string? Conflict, string? Status);

internal sealed record SkillImportResponse(bool DryRun, string ArchiveSha256, IReadOnlyList<SkillImportEntry> Packages,
    string? ChangeRecordId);

internal sealed record SkillImportPackage(InstalledSkillPackage Package, WorkspaceSkillCandidate Candidate);

/// <summary>Validate the export and plan local adoption. Archive paths are lookup keys only.</summary>
internal static class SkillImport
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int MaxFiles = 200;
    internal const string Invalid = "invalid-skill-archive";
    internal const string TooLarge = "skill-archive-too-large";
    internal const string Mismatch = "skill-hash-mismatch";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Preview the same conflicts that block acceptance against this installation snapshot.</summary>
    internal static (IReadOnlyList<SkillImportEntry> Entries, WorkspaceSkillRefusal? Refusal) Plan(
        IReadOnlyList<SkillImportPackage> packages, IReadOnlyList<InstalledSkillPackage> product,
        IReadOnlyList<InstalledSkillPackage> active, IReadOnlySet<(string Id, string Version)> stored,
        bool dryRun, bool historyAvailable)
    {
        var installed = product.Concat(active).ToArray();
        var installedIds = installed.Select(item => item.Sidecar?.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var combined = active.Concat(packages.Select(item => item.Package)).ToArray();
        var entries = new List<SkillImportEntry>();
        foreach (var package in packages)
        {
            var sidecar = package.Candidate.Sidecar;
            var current = installed.FirstOrDefault(other => other.Sidecar?.Id == sidecar.Id);
            var conflict = WorkspaceSkillUpload.Conflict(sidecar, product, combined)?.Error;
            if (conflict is null && stored.Contains((sidecar.Id, sidecar.Version)))
                conflict = WorkspaceSkillUpload.VersionExists;
            var conflictsWith = SkillCatalogue.ConflictsOf(product.Concat(combined), sidecar.Id)
                .Where(installedIds.Contains).ToArray();
            entries.Add(new(sidecar.Id, sidecar.Version, SkillExport.ContentDigest(package.Package.Bundle!), true,
                sidecar.Replaces, current?.Sidecar?.Version, conflictsWith, conflict, dryRun ? null : "candidate"));
        }
        if (dryRun) return (entries, null);
        if (entries.FirstOrDefault(entry => entry.Conflict is not null) is { } blocked)
            return (entries, new(409, blocked.Conflict!, $"Resolve the conflict for {blocked.Id} before importing."));
        if (!historyAvailable)
            return (entries, new(503, "skill-history-unavailable", "Import requires a workspace change history."));
        return (entries, null);
    }

    internal static (IReadOnlyList<SkillImportPackage>? Packages, WorkspaceSkillRefusal? Refusal) Check(SkillImportRequest request)
    {
        if (request.Validate() is { } invalid) return (null, invalid);
        var bytes = request.Archive;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxFiles) return (null, Limit());
            var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var remaining = MaxBytes;
            foreach (var entry in zip.Entries)
            {
                var type = (entry.ExternalAttributes >> 16) & 0xF000;
                if (type is not (0 or 0x8000) || (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                    || !SkillSidecarValidator.IsPackagePath(entry.FullName) || entries.ContainsKey(entry.FullName))
                    return (null, Bad("Expected unique, contained regular files."));
                if (entry.Length > remaining || entry.Length < 0) return (null, Limit());
                var content = new byte[(int)entry.Length];
                using var input = entry.Open();
                input.ReadExactly(content);
                if (input.ReadByte() != -1) return (null, Bad("An entry exceeds its declared length."));
                entries.Add(entry.FullName, content);
                remaining -= content.Length;
            }
            // Only exact ordinal matches are valid in the manifest, even on a case-insensitive host.
            return Validate(entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or DecoderFallbackException
            or OverflowException or InvalidOperationException)
        {
            return (null, Bad("Unreadable ZIP, manifest or package content."));
        }
    }

    private static (IReadOnlyList<SkillImportPackage>?, WorkspaceSkillRefusal?) Validate(Dictionary<string, byte[]> entries)
    {
        if (!entries.Remove(SkillExport.ManifestName, out var json)
            || JsonSerializer.Deserialize<SkillExportManifest>(json, Json) is not { Skills.Count: > 0 } manifest
            || manifest.FormatVersion != SkillExport.FormatVersion)
            return (null, Bad("Expected a version 1 export manifest."));

        var packages = new List<SkillImportPackage>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in manifest.Skills)
        {
            if (skill is null || !ids.Add(skill.Id) || !SkillSidecarValidator.IsPackagePath(skill.Package)
                || skill.Package.Length > WorkspaceSkillUpload.MaxPathLength
                || !folders.Add(skill.Package) || skill.Source.Kind is not (SkillExportSource.Product or "workspace")
                || skill.Source.Kind == "workspace" && string.IsNullOrWhiteSpace(skill.Source.WorkspaceId)
                || skill.ChangeRecordIds.Any(string.IsNullOrWhiteSpace))
                return (null, Bad("Invalid or duplicate package metadata."));
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in skill.Files)
            {
                if (file is null || string.IsNullOrEmpty(file.Path) || file.Path.Length > WorkspaceSkillUpload.MaxPathLength
                    || !SkillSidecarValidator.IsPackagePath(file.Path)
                    || file.Path.Split('/').Any(segment => segment.EndsWith('.') || segment.EndsWith(' '))
                    || !entries.Remove(skill.Package + "/" + file.Path, out var content))
                    return (null, Bad("A file path is invalid, repeated or missing."));
                if (file.Size != content.Length || file.Sha256 != Convert.ToHexStringLower(SHA256.HashData(content)))
                    return (null, HashFailure());
                if (directories.Contains(file.Path) || files.ContainsKey(file.Path)) return (null, Bad("A file is also a directory."));
                for (var slash = file.Path.IndexOf('/'); slash >= 0; slash = file.Path.IndexOf('/', slash + 1))
                {
                    var prefix = file.Path[..slash];
                    if (files.ContainsKey(prefix)) return (null, Bad("A file is also a directory."));
                    directories.Add(prefix);
                }
                files.Add(file.Path, content);
            }
            files = new(files, StringComparer.Ordinal);
            var package = SkillCatalogue.LoadPackage(skill.Package, path =>
                files.TryGetValue(path[(skill.Package.Length + 1)..], out var content) ? Decode(content) : null);
            if (package is not { Error: null, Sidecar: { } sidecar, Bundle: { } bundle }
                || sidecar.Id != skill.Id || sidecar.Version != skill.Version
                || !sidecar.RequiredSkills.SequenceEqual(skill.Requires)
                || sidecar.Id.Length > WorkspaceSkillUpload.MaxPathLength
                || sidecar.Version.Length > WorkspaceSkillUpload.MaxPathLength
                || !SkillVersionRange.Satisfies(sidecar.Version, sidecar.Version))
                return (null, Bad("Package identity, instructions or requirements disagree with the manifest."));
            if (SkillExport.ContentDigest(bundle) != skill.ContentDigest) return (null, HashFailure());
            packages.Add(new(package, new(sidecar, files, WorkspaceSkillUpload.Digest(files))));
        }

        var valid = SkillCatalogue.ValidateRelations(packages.Select(item => item.Package).ToArray());
        if (entries.Count != 0 || !RoleSkillValidator.IsVersion(manifest.Version)
            || SkillExport.Closure(valid, manifest.Skill, manifest.Version)?.Count != packages.Count)
            return (null, Bad("Expected exactly the exported skill, its requirements and their listed files."));
        return (packages.OrderByDescending(item => item.Candidate.Sidecar.Id == manifest.Skill).ToArray(), null);
    }

    private static string Decode(byte[] content)
    {
        var text = new UTF8Encoding(false, true).GetString(content);
        return text.StartsWith('\uFEFF') ? text[1..] : text;
    }

    internal static WorkspaceSkillRefusal Limit() =>
        new(400, TooLarge, "A skill archive holds at most 2 MiB and 200 files including the manifest.");

    private static WorkspaceSkillRefusal Bad(string message) => new(400, Invalid, message);
    private static WorkspaceSkillRefusal HashFailure() => new(400, Mismatch, "A file size, SHA-256 or content digest differs.");
}
