namespace AgentStudio.Gates;

/// <summary>One optional test source and the class filters that exercise it.</summary>
internal sealed record DotNetReviewFile(string Project, string Path, string[] Classes, string[] Types, int Milliseconds)
{
    // Per-case measurements from 2026-12-28. Integer costs keep the ten-minute boundary exact.
    private const int HostCaseMilliseconds = 2400;
    private const int OrdinaryCaseMilliseconds = 200;

    internal static IReadOnlyList<DotNetReviewFile> Candidates(string project, DotNetIndexedFile[] files,
        IReadOnlyDictionary<string, string[]> optional, IReadOnlyDictionary<string, string[]> matches)
    {
        if (optional.Count == 0) return [];
        var byType = files.SelectMany(file => file.DeclaredTypes.Select(name => (name, file)))
            .ToLookup(entry => entry.name, entry => entry.file, StringComparer.Ordinal);
        var byPath = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var costs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, paths) in optional)
        {
            // The outer filter also runs nested classes. Resolve each class's partial
            // declarations and inherited facts separately so only its own host rate applies.
            var classes = Declarations(name).ToLookup(part => part.Type.Name, StringComparer.Ordinal);
            var fallback = OrdinaryCaseMilliseconds;
            var estimates = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var group in classes)
            {
                if (group.All(part => part.Type.Abstract)) continue;
                var (rows, rate) = Estimate(group.Key, classes, paths);
                if (group.Key == name) fallback = rate;
                foreach (var (path, count) in rows)
                    if (count > 0) estimates[path] = estimates.GetValueOrDefault(path) + count * rate;
            }
            // Custom facts can be visible to the index but absent from the xUnit row estimate.
            foreach (var path in paths)
                costs[path] = costs.GetValueOrDefault(path) + estimates.GetValueOrDefault(path, fallback);
        }

        return optional.SelectMany(pair => pair.Value.Select(path => (Path: path, Class: pair.Key)))
            .GroupBy(entry => entry.Path, StringComparer.Ordinal)
            .Select(group =>
            {
                var names = group.Select(entry => entry.Class).Order(StringComparer.Ordinal).ToArray();
                var tokens = names.SelectMany(name => matches[name]).Distinct(StringComparer.Ordinal).ToArray();
                var direct = tokens.Where(byPath[group.Key].Tokens.Contains).ToArray();
                return new DotNetReviewFile(project, group.Key, names, direct.Length > 0 ? direct : tokens,
                    costs[group.Key]);
            }).ToArray();

        IEnumerable<(string Path, DotNetReviewCase.ClassCases Type)> Declarations(string owner)
            => byType[owner].SelectMany(file => file.ReviewSource.CaseDeclarations
                .Where(type => type.Owner == owner).Select(type => (file.Path, type)));

        (Dictionary<string, int> Rows, int Rate) Estimate(string name,
            ILookup<string, (string Path, DotNetReviewCase.ClassCases Type)> classes, string[] paths)
        {
            var pending = new Stack<string>([name]);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var startsHost = false;
            var rows = new Dictionary<string, int>(StringComparer.Ordinal);
            while (pending.TryPop(out var current))
            {
                if (!seen.Add(current)) continue;
                var parts = classes.Contains(current) ? classes[current]
                    : Declarations(current).Where(part => part.Type.Name == current);
                foreach (var (source, declaration) in parts)
                {
                    startsHost |= declaration.StartsHost;
                    var path = paths.Contains(source, StringComparer.Ordinal) ? source : paths[0];
                    rows[path] = rows.GetValueOrDefault(path) + declaration.Cases.Sum(test => test.Rows);
                    var scope = current.LastIndexOf('.');
                    foreach (var parent in declaration.Bases)
                    {
                        var sibling = scope < 0 ? parent : current[..(scope + 1)] + parent;
                        pending.Push(classes.Contains(sibling) ? sibling : parent);
                    }
                }
            }
            return (rows, startsHost ? HostCaseMilliseconds : OrdinaryCaseMilliseconds);
        }
    }
}

internal sealed record DotNetReviewBudget(DotNetReviewFile[] Selected, DotNetReviewFile[] Deferred)
{
    internal const string SummaryPrefix = "fast .NET review: time budget";
    private const int LimitMilliseconds = 10 * 60_000;

    internal static DotNetReviewBudget Select(IReadOnlyList<DotNetFastReviewCandidates> projects)
    {
        var files = projects.SelectMany(project => project.OptionalFiles).ToArray();
        var frequency = projects.SelectMany(project => project.TypeFrequencies)
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value), StringComparer.Ordinal);
        var ranked = files.OrderByDescending(file => file.Types.Sum(type => 1m / frequency[type])
                / (1m + file.Milliseconds / 60_000m))
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .ThenBy(file => file.Project, StringComparer.Ordinal);

        var selected = new List<DotNetReviewFile>();
        var deferred = new List<DotNetReviewFile>();
        var remaining = LimitMilliseconds;
        // A filter cannot run one part of a partial class. Account for all its parts together.
        var parts = files.SelectMany(file => file.Classes.Select(name => (file.Project, Name: name, File: file)))
            .ToLookup(part => (part.Project, part.Name), part => part.File);
        var visited = new HashSet<DotNetReviewFile>();
        foreach (var file in ranked)
        {
            if (!visited.Add(file)) continue;
            var group = new List<DotNetReviewFile> { file };
            for (var index = 0; index < group.Count; index++)
                foreach (var name in group[index].Classes)
                    foreach (var part in parts[(file.Project, name)])
                        if (visited.Add(part)) group.Add(part);

            var cost = group.Sum(part => part.Milliseconds);
            if (cost > remaining)
                deferred.AddRange(group);
            else
            {
                selected.AddRange(group);
                remaining -= cost;
            }
        }
        return new([.. selected], [.. deferred]);
    }

    internal IEnumerable<string> Classes(string project)
        => Selected.Where(file => file.Project == project).SelectMany(file => file.Classes).Distinct(StringComparer.Ordinal);

    internal IEnumerable<string> Reasons(IReadOnlySet<(string Project, string Class)> planned)
    {
        if (Selected.Length + Deferred.Length == 0) yield break;
        // Shadow can retain a stronger prior filter. Report the commands actually planned.
        var files = Selected.Concat(Deferred).ToLookup(file =>
            file.Classes.All(name => planned.Contains((file.Project, name))));
        var selected = files[true].ToArray();
        var deferred = files[false].ToArray();
        var selectedSeconds = selected.Sum(file => (long)file.Milliseconds) / 1000m;
        var deferredSeconds = deferred.Sum(file => (long)file.Milliseconds) / 1000m;
        yield return FormattableString.Invariant(
            $"{SummaryPrefix} selected {selected.Length} optional files (estimated {selectedSeconds:F1} s), {deferred.Length} deferred to the post-merge routine suite (estimated {deferredSeconds:F1} s), limit {LimitMilliseconds / 1000} s.");
        foreach (var file in selected) yield return Detail(file, "selected");
        foreach (var file in deferred) yield return Detail(file, "deferred");
    }

    private static string Detail(DotNetReviewFile file, string decision)
        => FormattableString.Invariant(
            $"fast .NET review: {decision} {file.Path} (estimated {file.Milliseconds / 1000m:F1} s)");
}
