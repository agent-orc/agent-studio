using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>One optional test source and the class filters that exercise it.</summary>
internal sealed record DotNetReviewFile(string Project, string Path, string[] Classes, string[] Types, int Milliseconds)
{
    // Per-case measurements from 2026-12-28. Integer costs keep the ten-minute boundary exact.
    private const int HostCaseMilliseconds = 2400;
    private const int OrdinaryCaseMilliseconds = 200;

    /// <summary>Estimated xUnit case count this file contributes (AGT-5785 audit).</summary>
    internal int Cases { get; init; }

    /// <summary>
    /// 1-based closest-first rank shared by every file a partial class splits
    /// across. Zero until <see cref="DotNetReviewBudget.Select"/> assigns it
    /// (AGT-5785 audit).
    /// </summary>
    internal int Order { get; init; }

    internal static IReadOnlyList<DotNetReviewFile> Candidates(string project, DotNetIndexedFile[] files,
        IReadOnlyDictionary<string, string[]> optional, IReadOnlyDictionary<string, string[]> matches)
    {
        if (optional.Count == 0) return [];
        var byType = files.SelectMany(file => file.DeclaredTypes.Select(name => (name, file)))
            .ToLookup(entry => entry.name, entry => entry.file, StringComparer.Ordinal);
        var byPath = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var costs = new Dictionary<string, int>(StringComparer.Ordinal);
        var caseCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, paths) in optional)
        {
            // The outer filter also runs nested classes. Resolve each class's partial
            // declarations and inherited facts separately so only its own host rate applies.
            var classes = Declarations(name).ToLookup(part => part.Type.Name, StringComparer.Ordinal);
            var fallback = OrdinaryCaseMilliseconds;
            var estimates = new Dictionary<string, int>(StringComparer.Ordinal);
            var rowCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var group in classes)
            {
                if (group.All(part => part.Type.Abstract)) continue;
                var (rows, rate) = Estimate(group.Key, classes, paths);
                if (group.Key == name) fallback = rate;
                foreach (var (path, count) in rows)
                    if (count > 0)
                    {
                        estimates[path] = estimates.GetValueOrDefault(path) + count * rate;
                        rowCounts[path] = rowCounts.GetValueOrDefault(path) + count;
                    }
            }
            // Custom facts can be visible to the index but absent from the xUnit row estimate.
            // The fallback rate still prices the file, so credit it one unmeasured case.
            foreach (var path in paths)
            {
                costs[path] = costs.GetValueOrDefault(path) + estimates.GetValueOrDefault(path, fallback);
                caseCounts[path] = caseCounts.GetValueOrDefault(path) + rowCounts.GetValueOrDefault(path, 1);
            }
        }

        return optional.SelectMany(pair => pair.Value.Select(path => (Path: path, Class: pair.Key)))
            .GroupBy(entry => entry.Path, StringComparer.Ordinal)
            .Select(group =>
            {
                var names = group.Select(entry => entry.Class).Order(StringComparer.Ordinal).ToArray();
                var tokens = names.SelectMany(name => matches[name]).Distinct(StringComparer.Ordinal).ToArray();
                var direct = tokens.Where(byPath[group.Key].Tokens.Contains).ToArray();
                return new DotNetReviewFile(project, group.Key, names, direct.Length > 0 ? direct : tokens,
                    costs[group.Key])
                { Cases = caseCounts[group.Key] };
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

/// <summary>
/// AGT-5785: the one place that decides which closest-first files fit a time
/// limit. The planner calls it right after ranking; the Impacted tests read
/// endpoint calls it again on the stored <see cref="ImpactedTestFileAudit"/>
/// rows of an old review to show what another limit would have done. Neither
/// caller may re-derive this decision another way, so the two can never
/// disagree.
/// </summary>
internal static class DotNetReviewCut
{
    /// <summary>
    /// Rows sharing the same <see cref="ImpactedTestFileAudit.Order"/> are one
    /// partial-class group: they are cut together, by their combined cost.
    /// A row with <see cref="ImpactedTestFileAudit.PartOfChange"/> set is
    /// mandatory and always selected, spending none of the limit.
    /// </summary>
    internal static IReadOnlySet<string> Selected(IReadOnlyList<ImpactedTestFileAudit> rows, int limitMinutes)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var remaining = (long)limitMinutes * 60_000;
        foreach (var row in rows.Where(row => row.PartOfChange))
            selected.Add(row.Path);
        var groups = rows.Where(row => !row.PartOfChange)
            .GroupBy(row => row.Order)
            .OrderBy(group => group.Key);
        foreach (var group in groups)
        {
            var cost = group.Sum(row => row.EstimatedSeconds) * 1000m;
            if (cost > remaining) continue;
            foreach (var row in group) selected.Add(row.Path);
            remaining -= (long)cost;
        }
        return selected;
    }
}

internal sealed record DotNetReviewBudget(DotNetReviewFile[] Selected, DotNetReviewFile[] Deferred)
{
    internal const string SummaryPrefix = "fast .NET review: time budget";
    internal const int DefaultLimitMinutes = 10;

    /// <summary>
    /// Every optional file the ranking considered, in closest-first order,
    /// each stamped with its shared group <see cref="DotNetReviewFile.Order"/>
    /// (AGT-5785 audit). Selected and deferred files are both present.
    /// </summary>
    internal DotNetReviewFile[] Ranked { get; init; } = [];

    internal static DotNetReviewBudget Select(
        IReadOnlyList<DotNetFastReviewCandidates> projects, int limitMinutes = DefaultLimitMinutes)
    {
        var files = projects.SelectMany(project => project.OptionalFiles).ToArray();
        var frequency = projects.SelectMany(project => project.TypeFrequencies)
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value), StringComparer.Ordinal);
        var ranked = files.OrderByDescending(file => file.Types.Sum(type => 1m / frequency[type])
                / (1m + file.Milliseconds / 60_000m))
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .ThenBy(file => file.Project, StringComparer.Ordinal);

        // A filter cannot run one part of a partial class. Account for all its parts together.
        var parts = files.SelectMany(file => file.Classes.Select(name => (file.Project, Name: name, File: file)))
            .ToLookup(part => (part.Project, part.Name), part => part.File);
        var visited = new HashSet<DotNetReviewFile>();
        var audited = new List<DotNetReviewFile>();
        var order = 0;
        foreach (var file in ranked)
        {
            if (!visited.Add(file)) continue;
            order++;
            var group = new List<DotNetReviewFile> { file };
            for (var index = 0; index < group.Count; index++)
                foreach (var name in group[index].Classes)
                    foreach (var part in parts[(file.Project, name)])
                        if (visited.Add(part)) group.Add(part);
            foreach (var member in group) audited.Add(member with { Order = order });
        }

        var rows = audited.Select(file => new ImpactedTestFileAudit
        {
            Path = file.Path, Project = file.Project, Order = file.Order,
            EstimatedSeconds = file.Milliseconds / 1000m,
        }).ToArray();
        var selectedPaths = DotNetReviewCut.Selected(rows, limitMinutes);
        var selected = audited.Where(file => selectedPaths.Contains(file.Path)).ToArray();
        var deferred = audited.Where(file => !selectedPaths.Contains(file.Path)).ToArray();
        return new(selected, deferred) { Ranked = [.. audited] };
    }

    internal IEnumerable<string> Classes(string project)
        => Selected.Where(file => file.Project == project).SelectMany(file => file.Classes).Distinct(StringComparer.Ordinal);

    internal IEnumerable<string> Reasons(IReadOnlySet<(string Project, string Class)> planned, int limitMinutes = DefaultLimitMinutes)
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
            $"{SummaryPrefix} selected {selected.Length} optional files (estimated {selectedSeconds:F1} s), {deferred.Length} deferred to the post-merge routine suite (estimated {deferredSeconds:F1} s), limit {limitMinutes * 60} s.");
        foreach (var file in selected) yield return Detail(file, "selected");
        foreach (var file in deferred) yield return Detail(file, "deferred");
    }

    private static string Detail(DotNetReviewFile file, string decision)
        => FormattableString.Invariant(
            $"fast .NET review: {decision} {file.Path} (estimated {file.Milliseconds / 1000m:F1} s)");
}
