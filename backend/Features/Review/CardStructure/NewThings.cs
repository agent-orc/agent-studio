using System.Text.RegularExpressions;

namespace AgentStudio.Review;

/// <summary>
/// Reads what a change makes public from its added lines (AGT-5862): addresses of
/// the server, component selectors, configuration keys and public types. A name
/// that the change also removed was moved or edited and is not new. Comment lines
/// do not count. Pure.
/// </summary>
internal static partial class NewThings
{
    private static readonly string[] Order =
        [CardNewThingKinds.Address, CardNewThingKinds.Selector, CardNewThingKinds.Setting, CardNewThingKinds.Type];

    /// <summary>Names under which the host hands out its routes; an address mapped on them is complete.</summary>
    private static readonly HashSet<string> RouteRoots = new(StringComparer.Ordinal) { "app", "endpoints", "routes", "builder" };

    /// <summary>Marks an address or a key whose beginning stands in code the change did not add.</summary>
    internal const string UnknownStart = "…";

    private sealed record Found(string Kind, string Name, int At);

    internal static IReadOnlyList<CardNewThing> Read(CardAddedLines lines)
    {
        var paths = lines.Paths.Where(CardParts.IsProduct).Order(StringComparer.Ordinal).ToList();
        var removed = paths.SelectMany(path => In(path, string.Join('\n', lines.RemovedFrom(path).Select(Code)), removed: true))
            .Select(found => (found.Kind, found.Name)).ToHashSet();
        return paths.Where(path => !lines.IsDeleted(path)).SelectMany(path => Added(path, lines.AddedTo(path)))
            .Where(thing => !removed.Contains((thing.Kind, thing.Name)))
            .DistinctBy(thing => (thing.Kind, thing.Name))
            .OrderBy(thing => Array.IndexOf(Order, thing.Kind)).ThenBy(thing => thing.Path, StringComparer.Ordinal)
            .ThenBy(thing => thing.Line).ToList();
    }

    private static IEnumerable<CardNewThing> Added(string path, IReadOnlyList<(int Line, string Text)> added)
    {
        // A blank line stands where lines are missing, so a statement never continues across the gap.
        var rows = new List<(int Line, string Text)>();
        foreach (var line in added)
        {
            if (rows.Count > 0 && line.Line != rows[^1].Line + 1) rows.Add((rows[^1].Line, ";"));
            rows.Add((line.Line, Code(line.Text)));
        }
        var text = string.Join('\n', rows.Select(row => row.Text));
        return In(path, text, removed: false)
            .Select(found => new CardNewThing(found.Kind, found.Name, path, rows[text.AsSpan(0, found.At).Count('\n')].Line));
    }

    private static string Code(string line)
        => line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*') || line.StartsWith("/*", StringComparison.Ordinal)
            ? "" : line;

    private static IEnumerable<Found> In(string path, string text, bool removed)
    {
        if (path.EndsWith(".cs", StringComparison.Ordinal))
            return Addresses(text).Concat(Settings(text)).Concat(Types(ServerType(), path, text, removed));
        if (!path.EndsWith(".ts", StringComparison.Ordinal)) return [];
        return Selector().Matches(text).Select(match => new Found(CardNewThingKinds.Selector, match.Groups["name"].Value, match.Index))
            .Concat(Types(InterfaceType(), path, text, removed));
    }

    private static IEnumerable<Found> Addresses(string text)
    {
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in RouteGroup().Matches(text))
            groups[match.Groups["name"].Value] = Join(Start(match.Groups["from"].Value), match.Groups["path"].Value);
        foreach (Match match in Route().Matches(text))
        {
            var start = match.Groups["before"].Success ? UnknownStart : Start(match.Groups["from"].Value);
            yield return new Found(CardNewThingKinds.Address,
                $"{match.Groups["verb"].Value.ToUpperInvariant()} {Join(start, match.Groups["path"].Value)}", match.Groups["verb"].Index);
        }

        string Start(string from) => groups.TryGetValue(from, out var known) ? known : RouteRoots.Contains(from) ? "" : UnknownStart;
        static string Join(string start, string path)
            // A complete path on a group of unknown start is the address as it is written.
            => start == UnknownStart && path.StartsWith("/api/", StringComparison.Ordinal) ? path
                : start.TrimEnd('/') + (path.Length == 0 || path.StartsWith('/') || start.Length == 0 ? "" : "/") + path;
    }

    private static IEnumerable<Found> Settings(string text)
        => Setting().Matches(text).Select(match =>
        {
            var key = match.Groups["key"];
            var inSection = match.Groups["from"].Value.Contains("section", StringComparison.OrdinalIgnoreCase);
            return new Found(CardNewThingKinds.Setting, inSection ? $"{UnknownStart}:{key.Value}" : key.Value, key.Index);
        });

    private static IEnumerable<Found> Types(Regex type, string path, string text, bool removed)
    {
        var file = path[(path.LastIndexOf('/') + 1)..];
        foreach (Match match in type.Matches(text))
        {
            var name = match.Groups["name"];
            // `Store.Files.cs` adds to the partial type of `Store.cs`, so the type itself is not new.
            if (!removed && match.Value.Contains("partial ", StringComparison.Ordinal)
                && !string.Equals(file, name.Value + ".cs", StringComparison.Ordinal)) continue;
            yield return new Found(CardNewThingKinds.Type, name.Value, name.Index);
        }
    }

    [GeneratedRegex("""(?<name>\w+)\s*=\s*(?<from>\w+)\s*\.\s*MapGroup\(\s*"(?<path>[^"\n]*)"\s*\)""")]
    private static partial Regex RouteGroup();

    [GeneratedRegex("""(?<from>\w+|\))\s*\.\s*Map(?<verb>Get|Post|Put|Delete|Patch)\(\s*(?<before>[\w.]+\s*\+\s*)?\$?"(?<path>[^"\n]*)""")]
    private static partial Regex Route();

    // A write such as `configuration["Key"] = value` reads no setting.
    [GeneratedRegex("""(?<from>\w*(?:config|section)\w*)\s*(?:\[\s*"(?<key>[^"\n]+)"\s*\](?!\s*=[^=])|\.\s*Get(?:Value|Section|RequiredSection)\s*(?:<[^("\n]*>)?\(\s*"(?<key>[^"\n]+)")|(?<from>Environment)\s*\.\s*GetEnvironmentVariable\(\s*"(?<key>[^"\n]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Setting();

    [GeneratedRegex("""^(?:\[[^\n]*\]\s*)?public\s+(?:(?:static|sealed|abstract|partial|readonly|unsafe|ref|new)\s+)*(?:(?:record\s+(?:struct|class)|class|record|struct|interface|enum)\s+(?<name>\w+)|delegate\s[^(\n]*?(?<name>\w+)\s*(?:<[^(\n]*>)?\s*\()""", RegexOptions.Multiline)]
    private static partial Regex ServerType();

    [GeneratedRegex("""^export\s+(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?(?:const\s+)?(?:class|interface|type|enum)\s+(?<name>[\w$]+)""", RegexOptions.Multiline)]
    private static partial Regex InterfaceType();

    [GeneratedRegex("""\bselector\s*:\s*(?<quote>['"`])(?<name>[^'"`\n]+)\k<quote>""")]
    private static partial Regex Selector();
}
