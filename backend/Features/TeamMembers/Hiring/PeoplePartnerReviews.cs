using System.Globalization;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

/// <summary>One People partner monthly review of one member (AGT-4984): its summary, findings and proposal records.</summary>
internal sealed record PeoplePartnerReview(string WorkspaceId, string? ProjectId, string MemberId, string Month, DateTime AtUtc,
    string Summary, IReadOnlyList<string> Findings, IReadOnlyList<string> ProposalIds);

/// <summary>A proposal of a review as the team page shows it, with the state of its decision record and its change.</summary>
internal sealed record PeoplePartnerProposalLine(string DecisionId, string Kind, string Question, string Summary,
    string Status, string? Choice, string AddressedTo, string? ModelCategory = null, int? SessionsPerWeek = null,
    IReadOnlyList<string>? ExcludedSources = null);

/// <summary>The team page line of a member: its last monthly review and that review's proposals.</summary>
internal sealed record PeoplePartnerReviewLine(string MemberId, string? ProjectId, string Month, DateTime AtUtc,
    string Summary, IReadOnlyList<PeoplePartnerProposalLine> Proposals);

/// <summary>
/// AGT-4984 (owner decisions E46, X8, E59): People partner reviews every active member of a
/// published team once per calendar month from its profile values P1 to P7, writes the review
/// into the member's log and opens at most three proposals as decision records for the Owner,
/// or for the team top when it holds <c>team.edit</c>. Nothing changes until a proposal is
/// accepted; acceptance saves through the member's settings or the retirement path.
/// </summary>
internal sealed class PeoplePartnerReviews(HiringStore store, TeamMemberActivationStore activations,
    TeamMemberSchedulingService scheduling, TeamMemberNotesService notes, TeamMemberItemStore items,
    TeamMemberGoalDecisionStore goalDecisions, StudioDecisionStore decisions, StudioDataRepository data,
    TeamChangeLog changes, TeamRetirements retirements, AccessSecurityStore security, ITokenPricing pricing, TimeProvider clock)
{
    internal const string LogKind = "monthly-review";
    internal const string DecisionKind = "people-partner-proposal";
    internal const int MaxProposals = 3;
    /// <summary>Sessions cost more than the team's average by half (Do step 1).</summary>
    internal const double TrimFactor = 1.5;
    /// <summary>Resolved decisions in four weeks before an acceptance rate counts.</summary>
    internal const int MinDecisions = 4;
    /// <summary>A member's first week has nothing to review yet.</summary>
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromDays(7);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    internal static string Month(DateTime at) => at.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static string Id(TeamMemberActivationV1 member) => member.InstanceId ?? member.TeamMemberId;

    /// <summary>Reviews each active member of the workspace's published teams that has no review this month.</summary>
    internal IReadOnlyList<PeoplePartnerReview> RunDue(string workspace, StudioDataSnapshot snapshot)
    {
        var now = Now;
        var month = Month(now);
        var members = TeamDefinitionValidator.Members(activations, workspace);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reviews = new List<PeoplePartnerReview>();
        foreach (var (scope, team) in ChangeImpactTeams.Teams(snapshot, workspace))
        {
            var active = team.Members.Select(id => members.GetValueOrDefault(id)).OfType<TeamMemberActivationV1>()
                .Where(member => member.State == TeamMemberStates.Active).ToArray();
            var due = active.Where(member => !seen.Contains(Id(member)) && member.ActivatedAt <= now - MinimumAge
                && store.Review(workspace, Id(member), month) is null).Select(Id).ToHashSet(StringComparer.Ordinal);
            seen.UnionWith(active.Select(Id));
            if (due.Count == 0) continue;
            var profiles = new List<(TeamMemberActivationV1 Member, TeamMemberProfile Profile)>();
            foreach (var member in active)
            {
                try { profiles.Add((member, TeamMemberProfile.Read(workspace, member, scheduling, notes, items, goalDecisions, decisions, pricing, now))); }
                // A notes repository that is still warming leaves the member for the next pass.
                catch (IOException error) { AgentStudio.Shared.SilentCatch.Note(error, "People partner deferred a monthly review."); }
            }
            reviews.AddRange(Hold(scope, team, profiles, due, now));
        }
        return reviews;
    }

    /// <summary>Writes the reviews of the due members of one team, compared with the whole team.</summary>
    internal IReadOnlyList<PeoplePartnerReview> Hold(TeamScope scope, TeamDefinition team,
        IReadOnlyList<(TeamMemberActivationV1 Member, TeamMemberProfile Profile)> profiles, IReadOnlySet<string> due, DateTime now)
    {
        var month = Month(now);
        var average = TeamAverage(profiles.Select(row => row.Profile));
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        var reviews = new List<PeoplePartnerReview>();
        foreach (var (member, profile) in profiles.Where(row => due.Contains(Id(row.Member))))
        {
            if (store.Review(scope.WorkspaceId, Id(member), month) is not null) continue;
            var proposals = Propose(scope, member, profile, average, AddressedTo(team, members, Id(member)), month, now, CategoryPrice(member, now));
            var ids = proposals.Select(proposal => decisions.Create(
                StudioDecisionWriter.Source(DecisionKind, scope.WorkspaceId, Id(member), month, proposal.Kind), scope.ProjectId,
                Question(proposal, member), [new("accept", "Accept proposal"), new("decline", "Decline")],
                new() { TeamMemberIds = [Id(member)] },
                StudioDecisionWriter.Step(DecisionKind, now, null, proposal.Summary, "team-member:" + PeoplePartner.RoleId,
                    "team-member", StudioDecisionStatuses.Open) with { MemberProposal = proposal })!).ToArray();
            var summary = Summary(profile, average, proposals.Count);
            var findings = proposals.Count == 0 ? ["No change proposed."] : proposals.Select(proposal => proposal.Summary).ToArray();
            scheduling.RecordReviewEvent(scope.WorkspaceId, member, "people-partner-review:" + month, now, [summary, .. findings], ids);
            var review = new PeoplePartnerReview(scope.WorkspaceId, scope.ProjectId, Id(member), month, now, summary, findings, ids);
            store.SaveReview(review);
            reviews.Add(review);
        }
        return reviews;
    }

    /// <summary>The team's average cost per session (P7) over members with priced sessions; null below two.</summary>
    internal static double? TeamAverage(IEnumerable<TeamMemberProfile> profiles)
    {
        var averages = profiles.Select(profile => profile.Costs.AverageSessionUsd).OfType<double>().ToArray();
        return averages.Length < 2 ? null : averages.Average();
    }

    /// <summary>The team top when it holds <c>team.edit</c> and is not the reviewed member, else the Owner.</summary>
    internal static string AddressedTo(TeamDefinition team, IReadOnlyDictionary<string, TeamMemberActivationV1> members, string member) =>
        team.Top() is { } top && top != member && members.TryGetValue(top, out var holder)
            && holder.State == TeamMemberStates.Active && TeamAuthority.Holds(team, holder, TeamAuthority.Edit) ? top : "owner";

    /// <summary>
    /// The rules of Do step 1, in this order, at most three: trim sources when the average
    /// session cost (P7) exceeds the team average by half, naming the largest sources of the
    /// last session (P6); a model category with a higher list price when the Owner overrode
    /// more than half of at least four resolved decisions in four weeks (P3, not for a hired
    /// member, whose model is pinned); retire when four weeks brought no note and no decision
    /// at a cost (P2 to P4); otherwise half the sessions per week when this week's tokens exceed
    /// the weekly budget (P7).
    /// </summary>
    internal static IReadOnlyList<StudioMemberProposal> Propose(TeamScope scope, TeamMemberActivationV1 member,
        TeamMemberProfile profile, double? teamAverage, string addressedTo, string month, DateTime now,
        Func<string, decimal?> categoryPrice)
    {
        StudioMemberProposal New(string kind, string summary) =>
            new(scope.WorkspaceId, scope.ProjectId, Id(member), kind, month, addressedTo, summary);
        var proposals = new List<StudioMemberProposal>();
        if (profile.Costs.AverageSessionUsd is { } average && teamAverage is > 0 and var team && average > team * TrimFactor)
        {
            var largest = (profile.LastContext?.Sources ?? []).Where(source => source.TokenCount > 0)
                .OrderByDescending(source => source.TokenCount).ThenBy(source => source.Ref, StringComparer.Ordinal).Take(3).ToArray();
            var trimmed = member.Settings.Scope?.ExcludedSources ?? [];
            var kinds = largest.Select(source => source.Kind).Where(TeamMemberGroundsPolicy.Trimmable)
                .Where(kind => !trimmed.Contains(kind, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
            if (kinds.Length > 0)
                proposals.Add(New("trim-sources", Invariant($"Sessions cost USD {average:0.00} on average, more than half above the team average of USD {team:0.00}. ")
                    + "The largest sources of the last session were "
                    + string.Join(", ", largest.Select(source => Invariant($"{source.Ref} ({source.TokenCount:N0} tokens)")))
                    + $". Stop reading {string.Join(", ", kinds)} sources.") with { ExcludedSources = kinds, LargestSources = largest });
        }
        var decided = profile.Decisions.Accepted + profile.Decisions.Overridden;
        if (member.Hiring is null && decided >= MinDecisions && profile.Decisions.AcceptancePercent < 50)
        {
            var current = member.Settings.Attributes?.ModelCategory ?? member.Descriptor.Model.CapabilityClass ?? TeamMemberModelCategory.Default;
            var price = categoryPrice(current);
            var next = price is null ? null : TeamMemberModelCategory.Categories.Where(category => category != current)
                .Select(category => (Category: category, Price: categoryPrice(category)))
                .Where(row => row.Price > price).OrderBy(row => row.Price).Select(row => row.Category).FirstOrDefault();
            if (next is not null)
                proposals.Add(New("model", Invariant($"The Owner overrode {profile.Decisions.Overridden} of {decided} decisions in four weeks ")
                    + Invariant($"({profile.Decisions.AcceptancePercent:0.#}% accepted). Move from the {current} to the {next} model category."))
                    with { ModelCategory = next });
        }
        var spent = profile.Weeks.Sum(week => week.PricedUsd);
        if (profile.MemberSinceUtc <= now.AddDays(-28) && profile.Weeks.Sum(week => week.Notes) == 0
            && profile.Decisions.Count == 0 && spent > 0)
            proposals.Add(New("retire", Invariant($"No notes and no decisions in four weeks at a cost of USD {spent:0.00}. ")
                + "Retire the member and hand its notes, goals and relations to a successor."));
        else if (profile.Costs.WeeklyBudgetTokens > 0 && profile.Costs.ThisWeekTokens > profile.Costs.WeeklyBudgetTokens
            && member.Allowance.SessionsPerWeek > 1)
        {
            var sessions = Math.Max(1, member.Allowance.SessionsPerWeek / 2);
            proposals.Add(New("cadence", Invariant($"This week used {profile.Costs.ThisWeekTokens:N0} of {profile.Costs.WeeklyBudgetTokens:N0} budget tokens. ")
                + Invariant($"Run {sessions} instead of {member.Allowance.SessionsPerWeek} sessions per week.")) with { SessionsPerWeek = sessions });
        }
        return proposals.Take(MaxProposals).ToArray();
    }

    private Func<string, decimal?> CategoryPrice(TeamMemberActivationV1 member, DateTime now) => category =>
        TeamMemberModelCategory.Rank(category, member.Descriptor.Model.Thinking, now, pricing, null).FirstOrDefault()?.PricePerMillion;

    private static string Question(StudioMemberProposal proposal, TeamMemberActivationV1 member)
    {
        var name = member.Name ?? member.DisplayName ?? Id(member);
        return proposal.Kind switch
        {
            "trim-sources" => $"Trim the sources {name} reads",
            "model" => $"Move {name} to the {proposal.ModelCategory} model category",
            "cadence" => $"Run {name} {proposal.SessionsPerWeek} times per week",
            _ => $"Retire {name}",
        };
    }

    private static string Summary(TeamMemberProfile profile, double? average, int proposals)
    {
        var cost = profile.Costs.AverageSessionUsd is { } usd
            ? Invariant($"average session USD {usd:0.00}") + (average is { } team ? Invariant($" (team USD {team:0.00})") : "")
            : "no priced session";
        return Invariant($"{profile.Runs} runs on {profile.ActiveDays} days, {profile.Notes} notes ({profile.Lessons} lessons), ")
            + Invariant($"{profile.Decisions.Count} decisions in four weeks ({profile.Decisions.Accepted} accepted, {profile.Decisions.Overridden} overridden), ")
            + Invariant($"{cost}, {profile.Costs.ThisWeekTokens:N0} of {profile.Costs.WeeklyBudgetTokens:N0} tokens this week. ")
            + (proposals == 0 ? "No proposal." : proposals == 1 ? "1 proposal." : Invariant($"{proposals} proposals."));
    }

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    /// <summary>
    /// Accepts an open proposal of the team. The Owner decides every proposal; the team top
    /// decides those addressed to it while it holds <c>team.edit</c>. A settings proposal saves
    /// through the member settings with the Owner's step-up, a retirement through the retire path
    /// with the handover choices. A repeated acceptance returns the decided record.
    /// </summary>
    internal StudioDecisionRecord Accept(TeamScope scope, string id, TeamActor actor, TeamMemberRetireRequest? retire)
    {
        lock (changes.Gate)
        {
            var (record, proposal) = Find(scope, id);
            if (record.Status == StudioDecisionStatuses.Decided && record.Choice == "accept") return record;
            Open(record);
            Authorize(scope, proposal, actor);
            var reason = Line($"Accepted {record.Id}: {proposal.Summary}");
            if (proposal.Kind == "retire")
            {
                if (activations.FindInstance(scope.WorkspaceId, proposal.MemberId)?.State != TeamMemberStates.Retired)
                    retirements.Retire(scope, proposal.MemberId, (retire ?? new()) with
                        {
                            Reason = retire?.Reason ?? reason, AcceptedProposal = record.Id,
                        }, actor);
            }
            else
            {
                if (actor.Human is { } owner) security.ConsumeTeamMemberActivationStepUp(owner);
                activations.ApplyProposal(scope.WorkspaceId, proposal.MemberId, proposal, actor.OwnerId, actor.Identity, reason);
            }
            decisions.ResolveOpen(record.Id, StudioDecisionWriter.Step("member-proposal-accepted", Now, "accept", reason,
                actor.Identity, actor.Kind));
            return decisions.Read(record.Id)!;
        }
    }

    /// <summary>Declines an open proposal; the member stays as it is.</summary>
    internal StudioDecisionRecord Decline(TeamScope scope, string id, TeamActor actor, string? reason)
    {
        lock (changes.Gate)
        {
            var (record, proposal) = Find(scope, id);
            if (record.Status == StudioDecisionStatuses.Decided && record.Choice == "decline") return record;
            Open(record);
            Authorize(scope, proposal, actor);
            if (reason?.Trim().Length > TeamMemberActivationStore.MaxReasonLength)
                throw new SecurityOperationException(400, "invalid-reason",
                    $"A reason has at most {TeamMemberActivationStore.MaxReasonLength} characters.");
            decisions.ResolveOpen(record.Id, StudioDecisionWriter.Step("member-proposal-declined", Now, "decline",
                string.IsNullOrWhiteSpace(reason) ? "Declined the proposal." : reason.Trim(), actor.Identity, actor.Kind));
            return decisions.Read(record.Id)!;
        }
    }

    /// <summary>The team page lines of a workspace: each member's last review and its proposals.</summary>
    internal IReadOnlyList<PeoplePartnerReviewLine> Lines(string workspace) => store.LatestReviews(workspace)
        .Select(review => new PeoplePartnerReviewLine(review.MemberId, review.ProjectId, review.Month, review.AtUtc, review.Summary,
            review.ProposalIds.Select(decisions.Read).OfType<StudioDecisionRecord>()
                .Where(record => record.Timeline[0].MemberProposal is not null)
                .Select(record => (Record: record, Proposal: record.Timeline[0].MemberProposal!))
                .Select(row => new PeoplePartnerProposalLine(row.Record.Id, row.Proposal.Kind, row.Record.Question,
                    row.Proposal.Summary, row.Record.Status, row.Record.Choice, row.Proposal.AddressedTo,
                    row.Proposal.ModelCategory, row.Proposal.SessionsPerWeek, row.Proposal.ExcludedSources)).ToArray()))
        .OrderBy(line => line.MemberId, StringComparer.Ordinal).ToArray();

    private (StudioDecisionRecord Record, StudioMemberProposal Proposal) Find(TeamScope scope, string id) =>
        decisions.Read(id) is { } record && record.Timeline[0].MemberProposal is { } proposal
            && proposal.WorkspaceId == scope.WorkspaceId && proposal.ProjectId == scope.ProjectId
            ? (record, proposal)
            : throw new SecurityOperationException(404, "member-proposal-not-found", "This proposal was not found for the selected team.");

    private static void Open(StudioDecisionRecord record)
    {
        if (record.Status != StudioDecisionStatuses.Open)
            throw new SecurityOperationException(409, "member-proposal-settled", "This proposal is already decided.");
    }

    private void Authorize(TeamScope scope, StudioMemberProposal proposal, TeamActor actor)
    {
        if (actor.MemberId is null) return;
        var team = TeamDefinitionEditor.Definition(data.ReadSnapshot(refreshRemote: false), scope);
        var top = TeamAuthority.Require(actor, team, TeamDefinitionValidator.Members(activations, scope.WorkspaceId), TeamAuthority.Edit);
        if (proposal.AddressedTo != top.InstanceId)
            throw new SecurityOperationException(403, "member-proposal-owner", "This proposal is addressed to the Owner.");
    }

    private static string Line(string text) =>
        text.Length <= TeamMemberActivationStore.MaxReasonLength ? text : text[..(TeamMemberActivationStore.MaxReasonLength - 1)] + "…";
}
