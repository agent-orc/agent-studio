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

    [GeneratedRegex(@"(?m)^[ \t]*(global\s+)?using\s+(?:static\s+)?([\w.]+)\s*;")]
    private static partial Regex UsingDirective();

    [GeneratedRegex(@"(?m)^[ \t]*(?:(?:public|internal|private|protected|sealed|abstract|static|partial|readonly|ref|unsafe|file|new)\s+)*(?:(?:class|interface|struct|enum|record(?:\s+(?:class|struct))?)\s+|delegate\s+[\w.<>,?\[\]]+\s+)([A-Za-z_]\w*)|[{}]")]
    private static partial Regex TypeOrBrace();

    [GeneratedRegex(@"\b[A-Z]\w*\b")]
    private static partial Regex PascalIdentifier();

    [GeneratedRegex("""//[^\n]*|/\*[\s\S]*?\*/|\b(?:from|import)\s*\(?\s*['"]([^'"\n]+)['"]|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'""")]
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
            var imports = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in TypeScriptModuleSpecifier().Matches(file.Raw))
            {
                if (!match.Groups[1].Success) continue;
                var target = tsConfig.Resolve(file.Path, match.Groups[1].Value, tsPaths);
                if (target is null || target == file.Path || !imports.Add(target)) continue;
                AddEdge(uses, usedBy, file.Path, target);
            }
        }
        return new Edges(uses, usedBy);
    }

    public sealed record FeatureGraph(IReadOnlyList<FeatureNode> Features, IReadOnlyList<FeatureLink> Links);

    // Version 1 records already contain the current product files and their uses.
    public static FeatureGraph Dependencies(IReadOnlyList<FileMetrics> files) =>
        Dependencies(files.Where(file => !file.IsTestFile)
            .Select(file => (file.Path, file.Part, file.Feature, file.Uses)));

    internal static FeatureGraph Dependencies(
        IEnumerable<(string Path, string Part, string Feature, IReadOnlyList<string> Uses)> products)
    {
        var files = products.ToList();
        var nodes = files.ToDictionary(file => file.Path, file => new FeatureNode(file.Part, file.Feature),
            StringComparer.Ordinal);
        var weights = new Dictionary<(FeatureNode From, FeatureNode To), int>();
        foreach (var file in files)
        {
            var from = nodes[file.Path];
            var targets = new HashSet<FeatureNode>();
            foreach (var usedPath in file.Uses)
            {
                if (!nodes.TryGetValue(usedPath, out var to) || from == to || !targets.Add(to)) continue;
                weights[(from, to)] = weights.GetValueOrDefault((from, to)) + 1;
            }
        }
        var links = weights.Select(pair => new FeatureLink(pair.Key.From.Part, pair.Key.From.Feature,
            pair.Key.To.Part, pair.Key.To.Feature, pair.Value)).ToList();
        return new FeatureGraph(nodes.Values.Distinct().ToList(), links);
    }

    private static void BuildCSharpEdges(IReadOnlyList<FileSource> files,
        Dictionary<string, List<string>> uses, Dictionary<string, List<string>> usedBy)
    {
        // typeName -> declaring files, each carrying the namespace it was declared under.
        var declarations = new Dictionary<string, List<(string Path, string Namespace)>>(StringComparer.Ordinal);
        var fileNamespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileUsings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var globalUsings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var localTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var nsMatch = NamespaceDeclaration().Match(file.Stripped);
            var ns = nsMatch.Groups[1].Value;
            fileNamespaces[file.Path] = ns;
            var folder = file.Path.Split('/')[0];
            if (!globalUsings.TryGetValue(folder, out var globals)) globalUsings[folder] = globals = [];
            var imports = fileUsings[file.Path] = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match directive in UsingDirective().Matches(file.Stripped))
            {
                var scope = directive.Groups[1].Success ? globals : imports;
                scope.Add(directive.Groups[2].Value);
            }
            var local = localTypes[file.Path] = new HashSet<string>(StringComparer.Ordinal);
            var depth = 0;
            var namespaceDepth = nsMatch.Success && file.Stripped.AsSpan(nsMatch.Index + nsMatch.Length).TrimStart().StartsWith("{") ? 1 : 0;
            foreach (Match typeMatch in TypeOrBrace().Matches(file.Stripped))
            {
                if (typeMatch.Value == "{") { depth++; continue; }
                if (typeMatch.Value == "}") { depth--; continue; }
                if (depth != namespaceDepth) continue;
                var name = typeMatch.Groups[1].Value;
                if (!local.Add(name)) continue;
                if (!declarations.TryGetValue(name, out var list)) declarations[name] = list = [];
                list.Add((file.Path, ns));
            }
        }

        foreach (var file in files)
        {
            var ownNamespace = fileNamespaces[file.Path];
            var visible = fileUsings[file.Path];
            visible.UnionWith(globalUsings[file.Path.Split('/')[0]]);
            var declaredHere = localTypes[file.Path];
            var linked = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match identifierMatch in PascalIdentifier().Matches(file.Stripped))
            {
                var name = identifierMatch.Value;
                if (!declarations.TryGetValue(name, out var declaringFiles)) continue;
                foreach (var (path, ns) in declaringFiles)
                {
                    if (path == file.Path) continue;
                    if (declaredHere.Contains(name)) continue; // Same name redeclared locally shadows the other file.
                    var sameNamespace = ns == ownNamespace || ownNamespace.StartsWith(ns + ".", StringComparison.Ordinal);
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
