namespace AgentStudio.TeamMembers;

/// <summary>Why a session that started did not finish, in one sentence without a code.</summary>
internal static class TeamBriefReasons
{
    private const string Unknown = "The session ended with an error.";

    internal static string Sentence(string? reason) => reason switch
    {
        "team-member-lease-expired" or "team-member-session-timeout" => "The session took too long.",
        TeamMemberAnswerFormat.Refused or "goal-occurrence-response-invalid" => "The answer had the wrong format.",
        "model-call-failed" or "team-member-call-failed" => "The model gave no answer.",
        "team-member-provider-unsupported" or "team-member-route-unavailable" => "The host offers no model that this member may use.",
        "team-member-grant-or-activation-changed" => "The permission or the settings of the member changed during the session.",
        "investigation-clone-failed" or "investigation-repository-unavailable" => "The host could not read the repository.",
        "team-member-ground-cap-exceeded" or "team-member-token-envelope-exceeded" => "There was more to read than one session may read.",
        "team-member-history-turn-limit" => "The session asked for more history than it may read.",
        "item-count-exceeded" => "The answer had more points than a report may have.",
        "grounds-persist-failed" or "skill-receipt-persist-failed" => "Studio could not store the material of the session.",
        _ => Unknown,
    };
}
