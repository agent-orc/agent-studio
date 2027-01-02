using AgentStudio.Integration;
using AgentStudio.Pipeline;
using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5868: reads the cards connected with one card from the task index, the files of the card and
/// the record of stops. It starts no Git process and calls no model.
/// </summary>
public sealed class CardConnectionsReader(TaskScannerService scanner, CardDeliveryReader deliveries,
    ProjectSettingsService settings, TimeProvider clock)
{
    /// <param name="integration">The published Git verdict of the card; null before the first Git read.</param>
    /// <param name="canRead">Whether the person may read a card.</param>
    internal CardConnectionsResponse Read(TaskInfo card, TaskIntegrationStatus? integration, TaskReferenceIndex references,
        Func<TaskInfo, bool> canRead)
    {
        var self = card.Key ?? card.Id;
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TaskInfo? Find(string key) => references.Resolve(key) ?? scanner.FindJobInPublication(key, card.WatchPath);
        CardConnection? Show(string key, TaskInfo? found, CardConnection? facts = null)
        {
            if (found is not null && !canRead(found)) { hidden.Add(found.TaskKey); return null; }
            return (facts ?? new(key, null, null)) with { Key = found?.Key ?? found?.Id ?? key, Title = found?.Title, Lane = found?.State };
        }
        CardConnection[] Cards(IEnumerable<string> keys) => keys.Select(key => key.Trim()).Where(key => key.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(key => Show(key, Find(key))).OfType<CardConnection>().ToArray();

        var way = deliveries.ReadWay(card, integration);
        var incoming = references.Dependents(card.Key);
        var repairs = way.Repairs.Select(repair => Show(repair.Facts.Lane.Key, repair.Card, new(repair.Facts.Lane.Key, null, null,
            BroughtDelivery: way.Merge?.ThroughKey == repair.Facts.Lane.Key))).OfType<CardConnection>().ToArray();
        var needed = Cards(card.References.DependsOn.Select(edge => edge.Key));
        var builds = Cards(incoming.Where(link => link.Kind == TaskReferenceKinds.DependsOn).Select(link => link.SourceKey ?? link.SourceJobId));

        var repaired = new IntegrationConflictOwnership(scanner).RepairedSource(card);
        var listed = new HashSet<string>([self, .. new[] { repairs, needed, builds }.SelectMany(list => list).Select(item => item.Key)],
            StringComparer.OrdinalIgnoreCase);
        var relations = CardConnectionsPolicy.Others(card.References, incoming);
        if (repaired is not null) relations = relations.Prepend((repaired.Key ?? repaired.Id, CardRelations.RepairOf));
        var others = relations.Where(item => listed.Add(item.Key.Trim()))
            .Select(item => Show(item.Key.Trim(), Find(item.Key), new(item.Key, null, null, item.Relation)))
            .OfType<CardConnection>().ToArray();

        // A card that repairs the delivery carries the same change: it did not change the files at the same time.
        var skip = new HashSet<string>([self, .. way.Repairs.Select(repair => repair.Facts.Lane.Key)], StringComparer.OrdinalIgnoreCase);
        if (repaired is not null) skip.Add(repaired.Key ?? repaired.Id);
        var changes = CardFileChanges.Read(scanner, card.ProjectName);
        var now = clock.GetUtcNow();
        var same = CardConnectionsPolicy.SameFiles(way.Own.Stops, CardFileChanges.FilesOf(card),
            way.Own.Lane.Attempts.Select(attempt => (DateTimeOffset?)attempt.StartedAt).Min(),
            way.Merge is { } merge ? merge.At ?? CardFileChanges.MergedAt(card) : now, changes, skip, now);
        var shared = same.Cards.Select(item => Show(item.Key, Find(item.Key), new(item.Key, null, null, Files: item.Files)))
            .OfType<CardConnection>().ToArray();

        return new(TaskIntegrationBranch.Name(integration?.IntegrationBranch ?? settings.Get(card.ProjectName).IntegrationBranch),
            needed, builds, repairs, others, new(same.Rule, shared, same.BusyFiles, same.Gap),
            Cards(SubCards(card, changes).Where(key => !key.Equals(self, StringComparison.OrdinalIgnoreCase))), hidden.Count,
            card.Provenance?.Branch, card.CreatedAt, card.Dossier);
    }

    private static IEnumerable<string> SubCards(TaskInfo card, CardFileChanges changes)
    {
        if (TaskModes.IsConcept(card.Mode) && card.Dossier is { Path.Length: > 0 } dossier)
            return changes.Slices(dossier.Path).Select(slice => slice.Key ?? slice.Id);
        return PlanningCompletionGate.Applies(card.Mode)
            ? SpawnedTaskLedger.Read(card.FolderPath).Select(spawned => spawned.TargetKey ?? spawned.TargetJobId).OfType<string>() : [];
    }
}
