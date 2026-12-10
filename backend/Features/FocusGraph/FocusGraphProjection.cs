using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Personas;
using AgentStudio.Pipeline;

namespace AgentStudio.FocusGraph;

/// <summary>One project snapshot, with adjacency and rollup membership indexed once.</summary>
internal sealed class FocusGraphProjection
{
    internal Dictionary<string, GraphNode> Nodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, TaskInfo> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, HashSet<string>> Rollups { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<GraphEdge> Edges { get; } = [];
    internal Dictionary<string, string> AreaLabels { get; }

    internal FocusGraphProjection(string project, IReadOnlyList<WorkbenchListItem> documents,
        IReadOnlyList<GoalView> goals, IReadOnlyList<TaskInfo> cards, PersonaCatalogue personas,
        Dictionary<string, string> areaLabels, Func<TaskInfo, IReadOnlyList<SpawnedTaskRecord>> spawns)
    {
        AreaLabels = areaLabels;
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
                Open: goal.Key);
            AddPersonas(id, goal.Owner, goal.Contributors, personas);
            if (goal.HeldAs != null) AddEdge(id, GoalId(goal.HeldAs), "then held as");
        }

        foreach (var document in documents)
        {
            var id = DocumentId(document);
            var state = document.State ?? document.Status;
            Nodes[id] = new(id, "document", document.Title, document.Key ?? document.Id, state,
                document.StateLabel ?? DocumentLifecycleMap.StateLabel(document.Kind, state),
                document.Kind ?? "dossier", document.Owner, Areas(document.Tags), document.UpdatedAtUtc, document.Id);
            AddPersonas(id, document.Owner, document.Contributors, personas);
            foreach (var key in document.Goals) AddEdge(id, GoalId(key), "serves");
            foreach (var key in document.Review?.SupersededBy ?? [])
                if (documentKeys.TryGetValue(key, out var other))
                    AddEdge(id, other, "superseded by");

            AddDocumentCards(project, document, membership.Members(project, document), cardsByKey);
        }
        Edges.RemoveWhere(edge => !Nodes.ContainsKey(edge.From) || !Nodes.ContainsKey(edge.To));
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
            return id;
        }

        foreach (var decision in document.DecisionEntries ?? [])
        {
            var id = Decision(decision.Id, decision.Title, decision.Status);
            if (!string.IsNullOrWhiteSpace(decision.DecisionId))
                decisions.TryAdd(decision.DecisionId, id);
        }
        foreach (var response in document.RecordedResponses)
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

        void LinkTask(TaskInfo task, ConceptImplementationTask? draft)
        {
            var id = CardId(task);
            if (!Nodes.TryGetValue(id, out var node)) return;
            Nodes[id] = node with
            {
                Kind = doc.Kind,
                Owner = doc.Owner,
                Areas = (node.Areas ?? []).Concat(doc.Areas ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Section = task.Dossier?.Section ?? draft?.Section,
            };
            LinkCard(id, task.Dossier?.Decision ?? draft?.DecisionId);
        }

        var promoted = new HashSet<int>();
        foreach (var member in members)
        {
            ConceptImplementationTask? draft = null;
            if (member.ImplementationIndex is { } index && index >= 0 && index < document.ImplementationTasks.Count)
            {
                draft = document.ImplementationTasks[index];
                promoted.Add(index);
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
            if (promoted.Contains(index)) continue;
            var draft = document.ImplementationTasks[index];
            var id = $"planned:{document.Id}:{index}";
            Nodes.Add(id, new(id, "card", draft.Title, draft.Id, "planned", "Planned",
                doc.Kind, doc.Owner, doc.Areas, doc.Activity, document.Id, draft.Section));
            LinkCard(id, draft.DecisionId);
        }
    }

    private void AddPersonas(string node, string? owner, IEnumerable<string> contributors, PersonaCatalogue personas)
    {
        void Link(string? persona, string label)
        {
            if (string.IsNullOrWhiteSpace(persona)) return;
            var id = $"persona:{persona}";
            Nodes.TryAdd(id, new(id, "persona", personas.Find(persona)?.Descriptor.Title ?? persona, persona, Open: persona));
            AddEdge(id, node, label);
        }
        Link(owner, "owns");
        foreach (var persona in contributors)
            if (!string.Equals(persona, owner, StringComparison.OrdinalIgnoreCase))
                Link(persona, "contributes to");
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
