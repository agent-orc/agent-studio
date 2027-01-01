using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Benchmarks;
using AgentStudio.Cli;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberPlannedCard(string Title, string Summary, string Prompt, string MemberId,
    IReadOnlyList<int> DependsOn);
public sealed record TeamMemberCardPlanGround(string Project, string? Brief,
    IReadOnlyList<TeamMemberPlanAssignee> Members, IReadOnlyList<string> ExistingCards, string? Reason = null);
public sealed record TeamMemberPlanAssignee(string MemberId, string Role, string Cli, string Model, string Level);
internal sealed record TeamMemberCardPlanResult(IReadOnlyList<string> Cards, string? Reason);

public sealed class TeamMemberCardPlanning
{
    internal const int MaxCards = 20;
    internal const int MaxBriefChars = 24_000;
    internal const string Operation = OperatorOperationIds.CardPlan;
    internal const string CreationSourcePrefix = "team-member-card-plan:";
    internal const string Prompt = "When cardPlanning has a brief and no reason, plan the project's work. " +
        "Return cardPlan as an ordered array of at most 20 cards, each {title,summary,prompt,memberId,dependsOn}. " +
        "Use the exact memberId from cardPlanning.members. dependsOn contains one-based positions of earlier cards only. " +
        "Use the card-writing guide for summary and prompt. Avoid work already listed in existingCards. " +
        "Studio creates the cards in Backlog with the assigned member's route and promotes them through the brief check. " +
        "When there is a reason or no new work, omit cardPlan or return an empty array.\n";

    private readonly ProjectRegistry _projects;
    private readonly StudioDataRepository _data;
    private readonly TeamMemberActivationStore _activations;
    private readonly AccessSecurityStore _security;
    private readonly BenchRunStore _benchmarks;
    private readonly BenchLimitEnforcer _limits;
    private readonly ProjectSettingsService _settings;
    private readonly IModelSelectionService _selection;
    private readonly TaskScannerService _cards;
    private readonly TaskMutationService _mutations;
    private readonly TaskStateMachine _states;
    private readonly TimeProvider _clock;

    internal TeamMemberCardPlanning(ProjectRegistry projects, StudioDataRepository data, TeamMemberActivationStore activations,
        AccessSecurityStore security, BenchRunStore benchmarks, BenchLimitEnforcer limits, ProjectSettingsService settings,
        IModelSelectionService selection, TaskScannerService cards, TaskMutationService mutations, TaskStateMachine states, TimeProvider clock)
    {
        _projects = projects; _data = data; _activations = activations; _security = security;
        _benchmarks = benchmarks; _limits = limits; _settings = settings; _selection = selection;
        _cards = cards; _mutations = mutations; _states = states; _clock = clock;
    }

    private static bool IsPlanner(TeamMemberActivationV1 activation) => activation.Operations.Contains(Operation)
        && activation.Place?.Kind == TeamMemberPlaces.Project && activation.RoleId is "product-manager" or "developer";

    internal bool HasPlanningRight(TeamMemberActivationV1 activation) => IsPlanner(activation)
        && _projects.FindById(activation.Place!.Id) is { Archived: false } project
        && HasPlanningRight(activation, Definition(project));

    private static bool HasPlanningRight(TeamMemberActivationV1 activation, TeamDefinition? team) =>
        team is not null && team.Members.Contains(activation.InstanceId ?? activation.TeamMemberId)
        && (activation.RoleId != "developer" || team.Members.Count == 1) && TeamAuthority.Holds(team, activation, Operation);

    internal TeamMemberTrigger? InitialTrigger(TeamMemberActivationV1 activation, DateTime now)
    {
        if (!IsPlanner(activation) || activation.State != TeamMemberStates.Active) return null;
        var run = _benchmarks.List().FirstOrDefault(run => run.ProjectId == activation.Place!.Id);
        if (run?.StartedAt is not { } started || run.State != BenchRunStates.Running || run.PendingLimit is not null
            || string.IsNullOrWhiteSpace(run.Brief) || started.UtcDateTime > now
            || run.InitialPlanner is { } planner && planner != (activation.InstanceId ?? activation.TeamMemberId)) return null;
        if (_projects.FindById(activation.Place!.Id) is not { Archived: false } project || Refusal(activation, project, run) is not null)
            return null;
        return new(started.UtcDateTime, TeamMemberSchedulingService.ManualRunTrigger, "card.plan:" + run.Id, Project: project.DisplayName);
    }

    internal TeamMemberCardPlanGround? Grounds(TeamMemberActivationV1 activation)
    {
        if (!HasPlanningRight(activation) || _projects.FindById(activation.Place!.Id) is not { Archived: false } project) return null;
        var run = _benchmarks.List().FirstOrDefault(run => run.ProjectId == project.Id);
        var reason = Refusal(activation, project, run);
        if (reason is not null) return new(project.DisplayName, null, [], [], reason);
        var brief = run?.Brief ?? _data.Read(ProjectPath(project) + "/brief.md").Content;
        if (run is { InitialPlanner: not null } && run.Phases?.FirstOrDefault() is { State: "running", Rounds: 0 } first)
            brief = BenchPhaseEffects.InitialBrief(_benchmarks.ReadKit(run.Id)) + BenchPhaseEffects.DeploymentInstructions(run, first);
        if (string.IsNullOrWhiteSpace(brief) || brief.Length > MaxBriefChars)
            return new(project.DisplayName, null, [], [], "planning-brief-unavailable");
        var members = Members(project);
        var assignees = members.Select(member => Route(member, project)).OfType<TeamMemberPlanAssignee>().ToArray();
        if (assignees.Length == 0) return new(project.DisplayName, null, [], [], "planning-route-unavailable");
        return new(project.DisplayName, brief, assignees, _cards.ScanAutomationJobsWithArchive(project.StorageLocation)
            .Select(card => card.Title).Distinct().Take(100).ToArray());
    }

    internal static string? Validate(IReadOnlyList<TeamMemberPlannedCard?>? plan, TeamMemberCardPlanGround? ground)
    {
        if (plan is null || plan.Count == 0) return null;
        if (ground is null) return "card-plan-not-granted";
        if (plan.Count > MaxCards) return "card-plan-limit";
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < plan.Count; index++)
        {
            var card = plan[index];
            if (card is null || string.IsNullOrWhiteSpace(card.Title) || card.Title.Length > 120 || !titles.Add(card.Title.Trim())
                || string.IsNullOrWhiteSpace(card.Summary) || TaskSummaryText.IsTooLong(card.Summary)
                || string.IsNullOrWhiteSpace(card.Prompt) || card.Prompt.Length > 4000
                || card.DependsOn is null || card.DependsOn.Any(dependency => dependency < 1 || dependency > index)
                || card.DependsOn.Distinct().Count() != card.DependsOn.Count)
                return "invalid-card-plan";
            if (ground.Reason is null && !ground.Members.Any(member => member.MemberId == card.MemberId))
                return "card-plan-member-out-of-scope";
        }
        return null;
    }

    internal TeamMemberCardPlanResult Publish(TeamMemberActivationV1 activation, string occurrence,
        TeamMemberCardPlanGround ground, IReadOnlyList<TeamMemberPlannedCard?>? plan)
    {
        if (_projects.FindById(activation.Place!.Id) is not { Archived: false } project)
            return new([], "planning-project-unavailable");
        var ids = new List<string>();
        var source = CreationSourcePrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(occurrence)));
        var drafts = plan ?? [];
        // Recover the durable prefix even if the Owner stopped planning after an interrupted publication.
        for (var index = 0; index < drafts.Count; index++)
        {
            var existing = _cards.FindPublishedJob($"plan-{source[^64..]}-{index + 1}", project.StorageLocation);
            if (existing?.CreationSource != source) break;
            ids.Add(existing.Key ?? existing.Id);
        }
        string? Check() => ground.Reason ?? Refusal(activation, project,
            _benchmarks.List().FirstOrDefault(run => run.ProjectId == project.Id));
        if (Check() is { } refusal) return new(ids, refusal);
        if (drafts.Count == 0) return new([], "no-cards-planned");
        var members = Members(project).Select(member => member.InstanceId ?? member.TeamMemberId).ToHashSet(StringComparer.Ordinal);
        if (drafts.Any(draft => !members.Contains(draft!.MemberId))) return new(ids, "card-plan-member-out-of-scope");
        for (var index = ids.Count; index < drafts.Count; index++)
        {
            if (Check() is { } stopped) return new(ids, stopped);
            var draft = drafts[index]!;
            var route = ground.Members.Single(member => member.MemberId == draft.MemberId);
            var id = $"plan-{source[^64..]}-{index + 1}";
            var created = _mutations.CreatePlannedCard(new AgentStudio.Shared.CreateTaskRequest
            {
                Id = id, Title = draft.Title, Summary = draft.Summary, PromptMarkdown = draft.Prompt,
                Project = project.Id, TargetState = TaskStates.Backlog, CreationSource = source,
                CreatedBy = TimelineActors.TeamMember(activation.TeamMemberId, occurrence),
                CliType = route.Cli, Model = route.Model, ThinkingLevel = route.Level,
            }, new TaskReferences { DependsOn = draft.DependsOn.Select(position => new TaskDependencyReference(ids[position - 1])).ToList() });
            var card = _cards.FindPublishedJob(created ?? id, project.StorageLocation);
            if (card?.CreationSource != source) throw new IOException("Planned card creation could not be confirmed.");
            ids.Add(card.Key ?? card.Id);
        }
        // The Ready entry hook queues the normal brief check under the lane lock.
        foreach (var id in ids)
        {
            if (Check() is { } stopped) return new(ids, stopped);
            var card = _cards.FindPublishedJob(id, project.StorageLocation);
            if (card is null) throw new IOException("The planned card is unavailable.");
            if (card.State != TaskStates.Backlog) continue;
            var result = _states.MoveJob(id, TaskStates.Ready, project.StorageLocation,
                cause: TimelineActors.TeamMember(activation.TeamMemberId, occurrence), expectedSourceState: TaskStates.Backlog);
            if (result.Status != MoveJobStatus.Success) throw new IOException("Planned card could not enter Ready: " + result.Message);
        }
        return new(ids, null);
    }

    private static string ProjectPath(ProjectRecord project) => StudioProjectDataPaths.Project(project.WorkspaceId, project.Id);

    private string? Refusal(TeamMemberActivationV1 activation, ProjectRecord project, BenchRun? run)
    {
        var current = _activations.FindByRecordKey(project.WorkspaceId, activation.TeamMemberId);
        if (current is not { State: TeamMemberStates.Active } || current.ActivationRevision != activation.ActivationRevision
            || !IsPlanner(current) || _security.OperatorKillRequested
            || !_security.HasLiveTeamMemberGrant(project.WorkspaceId, current.InstanceId ?? current.TeamMemberId, Operation))
            return "card-plan-not-granted";
        var setting = _data.Read(ProjectPath(project) + "/project.json").Content;
        if (!HasPlanningRight(current, Definition(project)))
            return "card-plan-not-granted";
        if (setting is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(setting);
                if (json.RootElement.ValueKind != JsonValueKind.Object) return "team-planning-setting-invalid";
                if (json.RootElement.TryGetProperty("teamPlanning", out var value))
                {
                    if (value.ValueKind != JsonValueKind.String) return "team-planning-setting-invalid";
                    if (value.GetString() == "off") return "team-planning-off";
                    if (value.GetString() != "on") return "team-planning-setting-invalid";
                }
            }
            catch (JsonException) { return "team-planning-setting-invalid"; }
        }
        if (run is null) return null;
        if (BenchLimitPolicy.HoldReason(run.PendingLimit ?? run.State) is { } reason) return reason;
        if (run.State != BenchRunStates.Running || _settings.Get(project.DisplayName).PickupMode == PickupModes.Paused)
            return "bench-run-stopped";
        return _limits.Observe(run, _clock.GetUtcNow(), fresh: true) is { } reached ? BenchLimitPolicy.HoldReason(reached) : null;
    }

    private TeamDefinition? Definition(ProjectRecord project) =>
        TeamDefinitionEditor.Definition(_data.ReadSnapshot(refreshRemote: false), new(project.WorkspaceId, project.Id));

    private TeamMemberActivationV1[] Members(ProjectRecord project)
    {
        var team = Definition(project);
        return _activations.Instances(project.WorkspaceId).Where(member =>
            team?.Members.Contains(member.InstanceId ?? member.TeamMemberId) == true &&
            member.State is TeamMemberStates.Active or TeamMemberStates.Shadow &&
            member.Place?.Id == project.Id).ToArray();
    }

    private TeamMemberPlanAssignee? Route(TeamMemberActivationV1 member, ProjectRecord project)
    {
        var route = member.BenchmarkSettings;
        if (route is not null) return new(member.InstanceId ?? member.TeamMemberId, member.Descriptor.Title, route.Cli, route.Model, route.Level);
        var selected = TeamMemberSweepCoordinator.SelectOccurrenceRoute(_selection, member, project.DisplayName, (_, _) => true).Result;
        return selected.ShouldLaunch && selected.Route.Model is { } model
            ? new(member.InstanceId ?? member.TeamMemberId, member.Descriptor.Title, selected.Route.CliType, model,
                selected.Route.ThinkingLevel ?? member.Descriptor.Model.Thinking) : null;
    }
}
