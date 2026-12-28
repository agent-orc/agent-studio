namespace AgentStudio.TeamMembers;

/// <summary>Admission policy for Platform's proposals to the workspace environment repository.</summary>
internal static class PlatformRole
{
    internal const string Id = "platform";
    internal const string Area = "platform.infrastructure";
    internal const string ReportTemplate = "platform-v1";
    internal const string FirstFindingRef = "platform:owner-brief:2026-12-16";
    internal const string ApproveChange = "Approve this change";
    internal const string DeclineChange = "Decline this change";

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == Id;

    internal static string? Validate(TeamMemberItemDraftV1 item, TeamMemberActivationV1 activation,
        TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberItemV1> previous)
    {
        if (item.EnvironmentPaths is not { } paths)
        {
            if (Is(activation) && item.Kind == TeamMemberItemKinds.Proposal)
            {
                if (!item.DraftCard || item.Area != Area || activation.Place?.Kind != TeamMemberPlaces.Workspace ||
                    !TeamMemberGroundsPolicy.AllowsArea(activation, Area))
                    return "platform-proposal-target-required";
                if (!grounds.Sources.Any(source => source.Area == Area &&
                    source.Kind is "owner-brief" or "watcher-case" or "card" &&
                    item.Evidence.Any(evidence => evidence.Ref == source.Ref)))
                    return "platform-repair-evidence-required";
            }
            return null;
        }

        if (!Is(activation) || activation.Place?.Kind != TeamMemberPlaces.Workspace ||
            !TeamMemberGroundsPolicy.AllowsArea(activation, Area) || item.Area != Area ||
            item.Kind is not (TeamMemberItemKinds.Proposal or TeamMemberItemKinds.DecisionRequest) ||
            item.DraftCard || item.DossierKey is not null || item.DossierSection is not null ||
            item.DraftTitle is not null || item.DraftPrompt is not null || item.Summary is not null || item.HardLimitConflict)
            return "platform-environment-target-invalid";

        if (paths.Count is < 1 or > 12 ||
            paths.Distinct(StringComparer.Ordinal).Count() != paths.Count ||
            paths.Any(path => Classify(path) == Target.Invalid || !TeamMemberGroundsPolicy.PathAllowed(activation, path)))
            return "platform-environment-path-refused";

        var touchesApplication = paths.Any(path => Classify(path) == Target.Application);
        if (item.Kind == TeamMemberItemKinds.DecisionRequest)
            return touchesApplication && item.Options?.SequenceEqual([ApproveChange, DeclineChange]) == true &&
                item.RecommendedOption == ApproveChange ? null : "platform-approval-request-invalid";

        if (touchesApplication && !previous.Any(prior =>
                activation.OwnsRecord(prior.TeamMemberId, prior.InstanceId) && prior.RoleId == Id &&
                IsApprovedRequest(prior) &&
                prior.Title == item.Title && prior.Body == item.Body && prior.Project == item.Project &&
                prior.EnvironmentPaths is { } approved && approved.ToHashSet(StringComparer.Ordinal).SetEquals(paths)))
            return "platform-owner-approval-required";
        return null;
    }

    internal static bool IsApprovedRequest(TeamMemberItemV1 item) =>
        item is { Kind: TeamMemberItemKinds.DecisionRequest, EnvironmentPaths: not null,
            State: TeamMemberProposalLifecycle.Accepted,
            DecisionOutcome: { Outcome: TeamMemberProposalLifecycle.Accepted, Actor.Length: > 0,
                // The Owner may answer the request by choosing "Decline this change".
                ChosenOption: null or ApproveChange } };

    private enum Target { Invalid, Infrastructure, Application }

    private static Target Classify(string? path)
    {
        if (path is not { Length: > 0 and <= 240 }) return Target.Invalid;
        var segments = path.Split('/');
        if (segments.Length < 4 || segments[0] != "clusters" || segments.Any(segment =>
                segment.Length == 0 || !char.IsAsciiLetterOrDigit(segment[0]) ||
                segment.EndsWith('.') || segment.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '_'))))
            return Target.Invalid;

        return segments[2] switch
        {
            "infrastructure" => Target.Infrastructure,
            "apps" when segments.Length >= 5 => Target.Application,
            "studio" => Target.Application,
            _ => Target.Invalid,
        };
    }

    internal static string Prompt => """
        Write the weekly report for the Owner. Cover k3s, Flux, OS updates, cluster certificates, capacity, off-site etcd snapshots and unowned workloads. Identify gaps in the published evidence. If the owner brief about Hochzi is present, publish it as a finding with fingerprintKey hochzi-web-vm if you have not reported it before, and draft the follow-up card “Remove or move the Hochzi API on the Web-VM” if a suitable repair Dossier is available.
        For an environment repository commit proposal, use kind proposal, area platform.infrastructure and environmentPaths with every changed file. Describe the specific change in the body. Omit Dossier and card fields. Paths under clusters/<env>/infrastructure/ may be proposed directly.
        Before proposing a change to clusters/<env>/apps/<application>/ or clusters/<env>/studio/, request Owner approval. Use kind decision-request, the same title, body, project and environmentPaths as the later proposal, and the options ["Approve this change","Decline this change"]. Recommend "Approve this change", set a deadline and state that without approval nothing changes. Copy the approved title, body, project and paths exactly into the proposal.
        Only draft repair cards for cluster or host problems, citing an infrastructure owner-brief, watcher-case or card source and using an in-scope Dossier as described above.
        """;
}
