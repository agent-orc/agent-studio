namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    /// <summary>
    /// Decisions whose version set names a version of this team (AGT-4965). A decision whose runs
    /// used several versions of the team is returned once and counts for each of them.
    /// </summary>
    public IReadOnlyList<StudioDecisionRecord> TeamDecisions(string teamId) =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM json_each(d.versions)
                WHERE json_extract(value, '$.kind') = 'team' AND json_extract(value, '$.id') = $key)
            """, teamId);

    /// <summary>
    /// Decisions of these projects without any team version, mostly written before AGT-4975.
    /// They stay out of the per-version figures.
    /// </summary>
    public IReadOnlyList<StudioDecisionRecord> DecisionsWithoutTeamVersion(IReadOnlyCollection<string> projects)
    {
        if (projects.Count == 0) return [];
        var keys = projects.Select(project => ProjectKey(project) ?? project).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ReadWhere("""
            d.project IS NOT NULL AND NOT EXISTS (SELECT 1 FROM json_each(d.versions)
                WHERE json_extract(value, '$.kind') = 'team')
            """, "").Where(record => record.Project is { } project && keys.Contains(project)).ToArray();
    }
}
