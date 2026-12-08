using System.Globalization;

namespace AgentStudio.DependencyMap;

/// <summary>
/// Places every test file in one target project of the cut:
/// <list type="number">
///   <item>Pins win; then Architecture files and files with Category=Guard
///   tests go to the guards project; every other file goes to the project of
///   its main area. The main area is the area of the type a test class is
///   named after (<c>FooTests</c> tests <c>Foo</c>), else the feature area
///   with the largest share of references if that share reaches the
///   threshold. Unclear files go to the fallback project.</item>
///   <item>Files that declare parts of one partial type, and the definition
///   and members of one xUnit collection, stay in one project: the project
///   that already holds most of their lines.</item>
///   <item>A file whose types other projects use moves: a pure helper used by
///   exactly one other project moves there once; anything else moves to the
///   support project, which the other projects reference. Whatever a support
///   file uses moves to support as well, until nothing changes.</item>
/// </list>
/// A previous plan replaces step 1 for the files it lists, so a re-run keeps
/// reviewed placements; steps 2 and 3 still apply.
/// </summary>
internal sealed class Planner(SplitConfig config)
{
    private readonly AreaClassifier _areas = new(config);

    private sealed class Slot(FileFacts facts)
    {
        public FileFacts Facts { get; } = facts;
        public required string Project { get; set; }
        public required string Reason { get; set; }
        public string? MainArea { get; init; }
        public double Score { get; init; }
        public bool Unclear { get; init; }
        public bool Fixed { get; set; }
        public bool Followed { get; set; }
    }

    /// <param name="previousReasons">
    /// Reasons of the previous plan: a placement it keeps keeps its reason, so a
    /// re-run on an unchanged tree writes the same plan.
    /// </param>
    public Plan Build(IReadOnlyList<FileFacts> files, IReadOnlyDictionary<string, string>? previous = null,
        IReadOnlyDictionary<string, string>? previousReasons = null)
    {
        var unplaced = new List<Unplaced>();
        var slots = new SortedDictionary<string, Slot>(StringComparer.Ordinal);
        var shared = files.Where(facts => config.Shared.Contains(facts.Path, StringComparer.Ordinal)).ToList();
        unplaced.AddRange(config.Shared.Where(path => !shared.Any(facts => facts.Path == path))
            .Select(path => new Unplaced(path, "shared source is missing or compiled by no project")));
        foreach (var facts in files.Except(shared))
        {
            if (Initial(facts, previous, out var problem) is { } slot) slots[facts.Path] = slot;
            else unplaced.Add(new Unplaced(facts.Path, problem!));
        }
        // Every project compiles a shared source, so what it uses must be in support.
        foreach (var source in shared)
        {
            foreach (var dependency in source.TestDependencies.Keys.Where(slots.ContainsKey))
            {
                slots[dependency].Project = config.SupportProject.Name;
                slots[dependency].Reason = $"used by shared source {source.Path}";
                slots[dependency].Fixed = true;
            }
        }

        var groups = Groups(slots);
        var collections = KeepGroupsTogether(slots, groups, unplaced);
        PlaceHelpers(slots, groups);
        unplaced.AddRange(Conflicts.Select(conflict => new Unplaced(conflict.Split(' ')[0], conflict)));

        var placements = slots.Values.Select(slot => new Placement
        {
            Path = slot.Facts.Path,
            Project = slot.Project,
            TargetPath = TargetPath(slot.Facts.Path, slot.Project),
            Reason = slot.Reason.StartsWith("previous plan; ", StringComparison.Ordinal)
                && previous?.GetValueOrDefault(slot.Facts.Path) == slot.Project
                && previousReasons?.GetValueOrDefault(slot.Facts.Path) is { } reviewed ? reviewed : slot.Reason,
            MainArea = slot.MainArea,
            Score = Math.Round(slot.Score, 3),
            Lines = slot.Facts.Lines,
            PreviousProject = previous is null ? null
                : previous.TryGetValue(slot.Facts.Path, out var before) ? (before == slot.Project ? null : before) : null,
            New = previous is not null && !previous.ContainsKey(slot.Facts.Path),
        }).ToList();
        var collectionPlacements = collections
            .Select(entry => entry with { Project = slots[entry.Members.Concat(entry.Definitions).First()].Project })
            .ToList();
        return new Plan(placements, collectionPlacements, unplaced.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToList(),
            shared.Select(facts => facts.Path).ToList());
    }

    /// <summary>
    /// The path inside the target project keeps the path inside the tests
    /// root, without a current project folder: <c>backend.Tests/GitFacts/X.cs</c>
    /// and <c>backend.Tests/Runner/GitFacts/X.cs</c> both keep <c>GitFacts/X.cs</c>.
    /// </summary>
    public string TargetPath(string path, string project)
        => $"{config.TestsRoot}/{project}/{InnerPath(path)}";

    public string InnerPath(string path)
    {
        var inner = path[(config.TestsRoot.Length + 1)..];
        var slash = inner.IndexOf('/');
        return slash > 0 && config.Projects.Any(rule => rule.Name == inner[..slash]) ? inner[(slash + 1)..] : inner;
    }

    private Slot? Initial(FileFacts facts, IReadOnlyDictionary<string, string>? previous, out string? problem)
    {
        problem = null;
        if (facts.GlobalUsings > 0)
        {
            problem = "declares global usings, which apply to its whole project; list it under shared";
            return null;
        }
        var (area, score, why) = MainArea(facts);
        if (config.Pins.FirstOrDefault(pin => pin.Path == facts.Path) is { } pin)
            return new Slot(facts) { Project = pin.Project, Reason = "pinned: " + pin.Reason, MainArea = area, Score = score, Fixed = true };
        if (facts.Architecture || facts.GuardTests > 0)
        {
            // Architecture helpers without tests may move to their users like any helper.
            var guards = facts.GuardTests > 0 && !facts.Architecture
                ? $"{facts.GuardTests} of {facts.Tests} tests are Category=Guard"
                : facts.Tests > 0 ? "architecture test" : "architecture helper";
            return new Slot(facts) { Project = config.GuardsProject.Name, Reason = guards, MainArea = area, Score = score, Fixed = facts.Tests > 0 };
        }
        var computed = area is null
            ? new Slot(facts) { Project = config.FallbackProject.Name, Reason = why, Score = score, Unclear = true }
            : config.ProjectForArea(area) is { } rule
                ? new Slot(facts) { Project = rule.Name, Reason = why, MainArea = area, Score = score }
                : null;
        // A reviewed placement wins; where it agrees with the computation, the computed reason stays.
        if (previous is not null && previous.TryGetValue(facts.Path, out var kept)
            && config.Projects.Any(project => project.Name == kept) && computed?.Project != kept)
        {
            var now = computed is null ? $"main area {area} has no project in the cut" : $"computed {computed.Project}: {why}";
            return new Slot(facts) { Project = kept, Reason = $"previous plan; {now}", MainArea = area, Score = score };
        }
        if (computed is null) problem = $"main area {area} has no project in the cut ({why})";
        return computed;
    }

    /// <summary>
    /// The main area, the share of feature-area references that point into its
    /// project, and why. Shares count per target project, so a file that uses
    /// two areas of one project (Pipeline and Review) is not unclear; the main
    /// area is the most used area of the top project. An area outside the cut
    /// counts on its own and, if it wins, leaves the file unplaced.
    /// </summary>
    internal (string? Area, double Score, string Why) MainArea(FileFacts facts)
    {
        var feature = facts.Areas.Where(entry => !_areas.IsGeneric(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value.References, StringComparer.Ordinal);
        var featureTotal = feature.Values.Sum();
        string ProjectOf(string area) => config.ProjectForArea(area)?.Name ?? "area " + area;
        double Share(string area) => featureTotal == 0 ? 0
            : (double)feature.Where(entry => ProjectOf(entry.Key) == ProjectOf(area)).Sum(entry => entry.Value) / featureTotal;
        var subjects = facts.Subjects.Values.Distinct(StringComparer.Ordinal).ToList();
        if (subjects.Count == 1)
        {
            var area = subjects[0];
            var name = facts.Subjects.First(entry => entry.Value == area).Key;
            return (area, Share(area), $"subject type {name} ({area})");
        }
        if (featureTotal == 0)
        {
            if (facts.Areas.Count == 0) return (null, 0, "unclear: no production references");
            var generic = facts.Areas.OrderByDescending(entry => entry.Value.References)
                .ThenBy(entry => entry.Key, StringComparer.Ordinal).First();
            var total = facts.Areas.Values.Sum(use => use.References);
            return (generic.Key, (double)generic.Value.References / total,
                $"uses only generic areas, most {generic.Key}");
        }
        var top = feature.GroupBy(entry => ProjectOf(entry.Key))
            .Select(group => (Project: group.Key, References: group.Sum(entry => entry.Value),
                Area: group.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal).First().Key))
            .OrderByDescending(entry => entry.References).ThenBy(entry => entry.Project, StringComparer.Ordinal).First();
        var share = (double)top.References / featureTotal;
        return share >= config.Threshold
            ? (top.Area, share, string.Create(CultureInfo.InvariantCulture,
                $"{top.Area} ({top.Project}) has {share:P0} of feature-area references"))
            : (null, share, string.Create(CultureInfo.InvariantCulture,
                $"unclear: top project {top.Project} has {share:P0} of feature-area references"));
    }

    /// <summary>Union-find over partial types and xUnit collections; each file maps to its group's root.</summary>
    private static Dictionary<string, string> Groups(SortedDictionary<string, Slot> slots)
    {
        var parent = slots.Keys.ToDictionary(path => path, path => path, StringComparer.Ordinal);
        string Find(string path) => parent[path] == path ? path : parent[path] = Find(parent[path]);
        void Union(string a, string b)
        {
            var (ra, rb) = (Find(a), Find(b));
            if (ra != rb) parent[string.CompareOrdinal(ra, rb) < 0 ? rb : ra] = string.CompareOrdinal(ra, rb) < 0 ? ra : rb;
        }
        foreach (var key in slots.Values.SelectMany(slot => slot.Facts.PartialTypes.Select(type => ("partial:" + type, slot.Facts.Path)))
                     .Concat(slots.Values.SelectMany(slot => slot.Facts.CollectionDefinitions
                         .Concat(slot.Facts.CollectionMembers).Select(name => ("collection:" + name, slot.Facts.Path))))
                     .GroupBy(entry => entry.Item1, entry => entry.Item2, StringComparer.Ordinal))
        {
            var first = key.First();
            foreach (var path in key.Skip(1)) Union(first, path);
        }
        return slots.Keys.ToDictionary(path => path, Find, StringComparer.Ordinal);
    }

    private IReadOnlyList<CollectionPlacement> KeepGroupsTogether(SortedDictionary<string, Slot> slots,
        Dictionary<string, string> groups, List<Unplaced> unplaced)
    {
        foreach (var group in groups.GroupBy(entry => entry.Value, entry => slots[entry.Key]).Where(group => group.Count() > 1))
        {
            var members = group.ToList();
            var fixedProjects = members.Where(slot => slot.Fixed).Select(slot => slot.Project).Distinct(StringComparer.Ordinal).ToList();
            if (fixedProjects.Count > 1)
            {
                foreach (var slot in members)
                    unplaced.Add(new Unplaced(slot.Facts.Path,
                        $"its group is pinned to {string.Join(" and ", fixedProjects)}"));
                foreach (var slot in members) slots.Remove(slot.Facts.Path);
                continue;
            }
            var target = fixedProjects.FirstOrDefault()
                ?? members.GroupBy(slot => slot.Project, StringComparer.Ordinal)
                    .OrderByDescending(projects => projects.Sum(slot => slot.Facts.Lines))
                    .ThenBy(projects => projects.Key, StringComparer.Ordinal).First().Key;
            var why = GroupReason(members);
            foreach (var slot in members.Where(slot => slot.Project != target))
            {
                slot.Project = target;
                slot.Reason = $"kept with {why}";
            }
        }
        return slots.Values
            .SelectMany(slot => slot.Facts.CollectionDefinitions.Select(name => (name, slot.Facts.Path, Definition: true))
                .Concat(slot.Facts.CollectionMembers.Select(name => (name, slot.Facts.Path, Definition: false))))
            .GroupBy(entry => entry.name, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new CollectionPlacement(group.Key,
                group.Where(entry => entry.Definition).Select(entry => entry.Path).Distinct().Order(StringComparer.Ordinal).ToList(),
                group.Where(entry => !entry.Definition).Select(entry => entry.Path).Distinct().Order(StringComparer.Ordinal).ToList(),
                ""))
            .ToList();
    }

    private static string GroupReason(IReadOnlyList<Slot> members)
    {
        var collections = members.SelectMany(slot => slot.Facts.CollectionDefinitions.Concat(slot.Facts.CollectionMembers))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var partials = members.SelectMany(slot => slot.Facts.PartialTypes)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return string.Join("; ", collections.Select(name => $"collection \"{name}\"")
            .Concat(partials.Select(type => $"partial type {type}")));
    }

    /// <summary>
    /// Project references form a fixed graph: every project references
    /// support, the guards project references every project, and area
    /// projects do not reference each other. A file may only use types of a
    /// project it can see; every other use moves a file.
    /// </summary>
    private bool Visible(string user, string provider)
        => user == provider || provider == config.SupportProject.Name || user == config.GuardsProject.Name;

    private void PlaceHelpers(SortedDictionary<string, Slot> slots, Dictionary<string, string> groups)
    {
        var support = config.SupportProject.Name;
        var members = groups.Where(entry => slots.ContainsKey(entry.Key))
            .GroupBy(entry => entry.Value, entry => slots[entry.Key])
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        List<Slot> GroupOf(Slot slot) => members[groups[slot.Facts.Path]];
        var users = slots.Keys.ToDictionary(path => path, _ => new List<Slot>(), StringComparer.Ordinal);
        foreach (var slot in slots.Values)
        {
            foreach (var dependency in slot.Facts.TestDependencies.Keys.Where(users.ContainsKey))
                users[dependency].Add(slot);
        }
        void Move(List<Slot> group, string project, string reason)
        {
            foreach (var member in group)
            {
                member.Project = project;
                member.Reason = reason;
            }
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var provider in slots.Values)
            {
                var group = GroupOf(provider);
                var blocked = group.SelectMany(member => users[member.Facts.Path])
                    .Where(user => !group.Contains(user) && !Visible(user.Project, provider.Project))
                    .Distinct().OrderBy(user => user.Facts.Path, StringComparer.Ordinal).ToList();
                if (blocked.Count == 0) continue;
                changed = true;
                var helper = group.All(member => member.Facts.Tests == 0 && !member.Fixed);
                if (helper)
                {
                    // A helper without tests follows its users once, else it is shared support.
                    var userProjects = group.SelectMany(member => users[member.Facts.Path])
                        .Where(user => !group.Contains(user)).Select(user => user.Project)
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                    if (userProjects.Count == 1 && !group.Any(member => member.Followed))
                    {
                        Move(group, userProjects[0], $"helper used only by {userProjects[0]}");
                        group.ForEach(member => member.Followed = true);
                    }
                    else
                    {
                        Move(group, support, $"helper used by {string.Join(", ", userProjects)}");
                    }
                    break;
                }
                // A file with tests keeps its project; a file that uses it joins that
                // project, once. A file that uses tests of several projects joins the
                // guards project, which sees them all. A user that cannot move makes
                // the file shared support.
                var user = blocked[0];
                var userGroup = GroupOf(user);
                if (!userGroup.Any(member => member.Fixed || member.Followed))
                {
                    // Every project whose tests the user needs, also the ones it sees now:
                    // after the move it must still see them all.
                    var needed = userGroup.SelectMany(member => member.Facts.TestDependencies.Keys)
                        .Where(slots.ContainsKey).Select(path => slots[path])
                        .Where(dependency => !userGroup.Contains(dependency) && dependency.Project != support
                            && GroupOf(dependency).Any(member => member.Facts.Tests > 0 || member.Fixed))
                        .Select(dependency => dependency.Project)
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                    var target = needed.Count == 1 ? needed[0] : config.GuardsProject.Name;
                    var name = provider.Facts.TestClasses.FirstOrDefault() ?? Path.GetFileName(provider.Facts.Path);
                    Move(userGroup, target, needed.Count == 1
                        ? $"uses {name} of {target}"
                        : $"uses tests of {string.Join(", ", needed)}");
                    userGroup.ForEach(member => member.Followed = true);
                }
                else if (!group.Any(member => member.Fixed))
                {
                    Move(group, support, $"used by {user.Facts.Path} in {user.Project}, which cannot move");
                }
                else
                {
                    // Neither side can move: report instead of looping.
                    foreach (var member in userGroup) member.Reason += $"; cannot see {provider.Facts.Path} in {provider.Project}";
                    Conflicts.Add($"{user.Facts.Path} ({user.Project}) uses {provider.Facts.Path} ({provider.Project}); both are fixed");
                    users[provider.Facts.Path].Remove(user);
                }
                break;
            }
            foreach (var slot in slots.Values.Where(slot => slot.Project == support).ToList())
            {
                foreach (var dependency in slot.Facts.TestDependencies.Keys.Where(slots.ContainsKey))
                {
                    var target = slots[dependency];
                    if (target.Project == support) continue;
                    Move(GroupOf(target), support, $"used by support file {slot.Facts.Path}");
                    changed = true;
                }
            }
        }
    }

    /// <summary>Uses that no placement can satisfy; the plan lists them as unplaced.</summary>
    private List<string> Conflicts { get; } = [];
}
