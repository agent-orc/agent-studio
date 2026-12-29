using AgentStudio.TeamMembers;

namespace AgentStudio.Security;

/// <summary>
/// The duration of a team's standing grants (AGT-5466). The Owner chooses it once per workspace with a
/// fresh step-up; activation, attribute changes and renewal then use it. A grant without an end date
/// pauses when its member completed no run for 30 days, and a renewal continues it.
/// </summary>
public sealed partial class AccessSecurityStore
{
    /// <summary>
    /// Renews every member with an active identity and names the others in <c>SkippedIds</c>. It never creates or
    /// enables an identity, and it consumes the step-up only when at least one member has one.
    /// </summary>
    public (IReadOnlyList<StandingGrant> Renewed, IReadOnlyList<string> SkippedIds) RenewTeamMemberTeamGrants(
        string workspaceId, IReadOnlyCollection<string> activeTeamMemberIds, HumanPrincipal owner)
        => RenewTeamGrants(workspaceId, activeTeamMemberIds, owner, duration: null);

    /// <summary>
    /// Stores the duration and renews the grants of the given members with it, in one save and with one step-up.
    /// Members without an active identity are named in <c>SkippedIds</c>; the choice is saved even when none has one.
    /// </summary>
    public (IReadOnlyList<StandingGrant> Renewed, IReadOnlyList<string> SkippedIds) SetTeamGrantDuration(
        string workspaceId, string? duration, IReadOnlyCollection<string> activeTeamMemberIds, HumanPrincipal owner)
    {
        if (duration is null || !TeamGrantDurations.All.Contains(duration))
            throw new SecurityOperationException(400, "invalid-grant-duration",
                $"Choose one of {string.Join(", ", TeamGrantDurations.All)}.");
        return RenewTeamGrants(workspaceId, activeTeamMemberIds, owner, duration);
    }

    private (IReadOnlyList<StandingGrant> Renewed, IReadOnlyList<string> SkippedIds) RenewTeamGrants(
        string workspaceId, IReadOnlyCollection<string> activeTeamMemberIds, HumanPrincipal owner, string? duration)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, owner.User.Id);
            var members = activeTeamMemberIds.Distinct(StringComparer.Ordinal)
                .Select(id => (Id: id, Account: FindActiveTeamMemberLocked(next, workspaceId, id))).ToList();
            var accounts = members.Select(member => member.Account).OfType<ServiceAccount>().ToList();
            var skippedIds = members.Where(member => member.Account is null).Select(member => member.Id).ToList();
            if (duration is null && accounts.Count == 0) throw TeamMemberPrincipalNotFound();
            if (duration is null)
                ConsumeStepUpLocked(next, owner, StepUpActions.TeamGrantsRenew, "Verify a second factor before renewing the team grants.");
            else
                ConsumeStepUpLocked(next, owner, StepUpActions.TeamGrantDurationChange, "Verify a second factor before changing how long the team grants last.");
            var now = Now;
            var previous = TeamGrantDurationLocked(next, workspaceId);
            if (duration is not null)
            {
                next.TeamGrantDurations.RemoveAll(setting => setting.WorkspaceId == workspaceId);
                next.TeamGrantDurations.Add(new(workspaceId, duration, now, owner.User.Id));
            }
            var current = duration ?? previous;
            var renewed = new List<(string Action, StandingGrant Grant)>();
            foreach (var account in accounts)
            {
                if (CurrentGrantLocked(next, account.Id) is not { } grant) continue;
                var state = OperatorPolicy.State(grant, now);
                if (state == StandingGrantStates.Expired)
                {
                    var replacement = NewTeamMemberGrant(account.Id, grant.Operations,
                        grant.Scope.Projects ?? account.TeamMemberProjects ?? ["*"], owner.User.Id, now, current);
                    next.StandingGrants.Add(replacement);
                    renewed.Add(("standing-grant.create", replacement));
                    continue;
                }
                var updated = TeamGrantPolicy.WithDuration(grant, current, now) with { RenewedAt = now, RenewedBy = owner.User.Id };
                next.StandingGrants[next.StandingGrants.IndexOf(grant)] = updated;
                renewed.Add((state == StandingGrantStates.Paused ? "standing-grant.continue" : "standing-grant.renew", updated));
            }
            SaveLocked(next);
            var grantIds = renewed.Select(row => row.Grant.Id).ToList();
            if (duration is not null)
                AppendIamAudit(owner.User.Id, "team-member.grants.set-duration", TeamMemberAuditTargetKind, workspaceId,
                    new { duration, previous, grantIds });
            foreach (var (action, grant) in renewed) AuditTeamMemberGrant(owner.User.Id, action, grant);
            AppendIamAudit(owner.User.Id, "team-member.grants.renew-team", TeamMemberAuditTargetKind, workspaceId,
                new { grantIds, duration = current, skippedIds });
            return (renewed.Select(row => row.Grant).ToList(), skippedIds);
        }
    }

    /// <summary>The duration the Owner chose for the workspace, or the default.</summary>
    internal string TeamGrantDuration(string workspaceId)
    {
        lock (_gate) return TeamGrantDurationLocked(StateLocked(), workspaceId);
    }

    /// <summary>
    /// The rights of the given members, over the grants a team renewal extends. <c>EndsAtUtc</c> is the first
    /// end among the dated grants; a past time means that a member already lost its permission.
    /// </summary>
    public TeamGrantOverview TeamGrants(string workspaceId, IReadOnlyCollection<string> activeTeamMemberIds)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            var grants = activeTeamMemberIds.Distinct(StringComparer.Ordinal)
                .Select(id => (Id: id, Account: TeamAccounts(state, workspaceId).FirstOrDefault(account => MatchesTeamMember(account, id))))
                .Where(row => row.Account is not null)
                .Select(row => (row.Id, Grant: CurrentGrantLocked(state, row.Account!.Id)))
                .Where(row => row.Grant is not null).Select(row => (row.Id, Grant: row.Grant!)).ToList();
            return new(TeamGrantDurationLocked(state, workspaceId),
                grants.Where(row => !row.Grant.UntilEnded).Min(row => (DateTime?)row.Grant.ExpiresAt),
                grants.Any(row => row.Grant.UntilEnded),
                grants.Where(row => OperatorPolicy.State(row.Grant, now) == StandingGrantStates.Paused)
                    .Select(row => new PausedTeamGrant(row.Id, row.Grant.PausedAt ?? row.Grant.ExpiresAt)).ToList());
        }
    }

    /// <summary>Per workspace the next end of a live dated team grant within <paramref name="notice"/>.</summary>
    internal IReadOnlyList<EndingTeamGrants> TeamGrantsEndingWithin(TimeSpan notice)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            return state.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.TeamMember
                    && account.DisabledAt is null && account.TeamMemberWorkspaceId is not null)
                .Select(account => (Workspace: account.TeamMemberWorkspaceId!, Grant: CurrentGrantLocked(state, account.Id)))
                .Where(row => row.Grant is { UntilEnded: false } grant && OperatorPolicy.IsLive(grant, now) && grant.ExpiresAt <= now + notice)
                .GroupBy(row => row.Workspace, StringComparer.Ordinal)
                .Select(group => new EndingTeamGrants(group.Key, group.Min(row => row.Grant!.ExpiresAt), group.Count())).ToList();
        }
    }

    /// <summary>Whether the workspace has a grant without an end date that has not paused.</summary>
    internal bool HasTeamGrantsToReview(string workspaceId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            return TeamAccounts(state, workspaceId).Any(account => CurrentGrantLocked(state, account.Id) is { UntilEnded: true, PausedAt: null });
        }
    }

    /// <summary>
    /// Applies the members' last completed runs to their grants without an end date: each run moves the
    /// deadline, and a member without a run for 30 days loses the grant until the Owner continues it.
    /// </summary>
    internal void ReviewTeamGrants(string workspaceId, IReadOnlyDictionary<string, DateTime?> lastRuns)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var now = Now;
            var changed = false;
            var paused = new List<(StandingGrant Grant, DateTime? LastRunAt)>();
            foreach (var (id, lastRun) in lastRuns)
            {
                if (TeamAccounts(next, workspaceId).FirstOrDefault(account => MatchesTeamMember(account, id)) is not { } account
                    || CurrentGrantLocked(next, account.Id) is not { } grant) continue;
                var reviewed = TeamGrantPolicy.Review(grant, lastRun, now);
                if (reviewed == grant) continue;
                next.StandingGrants[next.StandingGrants.IndexOf(grant)] = reviewed;
                changed = true;
                if (reviewed.PausedAt is not null) paused.Add((reviewed, lastRun));
            }
            if (!changed) return;
            SaveLocked(next);
            foreach (var (grant, lastRunAt) in paused)
                AppendIamAudit(null, "standing-grant.pause", "standing-grant", grant.Id,
                    new { grant.PrincipalId, grant.PausedAt, lastRunAt, reason = "no completed run for 30 days" });
        }
    }

    private static IEnumerable<ServiceAccount> TeamAccounts(SecurityState state, string workspaceId)
        => state.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.TeamMember
            && account.TeamMemberWorkspaceId == workspaceId && account.DisabledAt is null);

    private static string TeamGrantDurationLocked(SecurityState state, string workspaceId)
        => state.TeamGrantDurations.FirstOrDefault(setting => setting.WorkspaceId == workspaceId)?.Duration
            ?? TeamGrantDurations.Default;
}
