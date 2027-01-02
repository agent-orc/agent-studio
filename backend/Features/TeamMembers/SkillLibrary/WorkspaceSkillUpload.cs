using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Runner;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5259: the body of <c>POST /api/workspaces/{workspaceId}/skills</c>. <c>files</c> maps each
/// package-relative path to its UTF-8 text: <c>skill.json</c>, <c>SKILL.md</c> and every delivery file.
/// </summary>
public sealed record WorkspaceSkillUploadRequest(IReadOnlyDictionary<string, string>? Files);

/// <summary>A refused upload: the HTTP status, the typed error code and a message for the caller.</summary>
internal sealed record WorkspaceSkillRefusal(int Status, string Error, string Message);

/// <summary>A checked upload: the parsed sidecar, the files as bytes and the manifest digest.</summary>
internal sealed record WorkspaceSkillCandidate(SkillSidecarV1 Sidecar, IReadOnlyDictionary<string, byte[]> Files, string Digest);

/// <summary>
/// AGT-5259: pure rules of a workspace skill upload. A package holds only its sidecar, its
/// <c>SKILL.md</c> and the declared delivery files, at most <see cref="MaxBytes"/> in total,
/// under contained relative paths. Files are stored as prompt text and never executed.
/// </summary>
internal static class WorkspaceSkillUpload
{
    internal const int MaxBytes = 256 * 1024;
    internal const int MaxPathLength = 200;
    internal const string SidecarFile = "skill.json";
    internal const string MainFile = "SKILL.md";

    internal const string TooLarge = "skill-package-too-large";
    internal const string Invalid = "invalid-skill-package";
    internal const string PathInvalid = "skill-path-invalid";
    internal const string SidecarInvalid = "skill-sidecar-invalid";
    internal const string FileMissing = "skill-file-missing";
    internal const string FileUndeclared = "skill-file-undeclared";
    internal const string ReplacesUnknown = "skill-replaces-unknown";
    internal const string ReplacementTaken = "skill-replacement-taken";
    internal const string VersionExists = "skill-version-exists";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Parses a request body that the caller already bounded to <see cref="MaxBytes"/>.</summary>
    internal static (WorkspaceSkillUploadRequest? Request, WorkspaceSkillRefusal? Refusal) Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length > MaxBytes) return (null, TooLargeRefusal());
        try
        {
            return JsonSerializer.Deserialize<WorkspaceSkillUploadRequest>(body, Json) is { Files.Count: > 0 } request
                ? (request, null)
                : (null, new(400, Invalid, "The body is a JSON object whose files map paths to text."));
        }
        catch (JsonException)
        {
            return (null, new(400, Invalid, "The body is a JSON object whose files map paths to text."));
        }
    }

    /// <summary>
    /// Checks the files against the sidecar rules, the product catalogue and the other
    /// active packages of the workspace. <paramref name="active"/> holds the workspace's
    /// active packages, one per id.
    /// </summary>
    internal static (WorkspaceSkillCandidate? Candidate, WorkspaceSkillRefusal? Refusal) Check(
        WorkspaceSkillUploadRequest request, IReadOnlyList<InstalledSkillPackage> product,
        IReadOnlyList<InstalledSkillPackage> active)
    {
        var files = request.Files ?? new Dictionary<string, string>();
        if (files.Keys.FirstOrDefault(path => path.Length > MaxPathLength || !SkillSidecarValidator.IsPackagePath(path))
            is { } badPath)
            return (null, new(400, PathInvalid, $"File path {Quote(badPath)} is not a contained package-relative path."));
        if (files.Values.Any(text => text is null))
            return (null, new(400, Invalid, "Every file holds text."));
        var bytes = files.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value), StringComparer.Ordinal);
        if (bytes.Values.Sum(content => (long)content.Length) > MaxBytes) return (null, TooLargeRefusal());

        if (!files.TryGetValue(SidecarFile, out var sidecarText))
            return (null, new(400, FileMissing, "The package has no skill.json."));
        SkillSidecarV1 sidecar;
        try { sidecar = SkillSidecarValidator.Parse(sidecarText); }
        catch (JsonException ex) { return (null, new(400, SidecarInvalid, ex.Message)); }

        if (!files.TryGetValue(MainFile, out var main) || string.IsNullOrWhiteSpace(main))
            return (null, new(400, FileMissing, "SKILL.md is missing or empty."));
        if (sidecar.DeliveryFiles.FirstOrDefault(path => !files.ContainsKey(path)) is { } missing)
            return (null, new(400, FileMissing, $"Delivery file is missing: {missing}"));
        var declared = new HashSet<string>([SidecarFile, MainFile, .. sidecar.DeliveryFiles], StringComparer.Ordinal);
        if (files.Keys.FirstOrDefault(path => !declared.Contains(path)) is { } extra)
            return (null, new(400, FileUndeclared, $"File {extra} is not skill.json, SKILL.md or a declared delivery file."));

        var conflict = Conflict(sidecar, product, active);
        return conflict is null ? (new(sidecar, bytes, Digest(bytes)), null) : (null, conflict);
    }

    internal static WorkspaceSkillRefusal? Conflict(SkillSidecarV1 sidecar,
        IReadOnlyList<InstalledSkillPackage> product, IEnumerable<InstalledSkillPackage> active)
    {
        if (product.Any(package => package.Sidecar?.Id == sidecar.Id))
            return new(409, SkillCatalogue.IdTaken,
                $"A product skill already uses {sidecar.Id}. Use another id and declare replaces: {sidecar.Id}.");
        if (sidecar.Replaces is { } replaced)
        {
            if (!product.Any(package => package.Error is null && package.Sidecar?.Id == replaced))
                return new(400, ReplacesUnknown, $"replaces names {replaced}, which is no valid product skill.");
            if (active.FirstOrDefault(package => package.Sidecar is { } other && other.Id != sidecar.Id
                    && other.Replaces == replaced) is { } holder)
                return new(409, ReplacementTaken,
                    $"Workspace skill {holder.Sidecar!.Id} already replaces {replaced}. Retire it first.");
        }
        return null;
    }

    /// <summary>SHA-256 over the sorted manifest of paths and file digests; changed bytes change it.</summary>
    internal static string Digest(IReadOnlyDictionary<string, byte[]> files)
    {
        var manifest = new StringBuilder();
        foreach (var (path, content) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            manifest.Append(path).Append('\0').Append(Convert.ToHexStringLower(SHA256.HashData(content))).Append('\n');
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString())));
    }

    private static WorkspaceSkillRefusal TooLargeRefusal() =>
        new(400, TooLarge, $"A skill package holds at most {MaxBytes / 1024} KB.");

    private static string Quote(string path) => JsonSerializer.Serialize(path.Length > 80 ? path[..80] : path);
}
