namespace AgentStudio.TeamMembers;

public sealed record InstallationDecision(string Id, string Type, string? Project, string? Card,
    DateTime OpenedAtUtc, DateTime? DueAtUtc, string Severity, string Action, string? Recommendation)
{
    internal const string DossierType = "dossier.decision-open";
    // The Dossier detail contract scopes point IDs to a project.
    internal string Key => Identity(Id, Type == DossierType ? Project : null);
    internal static string Identity(string id, string? dossierProject) =>
        dossierProject is null ? id : dossierProject + "/" + id;

    internal bool Urgent => Severity is "critical" or "urgent";
    internal DateTime? Deadline => DueAtUtc ?? (Urgent ? OpenedAtUtc.AddHours(24) : null);
}

public sealed record InstallationDecisionExit(string Id, DateTime ObservedAtUtc, string? SupersededBy, string? Project = null);

public sealed record InstallationDecisions(DateTime ObservedAtUtc, IReadOnlyList<InstallationDecision> Open,
    IReadOnlyList<string> Overdue, IReadOnlyList<string> Reminders, IReadOnlyList<InstallationDecisionExit> Exits,
    int Unavailable)
{
    public IReadOnlyList<InstallationDecision> Unconfirmed { get; init; } = [];
    public int Pending => Open.Count;
    public TimeSpan? OldestAge => Open.Count == 0 ? null : ObservedAtUtc - Open.Min(row => row.OpenedAtUtc);
    public IReadOnlyDictionary<string, int> BySeverity => Open.GroupBy(row => row.Severity)
        .ToDictionary(group => group.Key, group => group.Count());
    public int UrgentPast24Hours => Open.Count(row => row.Urgent && ObservedAtUtc - row.OpenedAtUtc > TimeSpan.FromHours(24));

    internal static InstallationDecisions Reconcile(DateTime now, IEnumerable<InstallationDecision> current,
        InstallationDecisions? previous, IReadOnlySet<string> reminded, int unavailable,
        Func<InstallationDecision, bool>? isUnconfirmed = null)
    {
        var prior = (previous?.Open ?? []).Concat(previous?.Unconfirmed ?? [])
            .ToDictionary(row => row.Key, StringComparer.Ordinal);
        var open = current.DistinctBy(row => row.Key).Select(row =>
                prior.TryGetValue(row.Key, out var old) && old.OpenedAtUtc < row.OpenedAtUtc
                    ? row with { OpenedAtUtc = old.OpenedAtUtc } : row)
            .OrderBy(row => row.OpenedAtUtc).ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
        var ids = open.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var absent = prior.Values.Where(row => !ids.Contains(row.Key)).ToLookup(row => isUnconfirmed?.Invoke(row) == true);
        var exits = absent[false].Select(row => new InstallationDecisionExit(row.Id, now,
                row.Card is null || row.Type == InstallationDecision.DossierType ? null
                    : open.FirstOrDefault(next => next.Type == row.Type
                        && next.Project == row.Project && next.Card == row.Card)?.Id, row.Project)).ToArray();
        var overdue = open.Where(row => row.Deadline <= now).ToArray();
        return new(now, open, overdue.Select(row => row.Key).ToArray(),
            overdue.Where(row => !reminded.Contains(row.Key)).Select(row => row.Key).ToArray(), exits, unavailable)
        {
            Unconfirmed = absent[true].ToArray(),
        };
    }
}
