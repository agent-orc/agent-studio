using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Tags;
using AgentStudio.Tasks;

namespace AgentStudio.FocusGraph;

internal sealed class FocusGraphReader(ProjectDocsService docs, GoalService goals, TaskScannerService scanner,
    ProjectRegistry projects, TeamMemberCatalogue teamMembers, AreaRegistryService areas, FocusGraphMetrics metrics,
    TeamMemberReportStore reports, TimeProvider clock)
{
    internal async Task<GraphNeighbourhood?> ReadAsync(string projectName, FocusGraphQuery query, bool includeReports, CancellationToken ct)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects);
        var watch = scanner.GetWatchPaths().FirstOrDefault(entry => project != null
            ? WatchPathComparison.PathsEqual(entry.Path, project.StorageLocation)
            : string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
        if (project == null && watch == null) return null;
        var name = watch?.Name ?? project!.DisplayName;
        var storage = watch?.Path ?? project!.StorageLocation;
        var source = docs.ReadGraphDocuments(name);
        var documents = source?.Documents.Where(doc => doc.Valid).ToArray() ?? [];
        var goalItems = source is { } snapshot ? goals.ListForGraph(name, snapshot.Root, documents).Items : [];
        var tasks = scanner.ScanAutomationJobsWithArchive(storage);
        var areaLabels = areas.EffectiveTags(name).Where(tag => tag.Kind == TagKinds.Area)
            .ToDictionary(tag => tag.Id, tag => tag.Label, StringComparer.OrdinalIgnoreCase);
        var ledgers = new Dictionary<TaskInfo, IReadOnlyList<SpawnedTaskRecord>>(ReferenceEqualityComparer.Instance);
        var published = includeReports && project is not null ? reports.List(project.WorkspaceId).Where(report => report.State == "published").ToArray() : [];
        var instances = goals.GoalTeamMembers(project);
        TeamMemberActivationV1? ResolveTeamMember(string reference) =>
            instances.FirstOrDefault(instance => instance.InstanceId == reference)
            ?? GoalService.ResolveTeamMember(reference, instances, project);
        var graph = new FocusGraphProjection(name, documents, goalItems, tasks, teamMembers, areaLabels,
            task => ledgers.TryGetValue(task, out var ledger) ? ledger : ledgers[task] = SpawnedTaskLedger.Read(task.FolderPath),
            published, project?.Id, clock.GetUtcNow().UtcDateTime, ResolveTeamMember);
        if (query.Mentions == true) return SearchMentions(name, graph, query);
        var selection = Select(name, graph, query);
        return selection is null ? null : await metrics.MeasureAsync(project?.Id, graph, selection, query, ct);
    }

    private static GraphNeighbourhood SearchMentions(string project, FocusGraphProjection graph, FocusGraphQuery query)
    {
        var search = query.Q?.Trim() ?? "";
        var matches = graph.Nodes.Values
            .Where(node => node.Open != null && (node.Type is "document" or "decision" or "outcome" or "guardrail" or "report"
                || (node.Type == "card" && node.PlanGroup != null)))
            .Where(node => node.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || node.Key?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || node.PlannedKey?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)
            .OrderByDescending(node => search.Length > 0 && (Same(node.Key, search) || Same(node.PlannedKey, search)))
            .ThenByDescending(node => node.Activity)
            .ThenBy(node => node.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Id, StringComparer.Ordinal)
            .ToArray();
        // Keep each kind reachable on the initial browse. Search ranks across all kinds.
        var candidates = search.Length == 0
            ? matches.GroupBy(node => node.Type == "document" ? node.Kind : node.Type)
                .SelectMany(group => group.Take(5).Select((node, index) => (node, index)))
                .OrderBy(item => item.index).Select(item => item.node)
            : matches.AsEnumerable();
        var nodes = candidates.Take(query.NodeBudget).ToArray();
        return new(project, null, nodes, [], Facets(graph), new("none"),
            query.NodeBudget, matches.Length > nodes.Length, false);
    }

    private static GraphNeighbourhood? Select(string project, FocusGraphProjection graph, FocusGraphQuery query)
    {
        var focus = query.Focus == null
            ? graph.Nodes.Values.OrderBy(node => node.Type switch { "document" => 0, "outcome" or "guardrail" => 1, "card" => 2, _ => 3 })
                .ThenByDescending(node => node.Activity).ThenBy(node => node.Id, StringComparer.Ordinal).FirstOrDefault()
            : graph.Find(query.Focus);
        if (focus == null && query.Focus != null) return null;

        var scope = new GraphNeighbourhood(project, focus?.Id, [], [], Facets(graph), new(query.SizeBy),
            query.NodeBudget, false, false);
        if (focus == null) return scope;

        var relations = (query.Relations ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edges = graph.Edges.Where(edge => relations.Count == 0 || relations.Contains(edge.Label)).Select(edge => edge with
        {
            From = graph.Nodes[edge.From].Id,
            To = graph.Nodes[edge.To].Id,
        }).Distinct().ToArray();
        var neighbours = edges.SelectMany(edge => new[] { (Id: edge.From, Other: edge.To), (Id: edge.To, Other: edge.From) })
            .ToLookup(pair => pair.Id, pair => pair.Other, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { focus.Id };
        var types = (query.Types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visible = new List<GraphNode> { focus };
        var frontier = new[] { focus.Id };
        var omittedCards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matched = 1;

        for (var ring = 1; ring <= query.RingCount && frontier.Length > 0; ring++)
        {
            frontier = frontier.SelectMany(id => neighbours[id]).Where(visited.Add).ToArray();
            var candidates = frontier.Select(id => graph.Nodes[id]).Where(node => Matches(node, query, types))
                .OrderBy(node => node.Type).ThenBy(node => node.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(node => node.Id, StringComparer.Ordinal).ToArray();
            matched += candidates.Length;
            AddRing(visible, omittedCards, candidates, ring, query);
        }

        var ids = visible.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var drawn = new HashSet<GraphEdge>();
        foreach (var edge in edges)
        {
            var fromVisible = ids.Contains(edge.From);
            var toVisible = ids.Contains(edge.To);
            if (fromVisible && toVisible) drawn.Add(edge);
            else if (fromVisible && omittedCards.TryGetValue(edge.To, out var group))
                drawn.Add(new(edge.From, group, "grouped cards"));
            else if (toVisible && omittedCards.TryGetValue(edge.From, out group))
                drawn.Add(new(edge.To, group, "grouped cards"));
        }
        return scope with
        {
            Nodes = visible, Edges = drawn.OrderBy(edge => edge.From).ThenBy(edge => edge.To).ThenBy(edge => edge.Label).ToArray(),
            BudgetExceeded = matched > query.NodeBudget || matched > visible.Count - omittedCards.Values.Distinct().Count() + omittedCards.Count,
            HasRelations = neighbours.Contains(focus.Id),
            Lineage = query.Lineage == true ? FocusGraphLineage.Build(graph, focus) : null,
        };
    }

    private static void AddRing(List<GraphNode> visible, Dictionary<string, string> omitted,
        GraphNode[] candidates, int ring, FocusGraphQuery query)
    {
        var remaining = query.NodeBudget - visible.Count;
        if (remaining <= 0) return;
        var cards = candidates.Where(node => node.Type == "card").ToArray();
        var cardLimit = query.Lineage == true ? query.NodeBudget : query.Expand == ring ? 48 : 10 + (ring - 1) * 8;
        var group = cards.Length > cardLimit || cards.Length > 0 && candidates.Length > remaining;
        var capacity = remaining - (group ? 1 : 0);
        visible.AddRange(candidates.Where(node => node.Type != "card").Take(capacity).Select(node => node with { Ring = ring }));
        var pageSize = Math.Min(cardLimit, query.NodeBudget - visible.Count - (group ? 1 : 0));
        var pageCount = pageSize > 0 ? (cards.Length + pageSize - 1) / pageSize : 0;
        var page = query.Expand == ring && pageCount > 0 ? (query.Page ?? 0) % pageCount : 0;
        visible.AddRange(cards.Skip(page * pageSize).Take(pageSize).Select(node => node with { Ring = ring }));
        if (!group) return;

        var id = $"group:{ring}";
        var end = (page + 1) * pageSize;
        for (var index = 0; index < cards.Length; index++)
            if (index < page * pageSize || index >= end)
                omitted[cards[index].Id] = id;
        var count = cards.Length - Math.Min(pageSize, cards.Length - page * pageSize);
        visible.Add(new(id, "group", $"+{count} {(count == 1 ? "card" : "cards")}", Ring: ring, HiddenCards: count,
            NextPage: query.Expand != ring ? 0 : pageCount > 1 ? (page + 1) % pageCount : null));
    }

    private static bool Matches(GraphNode node, FocusGraphQuery query, HashSet<string> types)
    {
        if (types.Count > 0 && !types.Contains(node.Type)) return false;
        if (query.Kind != null && node.Kind != null && !Same(query.Kind, node.Kind)) return false;
        if (query.Area != null && node.Areas?.Contains(query.Area, StringComparer.OrdinalIgnoreCase) != true) return false;
        if (query.Owner != null && !Same(query.Owner, node.Type == "team-member" ? node.Key : node.Owner)) return false;
        if (query.State?.StartsWith($"{node.StateScope}:", StringComparison.OrdinalIgnoreCase) == true
            && !Same(query.State, $"{node.StateScope}:{node.State}")) return false;
        if (query.From == null && query.Until == null) return true;
        if (node.Activity is not { } activity || activity == default) return false;
        var date = DateOnly.FromDateTime(activity);
        return (query.From == null || date >= query.From) && (query.Until == null || date <= query.Until);
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static GraphFacets Facets(FocusGraphProjection graph)
    {
        static GraphOption[] Options(IEnumerable<GraphOption> values) => values.DistinctBy(option => option.Value)
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        var nodes = graph.Nodes.Values;
        return new(
            Options(nodes.Where(node => node.Kind != null).Select(node =>
                new GraphOption(node.Kind!, DocumentLifecycleMap.KindLabel(node.Kind) ?? "Dossier"))),
            Options(nodes.SelectMany(node => node.Areas ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(area => new GraphOption(area, graph.AreaLabels[area]))),
            Options(nodes.Where(node => node.StateScope != null && node.State != null).Select(node =>
                new GraphOption($"{node.StateScope}:{node.State}", node.StateLabel ?? node.State!))),
            Options(nodes.Select(node => node.Owner).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(owner => new GraphOption(owner, graph.Nodes.GetValueOrDefault($"team-member:{owner}")?.Title ?? owner))));
    }
}
