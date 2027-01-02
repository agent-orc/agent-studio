using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// AGT-5768: which of a team member role's declared skills reach one session, by session kind
/// (<c>report</c>, <c>investigation</c>, <c>alarm</c>, <c>trigger</c>, <c>manual</c>) alone. Unlike
/// <see cref="RunSkillPolicy"/> this ignores modes and repository paths: a package matches only
/// through <c>triggers.sessions</c>. See docs/system/contracts/role-skills.md, Team member sessions.
/// </summary>
public static class TeamMemberSkillPolicy
{
    /// <summary>Estimated tokens available to session-kind skills, computed as <c>(chars+3)/4</c> by the caller.</summary>
    public const int Budget = 3000;

    /// <summary>
    /// One candidate per declaration, in the order role declarations are checked. A required
    /// declaration is placed first, both for budget priority and in the returned order; ties
    /// break by ascending estimated token count, then ordinal skill id.
    /// </summary>
    public static IReadOnlyList<RunSkillCandidate> Select(IReadOnlyList<TeamMemberSkillDeclaration>? declarations,
        string roleId, IReadOnlyList<TeamMemberSkillEntry> catalogue, string sessionKind)
    {
        if (declarations is not { Count: > 0 }) return [];

        var reasoned = declarations.Select(declaration =>
        {
            var entry = catalogue.FirstOrDefault(item => item.SkillId == declaration.SkillId);
            var reason = entry is null || entry.TokenCount is null ? RunSkillSelection.SourceMissing
                : !entry.Roles.Contains(roleId, StringComparer.Ordinal) ? RunSkillSelection.NotInRole
                : !entry.Sessions.Contains(sessionKind, StringComparer.Ordinal) ? RunSkillSelection.ExcludedSession
                : RunSkillSelection.Included;
            return new RunSkillCandidate(declaration.SkillId, entry?.Version, entry?.ContentDigest, entry?.TokenCount, reason)
                { Required = declaration.Required };
        }).ToArray();

        var final = new RunSkillCandidate[reasoned.Length];
        var remaining = Budget;
        var order = Enumerable.Range(0, reasoned.Length)
            .OrderByDescending(index => reasoned[index].Required)
            .ThenBy(index => reasoned[index].TokenCount ?? int.MaxValue)
            .ThenBy(index => reasoned[index].SkillId, StringComparer.Ordinal);
        foreach (var index in order)
        {
            var candidate = reasoned[index];
            if (candidate.Reason != RunSkillSelection.Included || candidate.TokenCount is not { } tokens)
            {
                final[index] = candidate;
                continue;
            }
            if (tokens > remaining)
            {
                final[index] = candidate with { Reason = RunSkillSelection.OmittedBudget };
                continue;
            }
            remaining -= tokens;
            final[index] = candidate;
        }

        return final.OrderByDescending(candidate => candidate.Required)
            .ThenBy(candidate => candidate.SkillId, StringComparer.Ordinal).ToArray();
    }
}
