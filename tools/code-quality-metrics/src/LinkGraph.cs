using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 5 "Link": a file uses another file when it names a type that the other file
/// declares in a visible namespace (C#), or imports it (TypeScript, with tsconfig path aliases).</summary>
public static partial class LinkGraph
{
    public sealed record FileSource(string Path, string Raw, string Stripped, SourceLanguage Language);

    public sealed record Edges(IReadOnlyDictionary<string, List<string>> Uses, IReadOnlyDictionary<string, List<string>> UsedBy);

    [GeneratedRegex(@"\bnamespace\s+([\w.]+)")]
    private static partial Regex NamespaceDeclaration();

    [GeneratedRegex(@"\busing\s+(?:static\s+)?([\w.]+)\s*;")]
    private static partial Regex UsingDirective();

    [GeneratedRegex(@"\b(?:class|interface|struct|record|enum)\s+([A-Za-z_]\w*)")]
    private static partial Regex TypeDeclaration();

    [GeneratedRegex(@"\b[A-Z]\w*\b")]
    private static partial Regex PascalIdentifier();

    [GeneratedRegex(@"(?:from|import)\s*\(?\s*['""]([^'""]+)['""]")]
    private static partial Regex TypeScriptModuleSpecifier();

    public static Edges Build(IReadOnlyList<FileSource> files, TsConfigResolver tsConfig)
    {
        var uses = files.ToDictionary(f => f.Path, _ => new List<string>(), StringComparer.Ordinal);
        var usedBy = files.ToDictionary(f => f.Path, _ => new List<string>(), StringComparer.Ordinal);

        var csharpFiles = files.Where(f => f.Language == SourceLanguage.CSharp).ToList();
        BuildCSharpEdges(csharpFiles, uses, usedBy);

        var tsFiles = files.Where(f => f.Language == SourceLanguage.TypeScript).ToList();
        var tsPaths = tsFiles.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in tsFiles)
        {
            foreach (Match match in TypeScriptModuleSpecifier().Matches(file.Raw))
            {
                var target = tsConfig.Resolve(file.Path, match.Groups[1].Value, tsPaths);
                if (target is null || target == file.Path) continue;
                AddEdge(uses, usedBy, file.Path, target);
            }
        }
        return new Edges(uses, usedBy);
    }

    private static void BuildCSharpEdges(IReadOnlyList<FileSource> files,
        Dictionary<string, List<string>> uses, Dictionary<string, List<string>> usedBy)
    {
        // typeName -> declaring files, each carrying the namespace it was declared under.
        var declarations = new Dictionary<string, List<(string Path, string Namespace)>>(StringComparer.Ordinal);
        var fileNamespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileUsings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var ns = NamespaceDeclaration().Match(file.Stripped) is { Success: true } nsMatch ? nsMatch.Groups[1].Value : "";
            fileNamespaces[file.Path] = ns;
            fileUsings[file.Path] = UsingDirective().Matches(file.Stripped).Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            foreach (Match typeMatch in TypeDeclaration().Matches(file.Stripped))
            {
                var name = typeMatch.Groups[1].Value;
                if (!declarations.TryGetValue(name, out var list)) declarations[name] = list = [];
                list.Add((file.Path, ns));
            }
        }

        foreach (var file in files)
        {
            var ownNamespace = fileNamespaces[file.Path];
            var visible = fileUsings[file.Path];
            var declaredHere = TypeDeclaration().Matches(file.Stripped).Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match identifierMatch in PascalIdentifier().Matches(file.Stripped))
            {
                var name = identifierMatch.Value;
                if (!declarations.TryGetValue(name, out var declaringFiles)) continue;
                foreach (var (path, ns) in declaringFiles)
                {
                    if (path == file.Path) continue;
                    if (declaredHere.Contains(name)) continue; // Same name redeclared locally shadows the other file.
                    var sameNamespace = ns == ownNamespace;
                    var isVisible = sameNamespace || ns.Length == 0 || visible.Contains(ns);
                    if (!isVisible) continue;
                    if (linked.Add(path)) AddEdge(uses, usedBy, file.Path, path);
                }
            }
        }
    }

    private static void AddEdge(Dictionary<string, List<string>> uses, Dictionary<string, List<string>> usedBy,
        string from, string to)
    {
        uses[from].Add(to);
        if (!usedBy.TryGetValue(to, out var list)) usedBy[to] = list = [];
        list.Add(from);
    }
}
