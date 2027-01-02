using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The one table that turns the stored reason of a team member run into a sentence for the owner
/// (AGT-5409). The code stays in the API field <c>reason</c>; the interface shows only the sentence.
/// </summary>
public static class TeamMemberRunReasons
{
    internal const string MemberNotRunning = "member-not-running";
    internal const string GrantNotLive = "grant-not-live";
    internal const string RoleWithoutSessions = "role-without-sessions";
    internal const string AllowanceExhausted = "team-member-allowance-exhausted";
    internal const string Unknown = "The session waits. The reason has no description yet.";

    private const string WrongFormat = "The answer had the wrong format.";
    private const string OutsideRights = "The answer asked for something this member may not do.";
    private const string OutsideScope = "The answer named something outside the scope of this member.";
    private const string NotStored = "Studio could not store the data of the session.";
    private const string NoPermission = "The permission of this member has ended.";
    private const string GoalInvalid = "The answer about a goal was not valid.";
    private const string PlanInvalid = "The card plan in the answer was not valid.";
    private const string AlreadyKnown = "The answer repeated something that is already recorded.";
    private const string AnswerTooLong = "The answer was too long.";

    private static readonly IReadOnlyDictionary<string, string> Sentences = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Run now and admission.
        [MemberNotRunning] = "This member is paused or deactivated.",
        [GrantNotLive] = NoPermission,
        [RoleWithoutSessions] = "This role works on request only. It has no sessions of its own.",
        [AllowanceExhausted] = "The sessions of this week are used up.",
        ["model-route-wait"] = "No host offers the model of this role at the moment.",
        ["runner-lease-unclaimed"] = "No host took the session in time.",
        ["ready-card-waiting"] = "Cards in Ready go first.",
        ["runner-slot-unavailable"] = "No host is free at the moment.",
        ["team-member-occurrence-open"] = "Another session of this member is still open.",
        ["workspace-occurrences-full"] = "The workspace already has the maximum number of open sessions.",
        ["workspace-meter-unavailable"] = "The usage of this workspace cannot be read at the moment.",
        ["workspace-quota-warning"] = "The workspace is close to its usage limit or above it.",
        ["allowances-exceed-pool"] = "The members together have a larger budget than the team pool.",
        ["team-member-pool-exhausted"] = "The token pool of the team is used up for this week.",
        ["team-member-pool-sessions-exhausted"] = "The team has used all its sessions of this week.",
        [GoalOccurrence.LimitReason] = "The sessions for this goal are used up for today.",
        [RoundOccurrence.WeeklyBudgetUsedUp] = "Weekly budget used up.",
        ["over-limit"] = "The round exceeded its former budget.",
        [RoundOccurrence.NoHost] = "No host could take the session within 20 minutes.",
        [RoundOccurrence.SwitchedOff] = "The morning round was switched off.",
        [RoundOccurrence.TextRefused] = "The text for the morning round did not pass the check.",
        [RoundOccurrence.ObjectionRefused] = "The objection in the morning round did not pass the check.",
        [RoundOccurrence.TimeOver] = "The morning round had to be ready before this session could start.",
        ["fleet-session-limit"] = "This member has used its sessions for today or for this week.",
        ["no-current-unresolved-cases"] = "There is no open case to look at.",
        ["team-member-grant-or-activation-changed"] = "The permission or the settings of this member changed.",
        ["workspace-unavailable"] = "The workspace is not available.",

        // A claim or the sweep ended the session before it started (AGT-5416).
        [TeamMemberClaimSkip.MemberVersionChanged] = "The member has a newer version than this session.",
        [TeamMemberClaimSkip.NoProjectInScope] = "No project is left in the scope of this member.",
        [TeamMemberClaimSkip.InvestigationNotAllowed] = "This member may not investigate.",
        [TeamMemberClaimSkip.GoalNotOpen] = "The goal is gone, paused or finished.",
        [TeamMemberClaimSkip.GoalLeadChanged] = "The goal has a new lead.",
        ["session-instructions-too-long"] = "The instructions for the session were too long.",

        // The start of the session.
        [OperatorPolicyReasons.GrantRequired] = NoPermission,
        ["owner-required"] = "The owner who activated this member is no longer active.",
        ["steering-session-refused"] = "This member does not run in sessions.",
        ["installation-team-member-session-refused"] = "This member does not run in sessions.",
        ["invalid-occurrence"] = "Studio could not start the session.",
        ["grounds-persist-failed"] = NotStored,
        ["skill-receipt-persist-failed"] = NotStored,
        [RunSkillSelection.Overflow] = "The skills of this role are too long for one session.",
        [RunSkillSelection.Conflict] = "Two skills of this role contradict each other.",

        // The session on the host.
        ["team-member-ground-cap-exceeded"] = "The text for the session was too long.",
        ["team-member-provider-unsupported"] = "The host does not support the model provider of this session.",
        ["team-member-call-failed"] = "The call to the model failed.",
        ["model-call-failed"] = "The call to the model failed.",
        ["team-member-history-turn-limit"] = "The session asked for earlier data too often.",
        ["investigation-repository-unavailable"] = "The host has no access to the repository.",
        ["investigation-clone-failed"] = "The host could not copy the repository.",
        ["team-member-session-timeout"] = "The session took too long.",
        ["team-member-lease-expired"] = "The host did not report a result in time.",
        ["stale-team-member-lease"] = "The result arrived after the session had ended.",
        ["team-member-usage-unknown"] = "The host did not report the token usage.",
        ["team-member-token-envelope-exceeded"] = "The session used more tokens than allowed.",
        ["grounds-unavailable"] = "The stored data of the session is missing.",
        [OneShotJobErrors.TurnLimit] = "The session took too many steps.",
        [OneShotJobErrors.OutputTokenLimit] = AnswerTooLong,
        [OneShotJobErrors.OutputByteLimit] = AnswerTooLong,
        [OneShotJobErrors.RawOutputByteLimit] = AnswerTooLong,

        // The check of the answer.
        [TeamMemberAnswerFormat.Refused] = WrongFormat,
        ["item-schema-invalid"] = WrongFormat,
        ["proposal-schema-invalid"] = WrongFormat,
        ["decision-options-invalid"] = WrongFormat,
        ["decision-option-notes-invalid"] = WrongFormat,
        ["draft-card-kind-invalid"] = WrongFormat,
        ["page-speed-evidence-required"] = "The answer drafted a card without a measured page.",
        ["page-speed-values-required"] = "The answer drafted a card without the value before the change or the value to reach.",
        ["proposal-lesson-invalid"] = "The answer proposed a lesson that only the improvement scout may propose.",
        ["proposal-improvement-invalid"] = "The answer proposed an improvement without a valid target.",
        ["design-walk-response-invalid"] = WrongFormat,
        ["design-walk-finding-invalid"] = WrongFormat,
        ["shadow-effects-invalid"] = WrongFormat,
        ["shadow-notes-invalid"] = WrongFormat,
        ["invalid-decision-citations"] = "The answer cited its sources in the wrong format.",
        ["next-wake-invalid"] = "The answer asked for a next session at an invalid time.",
        ["item-count-exceeded"] = "The answer had too many entries.",
        ["report-word-limit"] = AnswerTooLong,
        ["department-template-required"] = "The answer did not follow the department report.",
        ["grounds-out-of-scope"] = "The session had data outside the scope of this member.",
        ["reference-unresolvable"] = "The answer cited a source that does not exist.",
        ["dossier-reference-unresolvable"] = "The answer cited a Dossier that does not exist.",
        ["reference-out-of-scope"] = "The answer cited a source the session did not have.",
        ["measurement-unverified"] = "The answer contained a figure without proof.",
        ["project-out-of-scope"] = OutsideScope,
        ["area-out-of-scope"] = OutsideScope,
        ["tool-use-finding-invalid"] = "The finding ID must match the supplied tool-use evidence.",
        ["area-out-of-focus"] = OutsideScope,
        ["duplicate-in-response"] = "The answer contained the same entry twice.",
        ["duplicate-existing-item"] = AlreadyKnown,
        ["proposal-duplicate-existing"] = AlreadyKnown,
        ["proposal-rejection-suppressed"] = "The answer repeated a proposal that was rejected before.",
        ["proposal-week-limit"] = "The proposals of this week are used up.",
        ["card-week-limit"] = "The draft cards of this week are used up.",
        ["fleet-diagnosis-only"] = OutsideRights,
        ["team-member-operation-not-granted"] = OutsideRights,
        ["design-walk-report-not-granted"] = OutsideRights,
        ["design-walk-response-unavailable"] = OutsideRights,
        ["shadow-output-unavailable"] = OutsideRights,
        ["goal-draft-not-granted"] = OutsideRights,
        ["distribution-plan-not-granted"] = OutsideRights,
        ["card-plan-not-granted"] = OutsideRights,
        ["goal-occurrence-response-invalid"] = GoalInvalid,
        ["goal-draft-path-excluded"] = GoalInvalid,
        ["goal-draft-invalid"] = GoalInvalid,
        ["goal-draft-project-out-of-scope"] = GoalInvalid,
        ["goal-report-out-of-scope"] = GoalInvalid,
        ["goal-report-invalid"] = GoalInvalid,
        ["goal-breach-unverified"] = GoalInvalid,
        ["goal-decision-invalid"] = GoalInvalid,
        ["goal-hard-limit-unresolved"] = GoalInvalid,
        ["distribution-plan-invalid"] = "The distribution plan in the answer was not valid.",
        ["card-plan-limit"] = PlanInvalid,
        ["invalid-card-plan"] = PlanInvalid,
        ["card-plan-member-out-of-scope"] = PlanInvalid,
    };

    internal static bool Describes(string reason) => Sentences.ContainsKey(reason);

    /// <summary>The sentence for a stored reason. A reason without an entry gets a neutral sentence, never its code.</summary>
    public static string Text(string? reason)
        => reason is not null && Sentences.TryGetValue(reason, out var sentence) ? sentence : Unknown;
}
