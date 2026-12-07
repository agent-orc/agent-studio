namespace AgentStudio.DependencyMap;

/// <summary>
/// Names the area of a repository-relative source path. A feature root gives
/// one area per sub-folder (<c>backend/Features/Runner/X.cs</c> is
/// <c>Runner</c>), a sub-area root one per sub-folder
/// (<c>backend/Features/Pipeline/BatchGate/X.cs</c> is <c>Pipeline.BatchGate</c>);
/// the production root gives its other sub-folders their own
/// area and its root files the area <c>Host</c>; every other project is an
/// area named after its top-level folder (<c>runner/</c> is <c>runner</c>).
/// Paths under the tests root are test files, not areas.
/// </summary>
internal sealed class AreaClassifier(SplitConfig config)
{
    public const string HostArea = "Host";

    public bool IsTestPath(string path)
        => path.StartsWith(config.TestsRoot + "/", StringComparison.Ordinal);

    /// <summary>The area of <paramref name="path"/>, or null for test files and paths outside the repository.</summary>
    public string? Classify(string path)
    {
        if (path.Length == 0 || path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path)
            || IsTestPath(path))
            return null;
        foreach (var root in config.SubAreaRoots)
        {
            if (!path.StartsWith(root, StringComparison.Ordinal)) continue;
            var name = root.TrimEnd('/')[(root.TrimEnd('/').LastIndexOf('/') + 1)..];
            var rest = path[root.Length..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? $"{name}.{rest[..slash]}" : name;
        }
        foreach (var root in config.FeatureRoots)
        {
            if (!path.StartsWith(root, StringComparison.Ordinal)) continue;
            var rest = path[root.Length..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? rest[..slash] : HostArea;
        }
        if (config.ProductionRoot is { } production && path.StartsWith(production, StringComparison.Ordinal))
        {
            var rest = path[production.Length..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? rest[..slash] : HostArea;
        }
        var top = path.IndexOf('/');
        return top > 0 ? path[..top] : null;
    }

    public bool IsGeneric(string area) => config.GenericAreas.Contains(area, StringComparer.Ordinal);
}
