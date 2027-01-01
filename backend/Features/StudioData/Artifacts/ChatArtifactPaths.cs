using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.StudioData;

/// <summary>
/// The <c>meta.json</c> of one immutable artifact version (AGT-5165). <see cref="Sha256"/> and
/// <see cref="Bytes"/> describe the UTF-8 bytes of the version's <c>index.html</c>.
/// </summary>
public sealed record ChatArtifactMeta(
    string Name,
    int Version,
    string Kind,
    string? OwnerMember,
    string TurnId,
    DateTime CreatedAt,
    string Sha256,
    long Bytes);

/// <summary>
/// Chat artifacts in the Studio data repository:
/// <c>workspaces/&lt;ws&gt;/projects/&lt;project&gt;/artifacts/&lt;name&gt;/v&lt;N&gt;/{index.html,meta.json}</c>.
/// </summary>
internal static class ChatArtifactPaths
{
    internal const string MetaFile = "meta.json";
    internal const int MaxVersion = 99_999;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    internal static string Folder(string workspace, string project) =>
        StudioProjectDataPaths.Project(workspace, project) + "/artifacts";

    internal static string Version(string workspace, string project, string name, int version) =>
        $"{Folder(workspace, project)}/{CheckedName(name)}/v{version.ToString(CultureInfo.InvariantCulture)}";

    internal static string Meta(string workspace, string project, string name, int version) =>
        Version(workspace, project, name, version) + "/" + MetaFile;

    internal static string Html(string workspace, string project, string name, int version) =>
        Version(workspace, project, name, version) + "/" + ChatArtifactRules.EntryFile;

    /// <summary>The scope, name and version of a <c>meta.json</c> path, or null for any other path.</summary>
    internal static (string Workspace, string Project, string Name, int Version)? ParseMeta(string path) =>
        path.Split('/') is ["workspaces", var workspace, "projects", var project, "artifacts", var name, var folder, MetaFile]
            && ChatArtifactRules.IsName(name) && TryVersion(folder, out var version)
            ? (workspace, project, name, version) : null;

    internal static bool TryVersion(string folder, out int version)
    {
        version = 0;
        return folder.Length is > 1 and <= 6 && folder[0] == 'v' && folder[1] != '0'
            && folder.Skip(1).All(char.IsAsciiDigit)
            && int.TryParse(folder.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && version is >= 1 and <= MaxVersion;
    }

    internal static ChatArtifactMeta ReadMeta(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<ChatArtifactMeta>(content, Json)
                ?? throw new InvalidDataException("The artifact meta.json is empty.");
        }
        catch (JsonException error) { throw new InvalidDataException("The artifact meta.json is not valid JSON.", error); }
    }

    /// <summary>The validation error of a <c>meta.json</c> at <paramref name="path"/>, or null.</summary>
    internal static string? MetaError(string path, string content)
    {
        if (ParseMeta(path) is not { } scope) return "The path is not an artifact meta.json.";
        ChatArtifactMeta meta;
        try { meta = ReadMeta(content); }
        catch (InvalidDataException error) { return error.Message; }
        if (meta.Name != scope.Name || meta.Version != scope.Version)
            return "The artifact meta.json name and version must match its folder.";
        if (!ChatArtifactKinds.IsValid(meta.Kind)) return "The artifact kind must be prototype, app or report.";
        if (string.IsNullOrWhiteSpace(meta.TurnId)) return "The artifact meta.json needs the turn id.";
        if (meta.CreatedAt == default) return "The artifact meta.json needs createdAt.";
        if (meta.Sha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigitLower))
            return "The artifact sha256 must be 64 lowercase hex digits.";
        if (meta.Bytes is < 1 or > ChatArtifactRules.MaxHtmlBytes) return "The artifact size must be between 1 byte and 5 MB.";
        return null;
    }

    private static string CheckedName(string name) =>
        ChatArtifactRules.IsName(name) ? name : throw new IOException("The artifact name is invalid.");
}

/// <summary>
/// Validates artifact <c>meta.json</c> files and keeps each version immutable: a commit may add
/// versions or remove them by hand, but it may never change a stored <c>meta.json</c>. The HTML
/// itself stays out of the published snapshot; <see cref="ChatArtifactStore"/> checks it against
/// the sha256 of its <c>meta.json</c> before it serves it.
/// </summary>
internal sealed class ChatArtifactMetaValidator : IStudioDataValidator
{
    public bool Matches(string path) => ChatArtifactPaths.ParseMeta(path) is not null;

    public string? Error(string path, string content) => ChatArtifactPaths.MetaError(path, content);

    public StudioDataValidationError? CandidateError(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> candidate)
    {
        foreach (var (path, content) in previous)
            if (Matches(path) && candidate.TryGetValue(path, out var next) && next != content)
                return new(path, "An artifact version is immutable. Write the change as a new version.");
        return null;
    }
}
