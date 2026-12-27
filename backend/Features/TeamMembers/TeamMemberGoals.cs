using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.RunnerProtocol;
using AgentStudio.Shared;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberGoalGround(string ProjectId, string Project, string Key, string Title,
    string Type, string State, string Owner, int? Rank, bool HardLimit, string? TargetDate,
    GoalCheck? Check, GoalThreshold? Threshold, string? Measure, string? Health, string[] Documents,
    int StateChanges, GoalReportView? PriorReport)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerInstanceId { get; init; }
    /// <summary>The goal file revision the run read (AGT-4975). Stored in the version set, not put into the prompt.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? Revision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? Content { get; init; }
}

public sealed record TeamMemberGoalReport(string Key, string State, string Trend);
public sealed record TeamMemberGuardrailBreach(string Key, string Reason, string EvidenceRef);

public sealed class TeamMemberGoals(GoalService goals, TaskScannerService cards, TaskStateMachine states,
    TaskMutationService tasks, ProjectRegistry projects, RunLeaseService leases, GoalJournal journal,
    GoalStateService? goalStates = null, AgentStudio.DecisionRecords.StudioDecisionStore? decisionStore = null)
{
    internal IEnumerable<TeamMemberTrigger> GoalTriggers(TeamMemberActivationV1 activation,
        IReadOnlyList<ProjectRecord> allowed, DateTime now, TimeZoneInfo zone)
    {
        if (goalStates is null) yield break;
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var due = local.Date.AddHours(8);
        if (due > local) due = due.AddDays(-1);
        var daily = zone.IsInvalidTime(due) ? (DateTime?)null : TimeZoneInfo.ConvertTimeToUtc(due, zone);
        foreach (var project in allowed)
        foreach (var goal in goals.List(project.Id)?.Items ?? [])
        {
            if (!GoalOccurrence.Leads(goal, activation) || !goals.HoldsPursue(goal.Key, activation.Handle!)) continue;
            var reference = GoalOccurrence.Reference(project.Id, goal.Key);
            var started = DateTimeOffset.TryParse(goal.LastStateChange?.At, out var changed) ? changed.UtcDateTime : activation.ActivatedAt;
            if (daily is { } scheduledAt && scheduledAt >= activation.ActivatedAt && scheduledAt >= started)
                yield return new(scheduledAt, GoalOccurrence.Daily, reference, Project: project.Id);
            var status = goalStates.Status(project.Id, goal.Key);
            var events = (status?.Problems.Where(problem => problem.Kind != GoalProblemKinds.MilestoneOverdue).Select(problem => problem.Since) ?? [])
                .Concat(goal.History.Where(entry => entry.Field is null)
                    .Select(entry => DateTimeOffset.TryParse(entry.At, out var at) ? at.UtcDateTime : DateTime.MinValue))
                .Concat(goal.Milestones.Where(milestone => milestone.DisplayState == "overdue")
                    .Select(milestone => DateTime.SpecifyKind(DateTime.Parse(milestone.Due, System.Globalization.CultureInfo.InvariantCulture)
                        .AddDays(1), DateTimeKind.Utc)))
                .Concat(decisionStore?.ListGoal(project.Id, goal.Key)
                    .Where(decision => decision.Status == AgentStudio.DecisionRecords.StudioDecisionStatuses.Decided)
                    .Select(decision => decision.EffectiveStep.AtUtc) ?? []);
            var latest = events.Where(at => at >= activation.ActivatedAt && at <= now).DefaultIfEmpty().Max();
            if (latest != default)
                yield return new(latest, GoalOccurrence.Event, reference, Project: project.Id);
        }
    }

    internal GoalOccurrenceGround? OccurrenceGround(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation)
    {
        var reference = GoalOccurrence.Target(receipt);
        if (reference is null || goalStates is null) return null;
        foreach (var project in OpenProjects(receipt.WorkspaceId).Where(project =>
                     TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)))
        {
            var list = goals.List(project.Id)?.Items ?? [];
            var goal = list.FirstOrDefault(goal => GoalOccurrence.Reference(project.Id, goal.Key) == reference);
            if (goal is null || !GoalOccurrence.Leads(goal, activation) ||
                !goals.HoldsPursue(goal.Key, activation.Handle!) || goalStates.Status(project.Id, goal.Key) is not { } status) continue;
            var goalCards = cards.ScanAutomationJobsWithArchive(project.StorageLocation)
                .Where(card => card.Goal?.Key == goal.Key)
                .Select(card => new GoalOccurrenceCard(card.Key ?? card.Id, card.Title, card.State)).ToArray();
            return GoalOccurrence.FitGrounds(new(project.Id, project.DisplayName, goal, status,
                journal.Read(project.Id, goal.Key, null, 20, _ => true)?.Entries ?? [],
                list.Where(item => item.Type == GoalContracts.Guardrail).OrderBy(item => item.Rank).ToArray(), goalCards));
        }
        return null;
    }

    private IEnumerable<ProjectRecord> OpenProjects(string workspaceId) =>
        projects.List().Where(project => project.WorkspaceId == workspaceId && !project.Archived);

    /// <summary>The goal a session works on, its project, and whether its goal store could be read.</summary>
    private (ProjectRecord? Project, GoalView? Goal, bool Readable) SessionGoal(string workspaceId, string? reference)
    {
        if (reference is null || GoalOccurrence.ParseReference(reference) is not { } target ||
            OpenProjects(workspaceId).FirstOrDefault(project => project.Id == target.Project) is not { } project)
            return (null, null, true);
        var list = goals.List(project.Id);
        var goal = list?.Items.FirstOrDefault(goal => goal.Key == target.Key);
        return (project, goal, goal is not null || list is { Invalid.Count: 0 });
    }

    /// <summary>Why <see cref="OccurrenceGround"/> had no goal to work on.</summary>
    internal string OccurrenceSkip(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation)
    {
        var (project, goal, readable) = SessionGoal(receipt.WorkspaceId, GoalOccurrence.Target(receipt));
        if (!readable) return TeamMemberClaimSkip.GoalNotReadable;
        if (project is null || goal is not { Type: GoalContracts.Outcome, State: "active" }) return TeamMemberClaimSkip.GoalNotOpen;
        if (!GoalOccurrence.Leads(goal, activation)) return TeamMemberClaimSkip.GoalLeadChanged;
        return TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)
            ? TeamMemberClaimSkip.GoalNotOpen : TeamMemberClaimSkip.NoProjectInScope;
    }

    /// <summary>Keys of the open goal sessions whose goal meanwhile has another team lead.</summary>
    internal IReadOnlySet<string> FormerLeadSessions(string workspaceId, IEnumerable<TeamMemberOccurrenceReceipt> receipts,
        Func<string, TeamMemberActivationV1?> member) =>
        receipts.Where(row => GoalOccurrence.IsGoal(row.WakeCause)
                && row.State is TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Admitted)
            .GroupBy(GoalOccurrence.Target)
            .SelectMany(group => SessionGoal(workspaceId, group.Key).Goal?.TeamLeadInstance is { } lead
                ? group.Where(row => member(row.TeamMemberId)?.Handle != lead) : [])
            .Select(row => row.Key).ToHashSet(StringComparer.Ordinal);

    internal string PublishOccurrence(TeamMemberActivationV1 activation, GoalOccurrenceGround ground,
        TeamMemberOccurrenceResponseV1 response, DateTime at)
    {
        var text = GoalOccurrence.Text(response.Assessment, response.IntendedActions);
        var entry = text is null || activation.Handle is null ? null : journal.AppendTeamLeadReport(
            ground.ProjectId, ground.Goal.Key, activation.Handle, at, text, GoalOccurrence.Refs(response.IntendedActions!));
        return entry?.Id ?? throw new IOException("Goal report could not be published.");
    }

    internal const string BreachSourcePrefix = "persona-goal-breach:";

    internal const string DraftPrompt = "You may propose one goal for Owner review with goalDraft " +
        "{project,title,type,measure,threshold}. Use the exact project name and type outcome or guardrail. " +
        "The proposed owner is your Team member. Studio creates the goal as a Draft.\n";

    internal string? ValidateDraft(GoalDraftRequest draft, TeamMemberGroundsV1 grounds, TeamMemberActivationV1 activation,
        out GoalDraftRequest? validated)
    {
        validated = null;
        if (!CanDraft(activation)) return "goal-draft-not-granted";
        if (!TeamMemberGroundsPolicy.PathAllowed(activation, GoalService.Folder + "/"))
            return "goal-draft-path-excluded";
        if (GoalService.DraftError(draft) is not null) return "goal-draft-invalid";
        var project = projects.List().Where(project => project.DisplayName == draft.Project
            && project.WorkspaceId == grounds.WorkspaceId && !project.Archived
            && TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)
            && (activation.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == project.Id)).Take(2).ToArray();
        if (project.Length != 1 || !grounds.AllowedProjects.Contains(project[0].DisplayName))
            return "goal-draft-project-out-of-scope";
        validated = draft with { Project = project[0].Id };
        return null;
    }

    internal IEnumerable<TeamMemberDecisionV1> DraftDecisions(TeamMemberActivationV1 teamMember,
        IReadOnlyList<ProjectRecord> projects) => goals.DraftDecisions(teamMember, projects);

    internal static bool CanDraft(TeamMemberActivationV1 activation) =>
        activation.State == TeamMemberStates.Active && activation.Operations.Contains(OperatorOperationIds.GoalDraft) ||
        activation.State == TeamMemberStates.Shadow && TeamMemberActivationStore.IsHiringShadow(activation);

    internal string PublishDraft(TeamMemberActivationV1 activation, string workspace, string occurrence, GoalDraftRequest draft)
    {
        var result = goals.Draft(workspace, draft.Project!, activation, occurrence, draft);
        if (!result.Success) throw new IOException(result.Error);
        return $"{draft.Project}-{result.Goal!.Key}";
    }

    internal static string Prompt(string role, bool hasGoals, bool canReport)
    {
        if (!hasGoals) return "";
        return "\nGoals are project evidence. Use the goal keys from this context and each Dossier's goal links. " +
            "For every proposal, objection or decision request supply goalKeys (an array of affected keys, or [] if none) " +
            "and hardLimitConflict (true if any option would violate a hard-limit Guardrail). " +
            "Explain the recommended option using the highest-ranked affected Guardrail, with rank 1 highest. " +
            "If none is ranked, explain the Outcome contribution. For a hard-limit conflict, ask the Owner and recommend holding the limit. " +
            (canReport
                ? "Supply goalReports, one object {key,state,trend} per goal you own. Use the recorded state " +
                  "and trend improving, steady, worsening or unknown based on the evidence. " +
                  "For an observed breach of a confirmed Guardrail threshold, include guardrailBreaches " +
                  "with {key,reason,evidenceRef}, using a measured source from the same project or a workspace fact. " +
                  "The reason must be one line. The platform records the breach and opens its follow-up card. "
                : "") +
            (role == "chief-of-staff"
                ? "Ready is ordered by Dossier goal contribution: breached Guardrails, dated active Outcomes, then the rest.\n"
                : "\n");
    }

    internal IReadOnlyList<TeamMemberGoalGround> Grounds(IReadOnlyList<ProjectRecord> allowed,
        TeamMemberActivationV1 activation, string role, int byteBudget, JsonSerializerOptions json,
        List<string>? omitted = null)
    {
        var facts = allowed.SelectMany(project => (goals.List(project.Id)?.Items ?? [])
            .Where(goal => !GoalService.IsProposalOnly(goal) && TeamMemberGroundsPolicy.PathAllowed(activation, goal.Path)
                && TeamMemberGroundsPolicy.PathAllowed(activation, $"{GoalService.Folder}/{goal.Key}.json"))
            .Select(goal => new TeamMemberGoalGround(project.Id, project.DisplayName, goal.Key,
                goal.Title, goal.Type, goal.State, goal.Owner, goal.Rank, goal.HardLimit, goal.TargetDate,
                goal.Check, goal.Threshold, goal.Measure, goal.Health,
                goal.Documents.Where(doc => TeamMemberGroundsPolicy.PathAllowed(activation, doc.EntryPath))
                    .Select(doc => doc.Key ?? doc.Id).Take(20).ToArray(),
                goal.History.Count(entry => entry.Field is null), goal.LastReport)
            {
                OwnerInstanceId = goal.OwnerInstanceId,
                Revision = goal.Revision,
                Content = JsonSerializer.Serialize(goal, json),
            }))
            .GroupBy(goal => goal.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .OrderByDescending(goal => Owns(goal, activation, role)).ThenByDescending(goal => goal.HardLimit);
        var selected = new List<TeamMemberGoalGround>();
        foreach (var fact in facts)
        {
            var size = JsonSerializer.SerializeToUtf8Bytes(fact, json).Length + 1;
            if (size > byteBudget)
            {
                omitted?.Add(fact.Key);
                continue;
            }
            selected.Add(fact);
            byteBudget -= size;
        }
        return selected;
    }

    private static bool Owns(TeamMemberGoalGround goal, TeamMemberActivationV1 activation, string role) =>
        goal.OwnerInstanceId is { } instance ? instance == activation.InstanceId
            : goal.Owner == activation.Handle || goal.Owner == role && activation.Place?.Kind != TeamMemberPlaces.Project;

    internal static string? ValidateSignals(TeamMemberOccurrenceResponseV1 response, TeamMemberGroundsV1 grounds,
        TeamMemberActivationV1 activation)
    {
        var reports = response.GoalReports ?? [];
        var breaches = response.GuardrailBreaches ?? [];
        var available = grounds.Goals ?? [];
        var canReport = activation.Operations.Contains("team-member.report.publish", StringComparer.Ordinal);
        var owned = canReport ? available.Where(goal => Owns(goal, activation, grounds.RoleId)).ToArray() : [];
        if (reports.Count > owned.Length || breaches.Count > available.Count || !canReport && breaches.Count > 0)
            return "goal-report-out-of-scope";
        if (reports.Count != owned.Length || reports.Any(report => report is null ||
            !owned.Any(goal => goal.Key == report.Key && goal.State == report.State) ||
            report.Trend is not ("improving" or "steady" or "worsening" or "unknown")) ||
            reports.Select(report => report.Key).Distinct(StringComparer.Ordinal).Count() != reports.Count)
            return "goal-report-invalid";
        if (breaches.Any(breach => breach is null || GoalContracts.LineError(breach.Reason, "reason", 500) is not null ||
            !available.Any(goal => goal.Key == breach.Key && goal.Type == GoalContracts.Guardrail &&
                goal.Threshold?.Status == GoalContracts.ThresholdConfirmed &&
                grounds.Sources.Any(source => source.Ref == breach.EvidenceRef && source.Measured &&
                    (source.Project is null || source.Project == goal.Project)))) ||
            breaches.Select(breach => breach.Key).Distinct(StringComparer.Ordinal).Count() != breaches.Count)
            return "goal-breach-unverified";
        return null;
    }

    internal static string? PrepareDecisions(TeamMemberOccurrenceResponseV1 response, TeamMemberGroundsV1 grounds,
        DateTime now, out TeamMemberOccurrenceResponseV1 prepared)
    {
        prepared = response;
        if (response.Items is null) return "item-count-exceeded";
        var drafts = new List<TeamMemberItemDraftV1>(response.Items.Count);
        foreach (var draft in response.Items)
        {
            if (draft is null) return "item-schema-invalid";
            if (draft.Kind is not (TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Proposal or TeamMemberItemKinds.Objection))
            {
                if (draft.GoalKeys is not null || draft.HardLimitConflict) return "goal-decision-invalid";
                drafts.Add(draft);
                continue;
            }

            var available = grounds.Goals ?? [];
            if (grounds.Goals is null && draft.GoalKeys is null && !draft.HardLimitConflict)
            {
                drafts.Add(draft);
                continue;
            }
            if (draft.GoalKeys is not { } keys || keys.Count > Math.Min(20, available.Count) ||
                keys.Distinct(StringComparer.Ordinal).Count() != keys.Count ||
                keys.Any(key => !available.Any(goal => goal.Key == key &&
                    (draft.Project is null || draft.Project == goal.Project))))
                return "goal-decision-invalid";

            var affected = available.Where(goal => keys.Contains(goal.Key, StringComparer.Ordinal)).ToArray();
            if (draft.HardLimitConflict)
            {
                if (!affected.Any(goal => goal.HardLimit)) return "goal-hard-limit-unresolved";
                drafts.Add(draft with
                {
                    Kind = TeamMemberItemKinds.DecisionRequest,
                    DeadlineUtc = draft.DeadlineUtc > now ? draft.DeadlineUtc : now.AddDays(7),
                    Options = ["Hold the hard limit", "Owner decides how to proceed"],
                    RecommendedOption = "Hold the hard limit",
                    DraftCard = false, DossierKey = null, DossierSection = null,
                    DraftTitle = null, DraftPrompt = null, Summary = null, Improvement = null,
                });
            }
            else drafts.Add(draft);
        }
        prepared = response with { Items = drafts };
        return null;
    }

    internal IReadOnlyList<GoalView> GoalsForSources(string projectId,
        IReadOnlyList<AgentStudio.Magazine.MagazineSource> sources)
    {
        if (sources.Count == 0 || projects.FindById(projectId) is not { } project) return [];
        var paths = sources.Where(source => source.Kind == "dossier")
            .Select(source => source.Ref).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Where(source => source.Kind == "card"))
            if (cards.FindPublishedJob(source.Ref, project.StorageLocation)?.Dossier is { } dossier)
                paths.Add(dossier.Path);
        if (paths.Count == 0) return [];
        return (goals.ListForOrdering(projectId)?.Items ?? []).Where(goal =>
            !GoalService.IsProposalOnly(goal) && goal.Documents.Any(doc => paths.Contains(doc.EntryPath) || doc.Key is not null && paths.Contains(doc.Key)))
            .ToArray();
    }

    internal static string DescribeAffectedGoals(IEnumerable<(string Key, int? Rank)> affected, string rankingLabel)
    {
        var entries = affected.ToArray();
        var top = entries.Where(goal => goal.Rank is not null)
            .OrderBy(goal => goal.Rank).ThenBy(goal => goal.Key, StringComparer.Ordinal).FirstOrDefault();
        var text = "Affected goals: " + (entries.Length == 0 ? "None identified." : string.Join(", ", entries.Select(goal => goal.Key)) + ".");
        return top.Rank is { } rank ? text + $" {rankingLabel} {top.Key} (rank {rank})." : text;
    }

    internal static TeamMemberItemDraftV1 DescribeDecision(TeamMemberItemDraftV1 draft, TeamMemberGroundsV1 grounds)
    {
        if (draft.GoalKeys is not { } keys) return draft;
        var affected = (grounds.Goals ?? []).Where(goal => keys.Contains(goal.Key, StringComparer.Ordinal))
            .Select(goal => (goal.Key, Rank: !draft.HardLimitConflict || goal.HardLimit ? goal.Rank : null));
        var goals = "\n\n" + DescribeAffectedGoals(affected, "Recommendation protects");
        if (draft.HardLimitConflict)
            goals += " The Owner must decide. Without an answer, nothing changes.";
        return draft with { Body = draft.Body[..Math.Min(draft.Body.Length, 1200 - goals.Length)] + goals };
    }

    internal static IReadOnlyList<TeamMemberPublishedGoalReport> ReportsForPublication(TeamMemberOccurrenceResponseV1 response,
        TeamMemberGroundsV1 grounds, IReadOnlySet<string> breached) =>
        (response.GoalReports ?? []).Select(report => new TeamMemberPublishedGoalReport(
            grounds.Goals!.Single(goal => goal.Key == report.Key).ProjectId, report.Key,
            breached.Contains(report.Key) ? "breached" : report.State, report.Trend)).ToArray();

    /// <summary>
    /// AGT-5285: the goal reports of a goal's team lead become team-lead reports
    /// in that goal's journal, at the publication time. Reports for goals the
    /// member does not lead stay in the team member report only.
    /// </summary>
    internal void JournalTeamLeadReports(TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberPublishedGoalReport> reports, DateTime publishedAtUtc)
    {
        if (activation.Handle is not { } handle) return;
        foreach (var report in reports)
            try
            {
                journal.AppendTeamLeadReport(report.ProjectId, report.Key, handle, publishedAtUtc,
                    $"Goal report: state {report.State}, trend {report.Trend}.", []);
            }
            // The team member report is authoritative; a journal that cannot take the copy must not undo it.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                SilentCatch.Warn(error, $"Team-lead report for {report.Key} was not written to the goal journal");
            }
    }

    internal IReadOnlySet<string> ApplyBreaches(TeamMemberOccurrenceResponseV1 response, TeamMemberGroundsV1 grounds,
        TeamMemberActivationV1 activation, string occurrence)
    {
        var applied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var breach in response.GuardrailBreaches ?? [])
        {
            var goal = grounds.Goals!.Single(row => row.Key == breach.Key);
            var project = projects.FindById(goal.ProjectId);
            if (project is null || project.Archived || project.WorkspaceId != grounds.WorkspaceId) continue;
            var incident = goals.RecordBreach(project.Id, goal.Key, goal.StateChanges, goal.Threshold!,
                grounds.RoleId, breach.Reason);
            if (incident is null) continue;
            var identity = $"{project.Id}:{goal.Key}:{incident.Ordinal}";
            var id = "goal-breach-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            var source = BreachSourcePrefix + identity;
            if (cards.FindJob(id, project.StorageLocation) is null)
                tasks.CreateGoalBreachCard(new CreateTaskRequest
                {
                    Id = id, Project = project.Id, Title = $"Restore Guardrail {goal.Key}",
                    Summary = $"Investigate the breach of {goal.Key} and restore the Guardrail.",
                    CreationSource = source, CreatedBy = TimelineActors.TeamMember(activation.TeamMemberId, occurrence),
                    OwnerClientId = activation.ActivatedBy,
                    CitedPaths = [$"{GoalService.Folder}/{goal.Key}.json"],
                    PromptMarkdown = $"Restore Guardrail [{goal.Key}]({GoalService.Folder}/{goal.Key}.json).\n\n" +
                        $"Observed breach: {incident.Reason}",
                });
            if (cards.FindPublishedJob(id, project.StorageLocation)?.CreationSource != source &&
                cards.FindJob(id, project.StorageLocation)?.CreationSource != source)
                throw new IOException($"The follow-up card for Guardrail {goal.Key} could not be published.");
            applied.Add(goal.Key);
        }
        return applied;
    }

    internal async Task OrderReadyAsync(TeamMemberActivationV1 activation, string workspace, CancellationToken ct)
    {
        var readyProjects = cards.GetResidentIdentityFacts()
            .Where(card => card.State == TaskStates.Ready && !card.Fixture)
            .GroupBy(card => card.WatchPath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived &&
            readyProjects.Contains(project.StorageLocation) &&
            TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)))
        {
            var available = goals.ListForOrdering(project.Id)?.Items;
            if (available is not { Count: > 0 }) continue;
            var visible = available.Where(goal => !GoalService.IsProposalOnly(goal) && TeamMemberGroundsPolicy.PathAllowed(activation, goal.Path))
                .Select(goal => goal with { Documents = goal.Documents
                    .Where(doc => TeamMemberGroundsPolicy.PathAllowed(activation, doc.EntryPath)).ToArray() })
                .ToArray();
            await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try { states.OrderReadyByGoal(project.StorageLocation, visible, leases); }
            finally { LeaseEndpoints.ClaimGate.Release(); }
        }
    }

    internal static TaskInfo[] OrderReady(IEnumerable<TaskInfo> cards, IReadOnlyList<GoalView> goals)
    {
        var byDocument = goals.SelectMany(goal => goal.Documents.Select(doc => (doc.EntryPath, Goal: goal)))
            .ToLookup(link => link.EntryPath, link => link.Goal, StringComparer.OrdinalIgnoreCase);
        return cards.OrderBy(card =>
            {
                var linked = byDocument[card.Dossier?.Path ?? ""];
                if (linked.Any(goal => goal.Type == GoalContracts.Guardrail && goal.State == "breached")) return 0;
                if (linked.Any(goal => goal.Type == GoalContracts.Outcome && goal.State == "active" && goal.TargetDate is not null)) return 1;
                return 2;
            })
            .ThenBy(card => card.Order).ThenBy(card => card.Id, StringComparer.Ordinal).ToArray();
    }
}
