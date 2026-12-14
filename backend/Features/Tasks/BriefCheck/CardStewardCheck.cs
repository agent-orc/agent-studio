using AgentStudio.DecisionRecords;
using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.Tasks;

/// <summary>The project Team member's read-only check, woken only by the Ready brief check.</summary>
public sealed partial class CardStewardCheck(
    ProjectRegistry projects,
    TeamMemberActivationStore activations,
    TeamMemberNotesService notes,
    TeamMemberItemStore items,
    TeamMemberSchedulingService scheduling,
    TaskScannerService scanner,
    AccessSecurityStore security,
    BriefCheckRunner runner,
    RuntimePromptService prompts,
    TimeProvider clock,
    ILogger<CardStewardCheck> logger,
    StudioDecisionStore decisionRecords,
    TeamDecisionCoordinator coordinator,
    AgentStudio.StudioData.StudioProjectData? projectData = null)
{
    public const string TemplateName = "card-steward.md";
    private const int GroundsBudget = 32_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _slots = new(BriefCheckService.MaxConcurrentChecks);

    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    internal Task<BriefCheckOutcome?> Start(BriefCheckInput input, CancellationToken ct)
    {
        var run = Task.Run(() => CheckAsync(input, ct), CancellationToken.None);
        _inFlight.TryAdd(run, 0);
        _ = run.ContinueWith(completed => _inFlight.TryRemove(completed, out _),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return run;
    }

    internal Task DrainAsync() => Task.WhenAll(_inFlight.Keys.Concat(_holdRuns.Values));

    private async Task<BriefCheckOutcome?> CheckAsync(BriefCheckInput input, CancellationToken ct)
    {
        try
        {
            if (projects.FindByStorageLocation(input.WatchPath) is not { Archived: false } project
                || security.OperatorKillRequested)
                return null;

            var activation = activations.Instances(project.WorkspaceId).FirstOrDefault(candidate =>
                candidate.Place == new TeamMemberPlace(TeamMemberPlaces.Project, project.Id) && Eligible(candidate)
                && TeamMemberGroundsPolicy.AllowsProject(candidate, project.Id, input.Project));
            if (activation is null) return null;
            if (!_slots.Wait(0, ct))
            {
                logger.LogWarning("Card steward unavailable for {Card}: one-shot capacity exhausted", input.CardKey);
                return null;
            }
            try { return await CheckTeamMemberAsync(input, project, activation, ct).ConfigureAwait(false); }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "Card steward check cancelled by host shutdown.");
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Card steward unavailable for {Card}", input.CardKey);
            return null;
        }
    }

    private async Task<BriefCheckOutcome?> CheckTeamMemberAsync(BriefCheckInput input, ProjectRecord project,
        TeamMemberActivationV1 activation, CancellationToken ct, BriefHoldReview? hold = null,
        TeamVerdictInput? teamRun = null)
    {
        var scope = project.WorkspaceId;
        var instance = activation.InstanceId!;
        var now = clock.GetUtcNow().UtcDateTime;
        var noteRows = notes.IsAvailable(activation)
            && TeamMemberGroundsPolicy.PathAllowed(activation, TeamMemberNotesMarkdown.PathFor(activation.Handle!))
            && TeamMemberGroundsPolicy.PathAllowed(activation, notes.DataPath(activation)) ? notes.Read(activation) : [];
        var omitted = new List<string>();
        var (groundNotes, _) = TeamMemberGroundsPolicy.NoteGrounds(
            [.. noteRows, .. notes.DecisionLessons(activation, [project])], [CardStewardRole.Area],
            DateOnly.FromDateTime(now), GroundsBudget, Json, omitted, project.Id);
        var (groundDecisions, _) = TeamMemberGroundsPolicy.DecisionGrounds(items.List(scope)
            .Where(item => item.InstanceId == instance && TeamMemberDecisionV1.Includes(item))
            .Select(TeamMemberDecisionV1.FromItem).Where(row => row.OwnerDecision is not null), GroundsBudget, Json, omitted);
        var entry = scanner.GetWatchPaths().FirstOrDefault(candidate =>
            WatchPathComparison.PathsEqual(candidate.Path, project.StorageLocation));
        var root = ProjectRepoResolver.Resolve(project, entry);
        var rules = PromptRuleCatalogue.Default.ProjectRules(
            projectData?.Rules(project.Id, root) ?? PromptRuleCatalogue.ReadCheckout(root),
            string.IsNullOrWhiteSpace(input.CliType) ? CliTypes.Codex : input.CliType,
            TaskModes.Normalize(input.Mode), path => TeamMemberGroundsPolicy.PathAllowed(activation, path));

        var memory = (groundNotes ?? []).Select(row => row.Note).ToArray();
        StudioDecisionSource[] sources =
        [
            StudioDecisionSource.CaptureContext("brief", "card", new { input.CardKey, input.Summary, input.Brief },
                BriefCheckGate.Hash(input.Summary, input.Brief)),
            .. (hold?.Findings ?? []).Select((finding, index) =>
                StudioDecisionSource.CaptureContext("finding", FindingRef(index), finding, project: project.Id)),
            .. (groundNotes ?? []).Select(row => StudioDecisionSource.CaptureContext("note", row.Note.Id, row.Note, row.Revision,
                project.Id, TeamMemberNoteView.Key(instance, row.Note.Id))),
            .. (groundDecisions ?? []).Select(row => StudioDecisionSource.CaptureContext("decision", row.Id, row)),
            .. rules.Select(rule => StudioDecisionSource.CaptureContext("rule", rule.Path, rule.Text, rule.FileVersion,
                project: project.Id)),
        ];
        var run = $"{CardStewardRole.Id}:{input.CardKey}:{Guid.CreateVersion7():N}";
        scheduling.RecordCardStewardRun(scope, activation, run, input.CardKey!, now,
            memory.Select(note => $"note:{project.Id}:{note.Id}")
                .Concat((groundDecisions ?? []).Select(row => row.Id)).Concat(rules.Select(rule => rule.Path))
                .Concat((hold?.Findings ?? []).Select((_, index) => FindingRef(index))).ToArray(),
            holdReview: hold is not null, readSources: sources, omittedSources: omitted);

        BriefCheckOutcome? outcome = null;
        IReadOnlyList<string> outputs = [];
        try
        {
            var prompt = RenderPrompt(prompts, activation, input, memory, groundDecisions,
                rules.ToDictionary(rule => rule.Path, rule => rule.Text, StringComparer.Ordinal), hold?.Findings, teamRun);
            outcome = await runner.CheckStewardAsync(input with { Decider = instance }, prompt, sources,
                activation.Descriptor.Model.Thinking, scope, ct, holdReview: hold is not null).ConfigureAwait(false);
            if (hold is not null) return outcome;
            if (outcome.Status == BriefCheckStatuses.Unavailable)
            {
                logger.LogWarning("Card steward unavailable for {Card}: {Reason} {Detail}",
                    input.CardKey, outcome.Reason, outcome.Detail);
                return null;
            }
            if (outcome.Findings.Count == 0 || !StillCurrent(scope, activation)) return null;

            var findings = outcome.Findings.Select(finding => finding with { TeamMemberInstanceId = instance }).ToArray();
            if (activation.State == TeamMemberStates.Active) return outcome with { Findings = findings };

            var body = string.Join("\n\n", findings.Select(finding => $"{finding.Reason}\n\n{finding.Proposal}"));
            var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.Finding,
                $"Card steward finding on {input.CardKey}", body, input.Project,
                findings.SelectMany(finding => finding.Sources!).Distinct(StringComparer.Ordinal)
                    .Select(source => new TeamMemberEvidenceV1(source)).ToArray(),
                3, 3, 0.7, $"{CardStewardRole.Id}:{input.CardKey}:{outcome.Hash}", Area: CardStewardRole.Area);
            outputs = [items.Upsert(scope, instance, CardStewardRole.Id, run, draft, 0, clock.GetUtcNow().UtcDateTime).Id];
            return null;
        }
        finally
        {
            scheduling.RecordCardStewardRun(scope, activation, run, input.CardKey!, clock.GetUtcNow().UtcDateTime,
                [], outputs, outcome, finished: true, holdReview: hold is not null);
        }
    }

    internal static string RenderPrompt(RuntimePromptService prompts, TeamMemberActivationV1 activation,
        BriefCheckInput input, IReadOnlyList<TeamMemberNote> memory, IReadOnlyList<TeamMemberGroundDecisionV1>? groundDecisions,
        IReadOnlyDictionary<string, string> rules, IReadOnlyList<BriefCheckFinding>? findings = null,
        TeamVerdictInput? teamRun = null)
    {
        var evidence = new
        {
            card = new { input.CardKey, input.Summary, input.Brief },
            notes = memory,
            ownerDecisions = groundDecisions,
            projectRules = rules,
        };
        var data = findings is null ? JsonSerializer.Serialize(evidence, Json) :
            JsonSerializer.Serialize(new
            {
                evidence.card, evidence.notes, evidence.ownerDecisions, evidence.projectRules,
                findings = findings.Select((finding, index) => new { id = FindingRef(index), finding }),
                role = teamRun?.Role,
                // Only a dispute decider or an upward decider sees other verdicts; a second opinion stays blind.
                verdicts = teamRun is { Verdicts.Count: > 0 } ? teamRun.Verdicts.Select(verdict => new
                {
                    member = verdict.MemberId, verdict = verdict.Outcome, reason = verdict.Reason, verdict.RequiredChange,
                }) : null,
            }, Json);
        return prompts.RenderUnrecorded(findings is null ? TemplateName : HoldTemplateName, new Dictionary<string, string?>
        {
            ["team_member_title"] = activation.Descriptor.Title,
            ["team_member_charter"] = activation.Descriptor.Charter,
            ["evidence_json"] = data,
        }).TrimEnd('\r', '\n');
    }

    private bool StillCurrent(string scope, TeamMemberActivationV1 activation) =>
        !security.OperatorKillRequested && activations.FindInstance(scope, activation.InstanceId!) is { } current
        && current.State == activation.State && current.ActivationRevision == activation.ActivationRevision
        && Eligible(current)
        && (current.State == TeamMemberStates.Shadow || security.HasLiveTeamMemberGrant(scope, current.TeamMemberId, CardStewardRole.Object));

    private static bool Eligible(TeamMemberActivationV1 activation) =>
        CardStewardRole.Is(activation) && activation.State is TeamMemberStates.Active or TeamMemberStates.Shadow
        && activation.Operations.Contains(CardStewardRole.Object)
        && TeamMemberGroundsPolicy.AllowsArea(activation, CardStewardRole.Area);

    internal void RecordDisagreement(TaskInfo card, string instanceId, string objection, string reason, DateTime now)
    {
        var project = projects.FindByStorageLocation(card.WatchPath);
        var activation = project is { Archived: false } ? activations.FindInstance(project.WorkspaceId, instanceId) : null;
        if (activation is null || !CardStewardRole.Is(activation) || activation.State == TeamMemberStates.Retired
            || activation.Place != new TeamMemberPlace(TeamMemberPlaces.Project, project!.Id))
            throw new SecurityOperationException(409, "card-steward-not-found", "The Card steward is unavailable.");
        notes.AddLesson(activation, objection, card.Key ?? card.Id, reason, CardStewardRole.Area, now);
    }
}
