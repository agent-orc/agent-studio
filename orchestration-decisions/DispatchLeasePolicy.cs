namespace AgentStudio.OrchestrationDecisions;

public sealed record DispatchLeaseWindow(string Key, string TeamMember, int Epoch, DateTimeOffset OpenedAt);
public sealed record DispatchLiveWaveResult(string Key, int Epoch, string TeamMember, double? Value, bool Complete);
public sealed record DispatchChallenger(string TeamMember, string Strategy, DispatchCompetitionFacts Facts);
public sealed record DispatchGuardSample(string Digest, int Cards, double? LiveConflictsPer100,
    double? BaselineShadowConflictsPer100, bool SameCards);
public sealed record DispatchGuardFallback(string Id, string TeamMember, string Sample, DateTimeOffset At);
public sealed record DispatchLeaseState(string Champion = "queue-keeper", string? Challenger = null,
    int Epoch = 0, bool ChallengerNext = false, bool Stopped = false, string? Pinned = null,
    DispatchGuardFallback? Guard = null, string? UndoneSample = null)
{
    public IReadOnlyList<DispatchLeaseWindow> Windows { get; init; } = [];

    public HashSet<string> AvailablePlanners(IReadOnlyList<DispatchChallenger> candidates, IReadOnlySet<string> scoped)
    {
        var available = candidates.Where(c => scoped.Contains(c.TeamMember) && c.Strategy != DispatchStrategies.PackageThenChain
                && DispatchCompetitionPolicy.Evaluate(c.Facts).EligibleForAlternatingLive)
            .Select(c => c.TeamMember).ToHashSet(StringComparer.Ordinal);
        if (scoped.Contains(Champion)) available.Add(Champion);
        if (Challenger is { } rival && scoped.Contains(rival)) available.Add(rival);
        available.Add("queue-keeper");
        return available;
    }
}
public sealed record DispatchLeaseFacts(DateTimeOffset Now, string? Wave, string? CurrentTeamMember,
    IReadOnlyList<DispatchChallenger> Challengers, IReadOnlyList<string> Available,
    IReadOnlyList<DispatchLiveWaveResult> Results, DispatchGuardSample Guard,
    string? OwnerAction = null, string? OwnerTeamMember = null, string? ExpectedGuard = null);
public sealed record DispatchLeaseDecision(DispatchLeaseState State, string TeamMember, string Window,
    string Reason, bool Allowed = true, int? FeedImportance = null)
{
    internal const string AssignmentUnavailable = "assigned-team-member-unavailable";
    public string AuthorityTier => "T1";

    public bool CanApplyWith(DispatchLeaseOccurrence occurrence, IReadOnlySet<string> scopedPlanners)
    {
        // A pause handoff depends on availability at collection. A resume need not advance the lease fence.
        if (Reason == AssignmentUnavailable)
            return occurrence.State.AvailablePlanners(occurrence.Facts.Challengers, scopedPlanners)
                .SetEquals(occurrence.Facts.Available);
        return TeamMember == "queue-keeper" || scopedPlanners.Contains(TeamMember);
    }
}
public sealed record DispatchLeaseOccurrence(DispatchLeaseState State, DispatchLeaseFacts Facts,
    long ExpectedFence, DateTimeOffset? LeaseExpiresAt);

/// <summary>Project-local competition and owner controls. Hosts freeze evidence and fence the returned lease.</summary>
public static class DispatchLeasePolicy
{
    public static string Window(string? wave, DateTimeOffset now)
        => string.IsNullOrWhiteSpace(wave) ? $"day:{now.UtcDateTime:yyyy-MM-dd}" : "wave:" + wave;

    public static DispatchLeaseDecision Decide(DispatchLeaseState state, DispatchLeaseFacts facts)
    {
        var window = Window(facts.Wave, facts.Now);
        var old = state;
        if (facts.OwnerAction is { } action)
        {
            if (action == "pin")
            {
                if (facts.OwnerTeamMember is not { } teamMember || !facts.Available.Contains(teamMember)
                    || facts.Challengers.Any(c => c.TeamMember == teamMember && c.Strategy == DispatchStrategies.PackageThenChain))
                    return new(old, facts.CurrentTeamMember ?? "queue-keeper", window, "team-member-not-authorized", false);
                state = state with { Pinned = teamMember, Stopped = true };
            }
            else if (action == "stop") state = state with { Stopped = true, Pinned = facts.CurrentTeamMember ?? state.Champion };
            else if (action == "undo-guard" && state.Guard is { } guard && guard.Id == facts.ExpectedGuard
                && facts.Available.Contains(guard.TeamMember))
            {
                state = state with { Guard = null, UndoneSample = guard.Sample };
                if (!state.Windows.Any(w => w.Key == window))
                    state = state with { Windows = [.. state.Windows, new(window, guard.TeamMember, state.Epoch, facts.Now)] };
                return new(state, guard.TeamMember, window, "guard-undone");
            }
            else return new(old, facts.CurrentTeamMember ?? "queue-keeper", window, "stale-or-unknown-control", false);
        }

        var sample = facts.Guard;
        var exceeds = DispatchCompetitionPolicy.Evaluate(new(null, null, 0, 0, 0, false,
            sample.Cards, sample.LiveConflictsPer100, sample.BaselineShadowConflictsPer100, sample.SameCards)).GuardExceeded;
        if (state.Guard is null && facts.CurrentTeamMember is { } current && current != "queue-keeper"
            && sample.Digest != state.UndoneSample && exceeds)
        {
            var fallback = new DispatchGuardFallback($"guard:{state.Epoch}:{sample.Digest}", current, sample.Digest, facts.Now);
            return new(state with { Guard = fallback }, "queue-keeper", window, "guard-fallback", FeedImportance: 70);
        }
        if (state.Guard is not null) return new(state, "queue-keeper", window, "guard-active");
        if (state.Pinned is { } pinned)
            return Assign(pinned, "owner-pinned");
        if (state.Stopped) return Assign(state.Champion, "alternation-stopped");

        if (state.Challenger is { } rival)
        {
            var completed = state.Windows.Where(w => w.Epoch == state.Epoch).Take(8)
                .Select(w => facts.Results.FirstOrDefault(r => r.Key == w.Key && r.Epoch == w.Epoch && r.Complete)).ToArray();
            var champions = completed.OfType<DispatchLiveWaveResult>().Where(r => r.TeamMember == state.Champion).ToArray();
            var challengers = completed.OfType<DispatchLiveWaveResult>().Where(r => r.TeamMember == rival).ToArray();
            // Four paired windows of each team member must settle; null scores and a single loss cannot promote.
            if (champions.Length >= 4 && challengers.Length >= 4 && completed.All(r => r is not null)
                && champions.Take(4).Zip(challengers.Take(4)).All(pair => pair.First.Value is { } a
                    && pair.Second.Value is { } b && double.IsFinite(a) && double.IsFinite(b) && b > a))
                state = state with { Champion = rival, Challenger = null, Epoch = state.Epoch + 1, ChallengerNext = false };
        }
        // A promotion changes the comparison reference. Collect scores against the new champion before choosing again.
        if (state.Challenger is null && state.Champion == old.Champion)
        {
            var candidate = facts.Challengers.Where(c => c.TeamMember != state.Champion
                    && facts.Available.Contains(c.TeamMember) && c.Strategy != DispatchStrategies.PackageThenChain
                    && (state.Champion != "queue-keeper" || c.Strategy == DispatchStrategies.OnePerArea)
                    && DispatchCompetitionPolicy.Evaluate(c.Facts).EligibleForAlternatingLive)
                .OrderByDescending(c => c.Facts.ChallengerValue).ThenBy(c => c.TeamMember, StringComparer.Ordinal).FirstOrDefault();
            if (candidate is not null)
                state = state with { Challenger = candidate.TeamMember, Epoch = state.Epoch + 1, ChallengerNext = false };
        }
        var existing = state.Windows.FirstOrDefault(w => w.Key == window);
        if (existing is not null)
            return Assign(existing.TeamMember, "window-retained");
        var selected = state.Challenger is not null && state.ChallengerNext ? state.Challenger : state.Champion;
        state = state with { Windows = [.. state.Windows, new(window, selected, state.Epoch, facts.Now)],
            ChallengerNext = state.Challenger is not null && !state.ChallengerNext };
        return Assign(selected, "window-opened");

        DispatchLeaseDecision Assign(string assigned, string reason)
            => assigned == "queue-keeper" || facts.Available.Contains(assigned)
                ? new(state, assigned, window, reason)
                : new(state, "queue-keeper", window, DispatchLeaseDecision.AssignmentUnavailable);
    }

    /// <summary>Only the later admission of a named collision owns its conflict, regardless of which card integrated last.</summary>
    public static string? LaterCard(IReadOnlyList<(string Card, DateTimeOffset At)> admissions)
        => admissions.Count == 0 ? null : admissions.OrderByDescending(a => a.At)
            .ThenByDescending(a => a.Card, StringComparer.Ordinal).First().Card;
}
