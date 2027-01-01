using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>
/// Adds the members' current pictures to one chat response (AGT-5549). A transcript stores who answered,
/// not the picture, so an older answer shows the picture the member has now.
/// </summary>
internal sealed class ChatMemberPortraits(Func<TeamMemberPresentationLookup>? read)
{
    private readonly Dictionary<string, string?> _urls = new(StringComparer.Ordinal);
    private TeamMemberPresentationLookup? _team;

    internal static ChatMemberPortraits None { get; } = new(null);

    internal string? Url(string? instanceId)
    {
        if (read is null || instanceId is null) return null;
        if (!_urls.TryGetValue(instanceId, out var url))
            _urls.Add(instanceId, url = (_team ??= read()).View(instanceId)?.PortraitUrl);
        return url;
    }

    internal ChatRecipient? On(ChatRecipient? member) =>
        Url(member?.InstanceId) is { } url ? member! with { PortraitUrl = url } : member;

    internal OrchestratorChatTurn On(OrchestratorChatTurn turn) =>
        Url(turn.MemberInstanceId) is { } url ? turn with { MemberPortraitUrl = url } : turn;

    internal ChatOpinionGroup On(ChatOpinionGroup group) => group with
    {
        Opinions = group.Opinions.Select(answer => answer with { Member = On(answer.Member) }).ToArray(),
        Decision = group.Decision is { } decision ? decision with { Member = On(decision.Member) } : null,
    };
}
