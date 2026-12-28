using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <param name="Reasons">Why the change is refused, in plain words; empty when it is allowed.</param>
public sealed record QuickChangeVerdict(IReadOnlyList<string> Reasons)
{
    public bool Allowed => Reasons.Count == 0;
}

/// <summary>
/// AGT-5565: whether the changed files of a delivery may go live as a quick
/// change. Only a few changed or added interface files qualify. An unknown or
/// empty list, a removed or moved file and every path the rule does not know
/// are refused, so a new kind of file never slips through.
/// </summary>
public static class QuickChangePolicy
{
    public const int MaxFiles = 5;

    /// <summary>How many quick changes of one project may be open per target (AGT-5568).</summary>
    public const int MaxOpen = 5;

    public static readonly IReadOnlyList<string> InterfaceFolders =
        ["frontend/src/", "src/app/", "src/assets/", "public/"];

    public static readonly IReadOnlyList<string> AllowedEndings =
        [".html", ".scss", ".css", ".ts", ".svg", ".png", ".webp", ".md"];

    /// <summary>Areas a quick change never touches: sign-in, rights, deletion and stored data.</summary>
    public static readonly IReadOnlyList<string> ExcludedWords =
    [
        "auth", "login", "sign-in", "signin", "security", "permission", "iam", "role",
        "delete", "deletion", "retention", "migration",
    ];

    private static readonly HashSet<string> PackageFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml",
        "pnpm-workspace.yaml", "bun.lock", "bun.lockb", "deno.lock", "packages.lock.json",
    };

    /// <param name="changes">The changed paths with their status; null when they could not be read.</param>
    public static QuickChangeVerdict Evaluate(IReadOnlyList<GitPathChange>? changes)
    {
        if (changes is null) return new(["Studio could not read which files the change touches."]);
        if (changes.Count == 0) return new(["The change touches no file."]);
        var reasons = new List<string>();
        if (changes.Count > MaxFiles)
            reasons.Add($"The change touches {changes.Count} files; a quick change may touch at most {MaxFiles}.");
        reasons.AddRange(changes.Select(Refusal).OfType<string>());
        return new(reasons);
    }

    private static string? Refusal(GitPathChange change)
    {
        var path = change.Path;
        if (change.Status == "D") return $"{path} is deleted; a quick change only adds or edits files.";
        if (change.Status == "R")
            return $"{change.OldPath} is renamed to {path}; a quick change only adds or edits files.";
        if (change.Status is not ("A" or "M")) return $"{path} has a kind of change Studio does not know.";

        var segments = path.Split('/');
        if (segments.Any(segment => segment.StartsWith('.')))
            return $"{path} is in a folder or file whose name starts with a dot.";
        if (PackageFiles.Contains(segments[^1])
            || segments[^1].EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            return $"{path} is a package or lock file.";
        if (!InterfaceFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
            return $"{path} is outside the interface folders.";
        if (!AllowedEndings.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return $"{path} is not a kind of file a quick change may touch.";
        var word = ExcludedWords.FirstOrDefault(word =>
            segments.Any(segment => segment.Contains(word, StringComparison.OrdinalIgnoreCase)));
        return word is null ? null : $"{path} belongs to an excluded area (\"{word}\").";
    }
}
