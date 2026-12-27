using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Keeps a decision open while a required verdict is missing (AGT-5471). The next call asks only for
/// the missing verdict. <c>Names</c> maps member ids to the names used in the recorded reasons.
/// </summary>
internal sealed record TeamVerdictRetry(IReadOnlyDictionary<string, string> Names);

/// <summary>
/// A run that gave no verdict. A refusal before any model work, such as missing capacity or quota,
/// does not count as an attempt. Every other exception of a run counts.
/// </summary>
internal sealed class TeamVerdictMissingException(string reason, bool countsAsAttempt) : Exception(reason)
{
    internal bool CountsAsAttempt => countsAsAttempt;
}

public sealed partial class TeamDecisionCoordinator
{
    private sealed partial class Flow
    {
        /// <summary>The recorded missing verdicts that no later pass has supplied.</summary>
        private IEnumerable<StudioDecisionStep> Missing => _steps.Values.Where(step =>
            step.TeamDecision is { Missing: not null, UnavailableRole: { } role } && Recorded(role) is null)
            .OrderBy(step => step.TeamDecision!.Role, StringComparer.Ordinal);

        /// <summary>True when one member used up its attempts, so nobody is asked again.</summary>
        internal bool GivenUp => _request.Retry is not null && Missing.Any(Exhausted);

        internal bool Waiting => _request.Retry is not null && Missing.Any() && !Missing.Any(Exhausted);

        private static bool Exhausted(StudioDecisionStep step) =>
            TeamVerdictRetryPolicy.Exhausted(step.TeamDecision!.Missing!);

        private string GivenUpReason => string.Join(" ", Missing.Where(Exhausted).Select(step =>
            $"No verdict from {Name(step.TeamDecision!.MemberId!)} after {step.TeamDecision.Missing!.FailedAttempts} failed attempts, "
            + $"last reason: {step.TeamDecision.Missing.Reason}.")) + " The decision goes to the owner.";

        private string Name(string member) => _request.Retry?.Names.GetValueOrDefault(member) ?? member;

        /// <summary>Writes or updates the one entry of a role whose verdict is missing.</summary>
        private void WriteMissing(string role, string member, Exception error)
        {
            var key = Unavailable + ":" + role;
            lock (_writing)
            {
                var missing = TeamVerdictRetryPolicy.Next(_steps.GetValueOrDefault(key)?.TeamDecision?.Missing, error,
                    _owner.clock.GetUtcNow().UtcDateTime);
                var step = Step(key, null, $"{Name(member)}: no verdict yet, {missing.Reason}", [], StudioDecisionStatuses.Open, member);
                step = step with
                {
                    TeamDecision = step.TeamDecision! with { UnavailableRole = RoleName(role), Missing = missing },
                };
                _owner.records.SaveTeamFlowStep(_request.DecisionId, Operation(key), step, [member]);
                _steps[key] = step;
            }
        }
    }
}
