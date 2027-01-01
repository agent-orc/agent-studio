using System.Text.Json;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Resolves a TypeScript module specifier to a repository-relative file path, honoring the
/// nearest tsconfig.json's compilerOptions.baseUrl and paths (item 5 "Link").</summary>
public sealed class TsConfigResolver
{
    private sealed record TsConfig(string Directory, string? BaseUrl, IReadOnlyDictionary<string, string[]> Paths);

    private readonly List<TsConfig> _configs;

    private TsConfigResolver(List<TsConfig> configs) => _configs = configs;

    public static TsConfigResolver Load(GitReader git, string commit, IReadOnlyList<string> allFiles)
    {
        var configs = new List<TsConfig>();
        foreach (var path in allFiles.Where(p => Path.GetFileName(p) == "tsconfig.json")
                     .OrderByDescending(p => p.Count(c => c == '/')))
        {
            var text = git.ReadFile(commit, path);
            if (text is null) continue;
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var directory = DirectoryOf(path);
                if (!document.RootElement.TryGetProperty("compilerOptions", out var options))
                {
                    configs.Add(new TsConfig(directory, null, new Dictionary<string, string[]>()));
                    continue;
                }
                var baseUrl = options.TryGetProperty("baseUrl", out var baseUrlElement) ? baseUrlElement.GetString() : null;
                var pathMap = new Dictionary<string, string[]>(StringComparer.Ordinal);
                if (options.TryGetProperty("paths", out var pathsElement))
                {
                    foreach (var property in pathsElement.EnumerateObject())
                        pathMap[property.Name] = property.Value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
                }
                configs.Add(new TsConfig(directory, baseUrl, pathMap));
            }
            catch (JsonException)
            {
                // A malformed tsconfig contributes no aliases; relative resolution still works.
            }
        }
        return new TsConfigResolver(configs);
    }

    public string? Resolve(string fromPath, string specifier, IReadOnlySet<string> knownTsFiles)
    {
        if (specifier.StartsWith('.'))
        {
            var combined = CombineRelative(DirectoryOf(fromPath), specifier);
            return MatchKnownFile(combined, knownTsFiles);
        }
        var config = _configs.FirstOrDefault(c => c.Directory.Length == 0
            || fromPath.StartsWith(c.Directory + "/", StringComparison.Ordinal));
        if (config is not null)
        {
            foreach (var (pattern, targets) in config.Paths)
            {
                if (!TryMatchPattern(pattern, specifier, out var wildcard)) continue;
                foreach (var target in targets)
                {
                    var resolvedTarget = target.Replace("*", wildcard);
                    var baseDirectory = config.BaseUrl is null ? config.Directory : CombineRelative(config.Directory, config.BaseUrl);
                    var combined = CombineRelative(baseDirectory, "./" + resolvedTarget);
                    if (MatchKnownFile(combined, knownTsFiles) is { } match) return match;
                }
            }
            if (config.BaseUrl is not null)
            {
                var baseDirectory = CombineRelative(config.Directory, config.BaseUrl);
                var combined = CombineRelative(baseDirectory, "./" + specifier);
                if (MatchKnownFile(combined, knownTsFiles) is { } match) return match;
            }
        }
        return null; // External package: out of scope for a file-to-file link.
    }

    private static bool TryMatchPattern(string pattern, string specifier, out string wildcard)
    {
        wildcard = "";
        var starIndex = pattern.IndexOf('*');
        if (starIndex < 0) { wildcard = ""; return pattern == specifier; }
        var prefix = pattern[..starIndex];
        var suffix = pattern[(starIndex + 1)..];
        if (!specifier.StartsWith(prefix, StringComparison.Ordinal) || !specifier.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        if (specifier.Length < prefix.Length + suffix.Length) return false;
        wildcard = specifier[prefix.Length..(specifier.Length - suffix.Length)];
        return true;
    }

    private static string? MatchKnownFile(string combinedPathNoExtension, IReadOnlySet<string> knownTsFiles)
    {
        foreach (var candidate in new[]
                 {
                     combinedPathNoExtension + ".ts",
                     combinedPathNoExtension + ".tsx",
                     combinedPathNoExtension,
                     combinedPathNoExtension + "/index.ts",
                 })
        {
            if (knownTsFiles.Contains(candidate)) return candidate;
        }
        return null;
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static string CombineRelative(string fromDirectory, string relative)
    {
        var segments = new List<string>(fromDirectory.Length == 0 ? [] : fromDirectory.Split('/'));
        foreach (var part in relative.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (segments.Count > 0) segments.RemoveAt(segments.Count - 1); }
            else segments.Add(part);
        }
        return string.Join('/', segments);
    }
}
