using System.Collections.Concurrent;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Milestones;
using AgentStudio.Prompts;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The Chronicler's runs (AGT-5025). Each sweep reads the trigger events of every project
/// with an active Chronicler. An event since the activation without a milestone for its
/// source becomes one proposal: the Chronicler reads the comparison since the previous
/// confirmed milestone, writes a story of at most 150 words through one model call and
/// proposes the milestone through <see cref="MilestoneService"/>, which computes and stores
/// the code and UI comparison itself. Each proposal of the Chronicler that is still open
/// then goes through <see cref="TeamDecisionCoordinator"/> on the milestone's own decision
/// record; a team decision is applied as the milestone's confirmation or rejection by the
/// deciding member. A decision the team leaves to the owner keeps the milestone proposed and
/// its record open for the owner.
/// </summary>
internal sealed class Chronicler(
    IChroniclerTeam team,
    IEnumerable<IChroniclerTriggerSource> sources,
    MilestoneService milestones,
    MilestoneStore store,
    StudioDecisionStore decisions,
    TeamDecisionCoordinator coordinator,
    CliOneShotRegistry calls,
    RuntimePromptService prompts,
    TimeProvider clock,
    ILogger<Chronicler> logger)
{
    /// <summary>Proposals per project and sweep; later events wait for the next sweep.</summary>
    internal const int ProposalsPerSweep = 3;

    /// <summary>Failed attempts per event before the Chronicler leaves it until the host restarts.</summary>
    internal const int AttemptsPerTrigger = 3;

    private const string StoryStep = "chronicler-story";
    private const string DecisionStep = "chronicler-milestone-decision";
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<IChroniclerTriggerSource> _sources = sources.ToArray();

    /// <summary>Wall-clock cap of one model call; tests shorten it.</summary>
    internal TimeSpan CallTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Reads the decision plan from the published team file; tests supply one.</summary>
    internal Func<TeamDecisionRequest, (StudioTeamDecisionPlan Plan, string? TeamVersion)>? ReadPlan { get; init; }

    internal async Task SweepAsync(CancellationToken ct)
    {
        foreach (var placement in team.Placements())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProposeDueAsync(placement, ct).ConfigureAwait(false);
                foreach (var proposed in store.List(placement.Project)
                             .Where(milestone => milestone.State == MilestoneStates.Proposed
                                 && milestone.ProposedBy == placement.MemberId)
                             .Reverse())
                    await ConfirmAsync(placement, proposed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "chronicler-sweep-failed project={Project} member={Member}",
                    placement.Project, placement.MemberId);
            }
        }
    }

    /// <summary>The events since the activation that no milestone stands for yet, oldest first.</summary>
    internal IReadOnlyList<ChroniclerTrigger> Due(ChroniclerPlacement placement)
    {
        var taken = store.List(placement.Project)
            .Select(milestone => Key(milestone.SourceKind, milestone.SourceRef)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var due = new List<ChroniclerTrigger>();
        foreach (var source in _sources)
        {
            try
            {
                due.AddRange(source.Read(placement).Where(trigger => trigger.At >= placement.Activation.ActivatedAt
                    && !taken.Contains(Key(trigger.SourceKind, trigger.SourceRef))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                           or System.Text.Json.JsonException)
            {
                logger.LogWarning(ex, "chronicler-trigger-read-failed project={Project} source={Source}",
                    placement.Project, source.GetType().Name);
            }
        }
        return due.GroupBy(trigger => Key(trigger.SourceKind, trigger.SourceRef), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MinBy(trigger => trigger.At)!)
            .Where(trigger => _failures.GetValueOrDefault(Attempt(placement, trigger)) < AttemptsPerTrigger)
            .OrderBy(trigger => trigger.At).ThenBy(trigger => trigger.SourceRef, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task ProposeDueAsync(ChroniclerPlacement placement, CancellationToken ct)
    {
        foreach (var trigger in Due(placement).Take(ProposalsPerSweep))
        {
            var attempt = Attempt(placement, trigger);
            if (await ProposeAsync(placement, trigger, ct).ConfigureAwait(false)) _failures.TryRemove(attempt, out _);
            else if (_failures.AddOrUpdate(attempt, 1, (_, count) => count + 1) == AttemptsPerTrigger)
                logger.LogWarning("chronicler-trigger-abandoned project={Project} trigger={Type}:{SourceRef} attempts={Attempts}",
                    placement.Project, trigger.Type, trigger.SourceRef, AttemptsPerTrigger);
        }
    }

    /// <summary>One proposal for <paramref name="trigger"/>; false when it should be tried again.</summary>
    private async Task<bool> ProposeAsync(ChroniclerPlacement placement, ChroniclerTrigger trigger, CancellationToken ct)
    {
        if (milestones.Preview(placement.Project, trigger.Commit) is not { } preview)
        {
            logger.LogWarning("chronicler-comparison-unavailable project={Project} trigger={Type}:{SourceRef} commit={Commit}",
                placement.Project, trigger.Type, trigger.SourceRef, trigger.Commit);
            return false;
        }
        var descriptor = placement.Activation.Descriptor;
        var prompt = prompts.Render(ChroniclerRole.StoryTemplate, new Dictionary<string, string?>
        {
            ["team_member_title"] = descriptor.Title,
            ["team_member_charter"] = descriptor.Charter,
            ["story_words"] = ChroniclerRole.StoryWords.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["categories"] = string.Join(", ", MilestoneCategories.All),
            ["evidence_json"] = ChroniclerText.StoryEvidence(trigger, preview),
        }, new PromptCallContext(placement.Project, StoryStep));
        var reply = await AskAsync(placement, placement.Activation, prompt, StoryStep, ChroniclerRole.StoryTemplate, null, ct)
            .ConfigureAwait(false);
        if (ChroniclerText.ParseStory(reply?.ParsedText) is not { } story)
        {
            logger.LogWarning("chronicler-story-unavailable project={Project} trigger={Type}:{SourceRef}",
                placement.Project, trigger.Type, trigger.SourceRef);
            return false;
        }

        var result = milestones.Propose(placement.Project, new MilestoneProposal(story.Name ?? trigger.Title,
            trigger.SourceKind, trigger.SourceRef, preview.Commit, story.Text, placement.MemberId, story.Category));
        if (result is { Error: "milestone-exists" })
            return true;
        if (result.Milestone is not { } proposed)
        {
            logger.LogWarning("chronicler-proposal-refused project={Project} trigger={Type}:{SourceRef} error={Error} message={Message}",
                placement.Project, trigger.Type, trigger.SourceRef, result.Error, result.Message);
            return false;
        }
        logger.LogInformation("chronicler-proposed project={Project} id={Id} trigger={Type}:{SourceRef} words={Words}",
            placement.Project, proposed.Id, trigger.Type, trigger.SourceRef, ChroniclerText.Words(story.Text));
        return true;
    }

    /// <summary>
    /// Asks the team for its decision on the proposed milestone and applies a team decision.
    /// A replay after a restart reuses the recorded steps and applies the recorded outcome.
    /// </summary>
    internal async Task ConfirmAsync(ChroniclerPlacement placement, Milestone milestone, CancellationToken ct)
    {
        var key = milestones.OpenDecision(milestone, placement.MemberId,
            $"The Chronicler proposes milestone {milestone.Id} \"{milestone.Name}\" for {milestone.SourceKind} {milestone.SourceRef}.")
            ?? throw new InvalidOperationException("The decision record could not be opened.");
        var request = new TeamDecisionRequest(key, new TeamScope(placement.WorkspaceId, placement.ProjectId), placement.MemberId,
            ChroniclerRole.DecisionKind, milestone.Id, Revision(milestone), ChroniclerRole.Outcomes, milestone.Id, Shadow: false);
        var result = await coordinator.DecideAsync(request, () => Plan(request), new VerdictRunner(this, placement, milestone),
            () => store.Read(placement.Project, milestone.Id) is { State: MilestoneStates.Proposed } current ? Revision(current) : null,
            // The effect only checks: the milestone is decided below, outside the decision transaction.
            _ => milestones.Undecided(placement.Project, milestone.Id), ct).ConfigureAwait(false);

        if (result is not { Status: TeamDecisionOutcomes.Decided, Outcome: { } outcome, DecidedBy: { } decidedBy })
        {
            if (result.Status == TeamDecisionOutcomes.Refused) milestones.Reassert(placement.Project, milestone.Id);
            return;
        }
        var applied = milestones.Decide(placement.Project, milestone.Id,
            new MilestoneDecisionRequest(Clip(VerdictReason(key, decidedBy, outcome) ?? result.Final?.Reasons), decidedBy),
            outcome == ChroniclerRole.Confirm ? MilestoneStates.Confirmed : MilestoneStates.Rejected);
        if (applied.Error is { } error)
        {
            logger.LogWarning("chronicler-decision-not-applied project={Project} id={Id} decision={Decision} error={Error}",
                placement.Project, milestone.Id, key, error);
            milestones.Reassert(placement.Project, milestone.Id);
            return;
        }
        logger.LogInformation("chronicler-decided project={Project} id={Id} state={State} decision={Decision} by={Member}",
            placement.Project, milestone.Id, applied.Milestone!.State, key, decidedBy);
    }

    private (StudioTeamDecisionPlan, string?) Plan(TeamDecisionRequest request)
    {
        if (ReadPlan is { } read) return read(request);
        try
        {
            return coordinator.ReadPlan(request);
        }
        catch (SecurityOperationException ex) when (ex.Status == 404)
        {
            // Without a published team that names the Chronicler no team lead can be asked.
            return (new(request.MemberId, TeamDecisionRight.OwnerOnly, null, null, null, [TeamDecisionRight.Owner],
                request.Outcomes, Note: "No published team names the Chronicler. The owner confirms or rejects the milestone."), null);
        }
    }

    /// <summary>The reason the deciding member gave, without the coordinator's prefix.</summary>
    private string? VerdictReason(string key, string member, string outcome) =>
        decisions.Read(key)?.Timeline.LastOrDefault(step => step.TeamDecision?.MemberId == member && step.Choice == outcome
            && step.Deciders.Count > 0 && step.TeamDecision.Role != TeamDecisionCoordinator.Outcome)?.Reasons;

    private static string? Clip(string? reason) =>
        reason is { Length: > MilestoneService.ReasonLimit } ? reason[..MilestoneService.ReasonLimit] : reason;

    /// <summary>A proposed milestone does not change; its id and commit name the revision the team decides.</summary>
    private static string Revision(Milestone milestone) => milestone.Id + "@" + milestone.Commit;

    private static string Key(string kind, string sourceRef) => kind + "\n" + sourceRef.Trim();

    private static string Attempt(ChroniclerPlacement placement, ChroniclerTrigger trigger) =>
        placement.Project + "\n" + Key(trigger.SourceKind, trigger.SourceRef);

    /// <summary>The Chronicler proposes; any other member the flow asks decides by one model call.</summary>
    private async Task<TeamMemberVerdict> VerdictAsync(ChroniclerPlacement placement, Milestone milestone, TeamVerdictInput input,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (input.MemberId == placement.MemberId)
            return new(input.MemberId, ChroniclerRole.Confirm,
                $"Proposes milestone {milestone.Id} \"{milestone.Name}\" for {milestone.SourceKind} {milestone.SourceRef}.",
                "not-sensitive") { Decider = new("team-member", input.MemberId, ChroniclerRole.Confirm, now) };

        var member = team.ActiveMember(placement.WorkspaceId, input.MemberId)
            ?? throw new InvalidOperationException("The team member is not active.");
        var prompt = prompts.Render(ChroniclerRole.DecisionTemplate, new Dictionary<string, string?>
        {
            ["team_member_title"] = member.Descriptor.Title,
            ["team_member_charter"] = member.Descriptor.Charter,
            ["evidence_json"] = ChroniclerText.DecisionEvidence(milestone, input.Role, input.Verdicts),
        }, new PromptCallContext(placement.Project, DecisionStep));
        var reply = await AskAsync(placement, member, prompt, DecisionStep, ChroniclerRole.DecisionTemplate,
            input.Request.DecisionId, ct).ConfigureAwait(false);
        var verdict = ChroniclerText.ParseVerdict(reply?.ParsedText)
            ?? throw new InvalidOperationException("The team member did not return a milestone verdict.");
        return new(input.MemberId, verdict.Verdict, verdict.Reason, verdict.Sensitivity, verdict.SensitivityReason)
        {
            Decider = new StudioDecisionDecider("team-member", input.MemberId, verdict.Verdict, clock.GetUtcNow().UtcDateTime)
            {
                Model = reply!.EffectiveModel,
                ThinkingLevel = reply.EffectiveThinkingLevel,
            },
        };
    }

    /// <summary>One read-only model call without tools or checkout; null when it failed or timed out.</summary>
    private async Task<CliOneShotResult?> AskAsync(ChroniclerPlacement placement, TeamMemberActivationV1 member, string prompt,
        string step, string template, string? decisionId, CancellationToken ct)
    {
        const string cli = CliTypes.Claude;
        if (calls.Get(cli) is not { } oneShot) return null;
        var memberId = member.InstanceId ?? member.TeamMemberId;
        // No checkout and no tools: every call runs in the same empty directory.
        var workingDirectory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "agent-studio-chronicler")).FullName;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallTimeout);
        using var attribution = ModelInvocationPublisher.Attribute(new("team-member", placement.WorkspaceId, placement.Project,
            null, Guid.NewGuid().ToString("N"), ManifestId: step, TeamMember: memberId, DecisionId: decisionId,
            Decider: decisionId is null ? null : memberId));
        try
        {
            var result = await oneShot.RunAsync(new CliOneShotRequest(cli, ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet), prompt)
            {
                SelectionConsumer = SelectionConsumers.TeamMember,
                ThinkingLevel = member.Descriptor.Model.Thinking,
                Timeout = CallTimeout,
                Source = step,
                StepId = step,
                TemplateRef = template,
                Project = placement.Project,
                WorkspaceId = placement.WorkspaceId,
                WatchPath = placement.WatchPath,
                WorkingDirectory = workingDirectory,
                ExtraArgs = ["--tools", ""],
            }, deadline.Token).WaitAsync(CallTimeout, ct).ConfigureAwait(false);
            if (result.Ok) return result;
            logger.LogWarning("chronicler-model-call-failed project={Project} step={Step} member={Member} error={Error}",
                placement.Project, step, memberId, result.Error);
            return null;
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "chronicler-model-call-failed project={Project} step={Step} member={Member}",
                placement.Project, step, memberId);
            return null;
        }
    }

    /// <summary>Runs a verdict for any member the flow asks; the rating arrives with the verdict.</summary>
    private sealed class VerdictRunner(Chronicler chronicler, ChroniclerPlacement placement, Milestone milestone) : ITeamVerdictRunner
    {
        public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
        {
            var verdict = Task.Run(() => chronicler.VerdictAsync(placement, milestone, input, ct), CancellationToken.None);
            return new(RatingAsync(verdict), verdict);
        }

        private static async Task<string> RatingAsync(Task<TeamMemberVerdict> verdict) =>
            (await verdict.ConfigureAwait(false)).Sensitivity;
    }
}
