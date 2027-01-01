using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using AgentStudio.CodeQualityMetrics;

namespace AgentRunner;

/// <summary>Union by source identity, including files compiled into several test assemblies.</summary>
internal sealed class CoverageReports
{
    private sealed class Hits
    {
        public Dictionary<int, bool> Lines { get; } = [];
        public Dictionary<string, bool> Methods { get; } = [];
        public Dictionary<string, bool> Branches { get; } = [];

        public void Merge(Hits other)
        {
            foreach (var (line, hit) in other.Lines) Lines[line] = hit || Lines.GetValueOrDefault(line);
            foreach (var (key, hit) in other.Methods) Methods[key] = hit || Methods.GetValueOrDefault(key);
            foreach (var (key, hit) in other.Branches) Branches[key] = hit || Branches.GetValueOrDefault(key);
        }

        public CoverageTotals? Counts(Func<int, bool>? changed)
        {
            if (Lines.Count == 0) return null;
            var diff = changed is null ? null : Lines.Where(pair => changed(pair.Key)).ToList();
            return new(Count(Lines.Values), Count(Branches.Values), Count(Methods.Values),
                diff is null ? null : Count(diff.Select(pair => pair.Value)));
        }

        private static CoverageCount Count(IEnumerable<bool> hits) => new(hits.Count(h => h), hits.Count());
    }

    private readonly Dictionary<string, Hits> _files;
    private readonly Dictionary<string, string?> _suffixes = new(StringComparer.Ordinal);

    public CoverageReports(IEnumerable<string> paths)
    {
        _files = paths.ToDictionary(path => path, _ => new Hits(), StringComparer.Ordinal);
        foreach (var path in _files.Keys)
        {
            // Vitest can name files relative to the frontend, and deterministic PDBs use a virtual root.
            for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
            {
                var suffix = path[(index + 1)..];
                if (!_suffixes.TryAdd(suffix, path)) _suffixes[suffix] = null;
            }
        }
    }

    public CoverageTotals? Counts(string path, Func<int, bool>? changed) => _files[path].Counts(changed);

    private string? Resolve(string name)
    {
        var path = name.Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (_files.ContainsKey(path)) return path;
        if (!path.StartsWith('/') && !path.Contains(':')) return _suffixes.GetValueOrDefault(path);
        for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
        {
            var suffix = path[(index + 1)..];
            if (_files.ContainsKey(suffix)) return suffix;
        }
        return null;
    }

    public bool Add(string report)
    {
        // Stage each report so a malformed tail cannot leak half a suite into the union.
        var staged = new Dictionary<string, Hits>(StringComparer.Ordinal);
        Hits? FileHits(string name)
        {
            var path = Resolve(name);
            if (path is null) return null;
            if (!staged.TryGetValue(path, out var hits)) staged[path] = hits = new();
            return hits;
        }
        if (report.EndsWith(".xml", StringComparison.Ordinal)) ReadCobertura(report, FileHits);
        else ReadLcov(report, FileHits);
        foreach (var (path, hits) in staged) _files[path].Merge(hits);
        return staged.Values.Any(h => h.Lines.Count > 0);
    }

    private static void ReadCobertura(string report, Func<string, Hits?> resolve)
    {
        using var reader = XmlReader.Create(report, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        while (reader.ReadToFollowing("class"))
        {
            var hits = resolve(reader.GetAttribute("filename") ?? "");
            if (hits is null) continue;
            using var subtree = reader.ReadSubtree();
            var type = XElement.Load(subtree);
            foreach (var method in type.Element("methods")?.Elements("method") ?? [])
            {
                var key = $"{type.Attribute("name")?.Value}:{method.Attribute("name")?.Value}:{method.Attribute("signature")?.Value}";
                var lines = method.Descendants("line").ToList();
                if (lines.Count > 0)
                    hits.Methods[key] = hits.Methods.GetValueOrDefault(key) || lines.Any(line => (long?)line.Attribute("hits") > 0);
            }
            var classLines = type.Element("lines")?.Elements("line") ?? type.Descendants("line");
            foreach (var line in classLines)
            {
                var number = (int?)line.Attribute("number") ?? throw new FormatException("Missing line number.");
                var count = (long?)line.Attribute("hits") ?? throw new FormatException("Missing hit count.");
                if (number <= 0 || count < 0) throw new FormatException("Invalid coverage line.");
                hits.Lines[number] = hits.Lines.GetValueOrDefault(number) || count > 0;
                var conditions = line.Descendants("condition").ToList();
                var summary = (string?)line.Attribute("condition-coverage");
                if (summary is null && conditions.Count == 0) continue;
                // Cobertura can give just a fraction, or one percentage for each jump.
                var counts = summary?.Split('(', ')').ElementAtOrDefault(1)?.Split('/');
                var total = counts is { Length: 2 } ? int.Parse(counts[1], CultureInfo.InvariantCulture) : conditions.Count;
                if (total is < 0 or > 10000) throw new FormatException("Invalid branch count.");
                var covered = counts is { Length: 2 } ? int.Parse(counts[0], CultureInfo.InvariantCulture) : (int?)null;
                var width = conditions.Count == 0 ? 0 : total / conditions.Count;
                var outcomes = new List<(string Key, int Covered)>();
                foreach (var condition in conditions)
                {
                    var coverage = condition.Attribute("coverage")?.Value ?? throw new FormatException("Missing condition coverage.");
                    var percent = double.Parse(coverage.TrimEnd('%'), CultureInfo.InvariantCulture);
                    outcomes.Add(($"{number}:{condition.Attribute("number")?.Value}", (int)Math.Round(width * percent / 100)));
                }

                // A jump and a switch can have different widths. Use the same line key across suites
                // even when one suite's rounded percentages happen to match the fraction.
                if (covered is int reported && (total != 2 * conditions.Count || outcomes.Sum(o => o.Covered) != reported))
                {
                    SetBranches(number.ToString(CultureInfo.InvariantCulture), total, reported);
                }
                else
                {
                    foreach (var outcome in outcomes)
                        SetBranches(outcome.Key, width, outcome.Covered);
                }
            }

            void SetBranches(string key, int total, int covered)
            {
                if (covered < 0 || covered > total) throw new FormatException("Invalid covered branch count.");
                for (var i = 0; i < total; i++)
                {
                    var id = $"{key}:{i}";
                    hits.Branches[id] = i < covered || hits.Branches.GetValueOrDefault(id);
                }
            }
        }
    }

    private static void ReadLcov(string report, Func<string, Hits?> resolve)
    {
        Hits? hits = null;
        foreach (var line in File.ReadLines(report))
        {
            if (line.StartsWith("SF:", StringComparison.Ordinal))
            {
                if (hits is not null) throw new FormatException("Unterminated LCOV record.");
                hits = resolve(line[3..]);
            }
            if (line == "end_of_record") hits = null;
            if (hits is null) continue;
            if (line.StartsWith("DA:", StringComparison.Ordinal))
            {
                var parts = line[3..].Split(',');
                var number = int.Parse(parts[0], CultureInfo.InvariantCulture);
                if (number <= 0) throw new FormatException("Invalid LCOV line number.");
                hits.Lines[number] = Positive(parts[1]) || hits.Lines.GetValueOrDefault(number);
            }
            else if (line.StartsWith("BRDA:", StringComparison.Ordinal))
            {
                var parts = line[5..].Split(',');
                var key = $"{parts[0]}:{parts[1]}:{parts[2]}";
                hits.Branches[key] = hits.Branches.GetValueOrDefault(key) || Positive(parts[3]);
            }
            else if (line.StartsWith("FNDA:", StringComparison.Ordinal))
            {
                var parts = line[5..].Split(',', 2);
                hits.Methods[parts[1]] = hits.Methods.GetValueOrDefault(parts[1]) || Positive(parts[0]);
            }
        }
        if (hits is not null) throw new FormatException("Unterminated LCOV record.");

        static bool Positive(string count) => count != "-" && long.Parse(count, CultureInfo.InvariantCulture) > 0;
    }
}
