namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 4 "Measure .cs and .ts files, and count lines of .html and .scss. Leave out
/// generated files... dist, api-client, docs and artifacts" and item 5 "Test file" / "Part" / "Feature".</summary>
public static class RepositoryFiles
{
    private static readonly string[] ExcludedDirectories = ["dist", "api-client", "docs", "artifacts"];
    private static readonly string[] GeneratedSuffixes = [".g.cs", ".Designer.cs", ".d.ts"];

    public static bool IsExcluded(string path)
    {
        var segments = path.Split('/');
        if (segments.Any(segment => ExcludedDirectories.Contains(segment, StringComparer.Ordinal))) return true;
        return GeneratedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.Ordinal));
    }

    public static bool IsMeasuredCode(string path)
        => (path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".ts", StringComparison.Ordinal))
            && !IsExcluded(path);

    public static bool IsLineCountOnly(string path)
        => (path.EndsWith(".html", StringComparison.Ordinal) || path.EndsWith(".scss", StringComparison.Ordinal))
            && !IsExcluded(path);

    public static SourceLanguage LanguageOf(string path)
        => path.EndsWith(".ts", StringComparison.Ordinal) ? SourceLanguage.TypeScript : SourceLanguage.CSharp;

    /// <summary>"Test file: lies in a folder ending in Test or Tests, in testing or in e2e, or ends
    /// in Tests.cs or .spec.ts. All other files are product files."</summary>
    public static bool IsTestFile(string path)
    {
        if (path.EndsWith("Tests.cs", StringComparison.Ordinal) || path.EndsWith(".spec.ts", StringComparison.Ordinal))
            return true;
        var segments = path.Split('/');
        return segments.Any(segment =>
            segment.EndsWith("Test", StringComparison.Ordinal) || segment.EndsWith("Tests", StringComparison.Ordinal)
            || segment is "testing" or "e2e");
    }

    /// <summary>"Feature: the folder below Features/ or features/, otherwise the second folder of the path."</summary>
    public static string FeatureOf(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length - 2; i++)
        {
            if (segments[i] is "Features" or "features") return segments[i + 1];
        }
        return segments.Length > 2 ? segments[1] : segments[0];
    }

    /// <summary>"Part: the four top-level folders with the most product lines, all others together are
    ///'Other parts'. A top-level folder named &lt;name&gt;.Tests or &lt;name&gt;.Test belongs to the
    /// part &lt;name&gt;. The label is the folder name with a capital first letter and spaces for hyphens."</summary>
    public static string TopLevelPartKey(string path)
    {
        var top = path.Split('/')[0];
        if (top.EndsWith(".Tests", StringComparison.Ordinal)) return top[..^".Tests".Length];
        if (top.EndsWith(".Test", StringComparison.Ordinal)) return top[..^".Test".Length];
        return top;
    }

    public const string OtherParts = "Other parts";

    public static string PartLabel(string key)
    {
        if (key.Length == 0) return key;
        var spaced = key.Replace('-', ' ');
        return char.ToUpperInvariant(spaced[0]) + spaced[1..];
    }
}
