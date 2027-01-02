namespace AgentStudio.Deploy;

internal static class QuickRollback
{
    internal static bool Pending(QuickChangeRecord record)
        => record.State is QuickChangeStates.Live or QuickChangeStates.Tested && record.Reason is not null;

    internal static bool ContainsTip(IReadOnlyList<(QuickChangeRecord Record, string Reason)> stack, string? tip)
        => tip is not null && stack.Any(item => string.Equals(item.Record.QuickCommit, tip, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<(QuickChangeRecord Record, string Reason)> Affected(
        QuickChangeRecord root, IReadOnlyList<QuickChangeRecord> records)
    {
        var affected = new List<(QuickChangeRecord Record, string Reason)> { (root, root.Reason ?? string.Empty) };
        var live = records.Where(record => record.Live is not null && record.Target == root.Target
            && record.State is QuickChangeStates.Live or QuickChangeStates.Tested).ToArray();
        for (var i = 0; i < affected.Count; i++)
        {
            var below = affected[i].Record;
            if (below.QuickCommit is null) continue;
            affected.AddRange(live.Where(record => affected.All(item => item.Record.CardKey != record.CardKey)
                    && string.Equals(record.BaseCommit, below.QuickCommit, StringComparison.OrdinalIgnoreCase)).ToArray()
                .Select(record => (record, QuickChangeWatchPolicy.BuiltOn(below.CardKey))));
        }
        return affected;
    }

    // Persist the cause before offering work. The same workers resume after a restart.
    internal static QuickChangeRecord? Request(DeployStore store, QuickChangeService quick, string project, string key,
        string name, string[] above)
    {
        var records = store.ReadQuickChanges(project);
        var record = records.FirstOrDefault(item => item.CardKey == key);
        if (record is null || record.State == QuickChangeStates.TakenBack || Pending(record)) return record;
        if (record.State is not (QuickChangeStates.Live or QuickChangeStates.Tested)
            || record.Live is null) return null;
        var stack = Affected(record, records);
        if (!quick.StillLive(record, stack, records)
            || !stack.Skip(1).Select(item => item.Record.CardKey).ToHashSet(StringComparer.Ordinal).SetEquals(above))
            return null;
        var pending = record with { Reason = $"Undone by {name}" };
        return store.SaveQuickChange(pending, current => current?.State == record.State && current.Reason is null)
            ? pending : quick.Record(project, key) is { } updated && (Pending(updated) || updated.State == QuickChangeStates.TakenBack)
                ? updated : null;
    }
}
