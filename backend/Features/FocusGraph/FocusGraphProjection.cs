using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;

namespace AgentStudio.FocusGraph;

/// <summary>One project snapshot, with adjacency and rollup membership indexed once.</summary>
internal sealed class FocusGraphProjection
{
    internal Dictionary<string, GraphNode> Nodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, TaskInfo> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, HashSet<string>> Rollups { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<GraphEdge> Edges { get; } = [];
    private Dictionary<string, string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal GraphNode? NorthStar { get; }
    internal Dictionary<string, string> AreaLabels { get; }
    private readonly Func<string, TeamMemberActivationV1?> _resolveTeamMember;

    internal GraphNode? Find(string id)
    {
        if (id.StartsWith(TimelineActors.TeamMemberPrefix, StringComparison.OrdinalIgnoreCase))
            id = "team-member:" + id[TimelineActors.TeamMemberPrefix.Length..];
        return Nodes.GetValueOrDefault(Aliases.GetValueOrDefault(id) ?? id);
    }

    internal FocusGraphProjection(string project, IReadOnlyList<WorkbenchListItem> documents,
        IReadOnlyList<GoalView> goals, IReadOnlyList<TaskInfo> cards, TeamMemberCatalogue teamMembers,
        Dictionary<string, string> areaLabels, Func<TaskInfo, IReadOnlyList<SpawnedTaskRecord>> spawns,
        IReadOnlyList<TeamMemberReportRecordV1> reports, string? projectId, DateTime now,
        Func<string, TeamMemberActivationV1?> resolveTeamMember)
    {
        AreaLabels = areaLabels;
        _resolveTeamMember = resolveTeamMember;
        var membership = new DossierMembership(cards, spawns);
        var documentKeys = documents.Where(doc => doc.Key != null)
            .GroupBy(doc => doc.Key!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => DocumentId(group.Single()), StringComparer.OrdinalIgnoreCase);
        var cardsByKey = cards.Where(card => !string.IsNullOrEmpty(card.Key))
            .GroupBy(card => card.Key!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);

        foreach (var task in cards)
        {
            var key = task.Key ?? task.Id;
            var id = CardId(task);
            if (!Cards.TryAdd(id, task)) continue;
            Nodes.Add(id, new(id, "card", task.Title, key, task.State, Areas: Areas(task.Tags),
                Activity: task.LastActivity == default ? task.CreatedAt : task.LastActivity,
                Open: task.TaskKey, Section: task.Dossier?.Section));
        }

        foreach (var goal in goals)
        {
            var id = GoalId(goal.Key);
            var activity = goal.History.LastOrDefault()?.At;
            Nodes[id] = new(id, goal.Type, goal.Title, goal.Key, goal.State, Owner: goal.Owner,
                Activity: DateTimeOffset.TryParse(activity, out var updated) ? updated.UtcDateTime : null,
                Open: goal.Key, Rank: goal.Rank, Health: goal.Health);
            AddTeamMembers(id, goal.Owner, goal.Contributors, teamMembers);
            if (goal.HeldAs != null) AddEdge(id, GoalId(goal.HeldAs), "then held as");
        }

        foreach (var document in documents)
        {
            var id = DocumentId(document);
            var state = document.State ?? document.Status;
            Nodes[id] = new(id, "document", document.Title, document.Key ?? document.Id, state,
                document.StateLabel ?? DocumentLifecycleMap.StateLabel(document.Kind, state),
                document.Kind ?? "dossier", document.Owner, Areas(document.Tags), document.UpdatedAtUtc, document.Id);
            AddTeamMembers(id, document.Owner, document.Contributors, teamMembers);
            foreach (var key in document.Goals) AddEdge(id, GoalId(key), "serves");
            if (document.Decision is { Outcome: "rework", RevisionTaskKey: { } revision }
                && Nodes.ContainsKey($"card:{revision}"))
                AddEdge($"card:{revision}", id, "changes document");
            foreach (var key in document.Review?.SupersededBy ?? [])
                if (documentKeys.TryGetValue(key, out var other))
                    AddEdge(id, other, "superseded by");

            AddDocumentCards(project, document, membership.Members(project, document), cardsByKey);
        }
        NorthStar = Nodes.GetValueOrDefault("document:nordstern");
        foreach (var task in Cards.Values)
        {
            foreach (var dependency in task.References.DependsOn)
                if (cardsByKey.TryGetValue(dependency.Key, out var parent))
                    AddEdge(CardId(task), CardId(parent), "depends on");
            if (task.CreatedAt >= now.AddDays(-30) && task.CreatedAt <= now
                && TimelineActors.IsTeamMember(task.CreatedBy))
            {
                var principal = task.CreatedBy.Trim();
                var actor = principal[(principal.IndexOf(':') + 1)..];
                var session = actor.LastIndexOf("/session:", StringComparison.Ordinal);
                if (session > 0) AddTeamMembers(CardId(task), null, [], teamMembers, actor[..session]);
            }
        }
        AddReports(projectId, documents, reports, teamMembers);
        Edges.RemoveWhere(edge => !Nodes.ContainsKey(edge.From) || !Nodes.ContainsKey(edge.To));
        AddPreviewCounts();
    }

    private void AddPreviewCounts()
    {
        var decisions = Edges.Where(edge => edge.Label == "contains" && Nodes[edge.To].Type == "decision")
            .ToLookup(edge => edge.From, edge => Nodes[edge.To], StringComparer.OrdinalIgnoreCase);
        foreach (var id in Nodes.Keys.ToArray())
        {
            var node = Nodes[id];
            if (node.Type is not ("document" or "decision")) continue;
            var members = Rollups.TryGetValue(id, out var rollup) ? rollup : [];
            Nodes[id] = node with
            {
                CompletedCards = members.Count(card => Cards.GetValueOrDefault(card)?.State is TaskStates.Completed or TaskStates.Archive),
                TotalCards = members.Count,
                PlannedCards = members.Count(card => Nodes[card].PlanGroup != null),
                OpenDecisions = node.Type == "document" ? decisions[id].Count(decision => decision.State == "open") : null,
                AssumedDecisions = node.Type == "document" ? decisions[id].Count(decision => decision.State == "assumed") : null,
            };
        }
    }

    private void AddDocumentCards(string project, WorkbenchListItem document, IReadOnlyList<DossierMember> members,
        IReadOnlyDictionary<string, TaskInfo> cardsByKey)
    {
        var doc = Nodes[DocumentId(document)];
        var decisions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Decision(string key, string title, string? state)
        {
            if (decisions.TryGetValue(key, out var existing)) return existing;
            var id = $"decision:{document.Id}:{key}";
            Nodes[id] = new(id, "decision", title, key, state, Kind: doc.Kind, Owner: doc.Owner,
                Areas: doc.Areas, Activity: doc.Activity, Open: document.Id);
            AddEdge(doc.Id, id, "contains");
            decisions.Add(key, id);
            if (state == "assumed" && doc.Owner is { Length: > 0 } owner)
                AddEdge(TeamMemberId(owner), id, "awaits confirmation");
            return id;
        }

        foreach (var decision in document.DecisionEntries ?? [])
        {
            var id = Decision(decision.Id, decision.Title, decision.Status);
            if (!string.IsNullOrWhiteSpace(decision.DecisionId))
                decisions.TryAdd(decision.DecisionId, id);
            foreach (var goal in decision.GoalCriteria)
                AddEdge(id, GoalId(goal), "uses as criterion");
        }
        foreach (var alias in (document.DecisionEntries ?? []).Where(decision => decision.DecisionId != null)
            .GroupBy(decision => decision.DecisionId!, StringComparer.OrdinalIgnoreCase))
        {
            var aliasId = $"decision:{document.Id}:{alias.Key}";
            if (!Nodes.ContainsKey(aliasId) && alias.Take(2).ToArray() is [var decision])
                Aliases.TryAdd(aliasId, $"decision:{document.Id}:{decision.Id}");
        }
        foreach (var response in document.RecordedResponses)
            if (decisions.GetValueOrDefault(response.DecisionId) is null)
                Decision(response.DecisionId, response.DecisionId, document.DecisionStage);

        void LinkCard(string id, string? decision)
        {
            AddEdge(doc.Id, id, "contains");
            AddRollup(doc.Id, id);
            if (string.IsNullOrWhiteSpace(decision)) return;
            var decisionId = Decision(decision, decision, null);
            AddEdge(decisionId, id, "shapes");
            AddRollup(decisionId, id);
        }

        string PlanGroup(ConceptImplementationTask draft, string? decision, string? section) =>
            decision is not null && decisions.TryGetValue(decision, out var id)
                ? Nodes[id].Title : decision ?? section ?? draft.Section ?? "Other planned cards";

        void LinkTask(TaskInfo task, ConceptImplementationTask? draft)
        {
            var id = CardId(task);
            if (!Nodes.TryGetValue(id, out var node)) return;
            var decision = task.Dossier?.Decision ?? draft?.DecisionId;
            LinkCard(id, decision);
            Nodes[id] = node with
            {
                Kind = doc.Kind,
                Owner = doc.Owner,
                Areas = (node.Areas ?? []).Concat(doc.Areas ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Section = task.Dossier?.Section ?? draft?.Section,
                PlannedKey = draft?.Id ?? node.PlannedKey,
                PlanGroup = draft is null ? node.PlanGroup : PlanGroup(draft, decision, task.Dossier?.Section),
            };
        }

        var promoted = new Dictionary<int, string>();
        foreach (var member in members)
        {
            ConceptImplementationTask? draft = null;
            if (member.ImplementationIndex is { } index && index >= 0 && index < document.ImplementationTasks.Count)
            {
                draft = document.ImplementationTasks[index];
                if (promoted.TryAdd(index, CardId(member.Task)))
                    Aliases[$"planned:{document.Id}:{index}"] = CardId(member.Task);
            }
            LinkTask(member.Task, draft);
        }

        // Older descriptors listed card keys directly. An explicit primary
        // Dossier on the card takes precedence over that historical reference.
        foreach (var key in document.ImplementationTaskKeys.Concat(document.Decision?.SpawnedTaskKeys ?? []))
            if (cardsByKey.TryGetValue(key, out var task)
                && task.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(task.Dossier?.Path))
                LinkTask(task, null);

        for (var index = 0; index < document.ImplementationTasks.Count; index++)
        {
            if (promoted.ContainsKey(index)) continue;
            var draft = document.ImplementationTasks[index];
            var id = $"planned:{document.Id}:{index}";
            Nodes.Add(id, new(id, "card", draft.Title, draft.Id, "planned", "Planned",
                doc.Kind, doc.Owner, doc.Areas, doc.Activity, document.Id, draft.Section));
            LinkCard(id, draft.DecisionId);
            Nodes[id] = Nodes[id] with { PlanGroup = PlanGroup(draft, draft.DecisionId, draft.Section) };
        }

        string DraftId(int index) => promoted.GetValueOrDefault(index) ?? $"planned:{document.Id}:{index}";
        var byDraftId = document.ImplementationTasks.Select((draft, index) => (draft.Id, Index: index))
            .Where(item => !string.IsNullOrWhiteSpace(item.Id)).ToLookup(item => item.Id, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < document.ImplementationTasks.Count; index++)
        {
            if (promoted.ContainsKey(index)) continue;
            var draft = document.ImplementationTasks[index];
            foreach (var dependency in draft.DependsOn ?? [])
                if (byDraftId[dependency].Take(2).ToArray() is [{ Index: var parent }])
                    AddEdge(DraftId(index), DraftId(parent), "depends on");
            foreach (var dependency in draft.ExternalDependsOn ?? [])
                if (cardsByKey.TryGetValue(dependency, out var card))
                    AddEdge(DraftId(index), CardId(card), "depends on");
        }
    }

    private void AddTeamMembers(string node, string? owner, IEnumerable<string> contributors, TeamMemberCatalogue teamMembers, string? creator = null)
    {
        void Link(string? teamMember, string label)
        {
            if (string.IsNullOrWhiteSpace(teamMember)) return;
            var id = AddTeamMember(teamMember, teamMembers);
            AddEdge(id, node, label);
        }
        Link(owner, "owns");
        Link(creator, "opened");
        foreach (var teamMember in contributors)
            if (!string.Equals(teamMember, owner, StringComparison.OrdinalIgnoreCase))
                Link(teamMember, "contributes to");
    }

    private void AddReports(string? projectId, IReadOnlyList<WorkbenchListItem> documents,
        IReadOnlyList<TeamMemberReportRecordV1> reports, TeamMemberCatalogue teamMembers)
    {
        if (projectId is null) return;
        var documentsByGoal = documents.SelectMany(doc => doc.Goals.Select(key => (Key: key, Doc: DocumentId(doc))))
            .ToLookup(item => item.Key, item => item.Doc, StringComparer.OrdinalIgnoreCase);
        var latest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var report in reports.OrderByDescending(row => row.PublishedAtUtc))
        {
            var teamMember = report.InstanceId is { } instance && _resolveTeamMember(instance) is not null
                ? instance : report.TeamMemberId;
            var teamMemberNode = TeamMemberId(teamMember);
            var id = $"report:{report.Id}";
            var current = latest.Add(teamMemberNode);
            var measured = report.GoalReports.Where(row => row.ProjectId == projectId && Nodes.ContainsKey(GoalId(row.Key))).ToArray();
            if (!current && measured.Length == 0) continue;
            Nodes[id] = new(id, "report", $"{teamMembers.Find(report.RoleId)?.Descriptor.Title ?? report.RoleId} report",
                State: report.State, Activity: report.PublishedAtUtc, Open: report.Id, ReportTeamMember: _resolveTeamMember(teamMember)?.InstanceId ?? teamMember);
            if (current) AddEdge(AddTeamMember(teamMember, teamMembers), id, "published last");
            foreach (var row in measured)
            {
                AddEdge(id, GoalId(row.Key), "measures");
                foreach (var doc in documentsByGoal[row.Key]) AddEdge(id, doc, "measures its goals");
            }
        }
    }

    private string TeamMemberId(string reference) => $"team-member:{_resolveTeamMember(reference)?.InstanceId ?? reference}";

    private string AddTeamMember(string reference, TeamMemberCatalogue teamMembers)
    {
        var instance = _resolveTeamMember(reference);
        var open = instance?.InstanceId ?? reference;
        var id = $"team-member:{open}";
        var title = instance?.DisplayName ?? teamMembers.Find(instance?.RoleId ?? reference)?.Descriptor.Title ?? reference;
        Nodes.TryAdd(id, new(id, "team-member", title, instance?.Handle ?? reference, Open: open));
        if (instance?.InstanceId is not null) Aliases[$"team-member:{reference}"] = id;
        return id;
    }

    private string[] Areas(IEnumerable<string> tags) => tags.Where(AreaLabels.ContainsKey).ToArray();

    private void AddEdge(string from, string to, string label)
    {
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) Edges.Add(new(from, to, label));
    }

    private void AddRollup(string node, string card)
    {
        if (!Rollups.TryGetValue(node, out var cards)) Rollups[node] = cards = new(StringComparer.OrdinalIgnoreCase);
        cards.Add(card);
    }

    private static string DocumentId(WorkbenchListItem document) => $"document:{document.Id}";
    private static string GoalId(string key) => $"goal:{key}";
    private static string CardId(TaskInfo card) => $"card:{card.Key ?? card.Id}";
}
