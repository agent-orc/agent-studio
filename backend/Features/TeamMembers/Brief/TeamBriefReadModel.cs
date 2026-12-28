using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Milestones;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5397: the team in one short answer. It joins the member activations, their permissions, the goals of
/// the projects the caller may read and the results the members published. Reads only.
/// A result is a completed report, an entry of a goal session, a checked card or a proposed milestone;
/// a planned run that did not happen left a stub and is never one.
/// </summary>
internal sealed partial class TeamBriefReadModel(TeamMemberActivationStore activations, AccessSecurityStore security,
    TeamMemberSchedulingService scheduling, TeamMemberReportStore reports, TeamMemberItemStore items,
    WorkspaceSettingsService settings, WorkspaceQuotaService quota, ProjectRegistry projects, TaskScannerService scanner,
    GoalService goals, GoalStateService states, GoalJournal journal, GoalJournalStore journalStore, MilestoneStore milestones,
    ProjectDocsService docs, TimeProvider clock)
{
    internal const int ActivityLimit = 20;
    internal const int MemberResults = 5;
    internal const int JournalEntries = 8;
    private const string NothingNew = "Checked everything and found nothing new.";

    internal TeamBriefResponse Read(HttpContext context, string workspaceId)
    {
        var view = View(context, workspaceId);
        return Read(context, view, Results(view, view.Members));
    }

    private TeamBriefResponse Read(HttpContext context, TeamView view, IReadOnlyList<PendingResult> results)
    {
        var last = results.GroupBy(result => result.Result.Member).ToDictionary(group => group.Key, group => group.First().Resolve());
        var standing = view.Standing;
        return new(
            new(standing.State, standing.SinceUtc, standing.Reason, standing.PermissionEndsAtUtc, standing.Permission,
                security.TeamGrantDuration(view.WorkspaceId), StudioDecisionContext.Owner(context, security) is not null, standing.Members.Count,
                standing.Members.Count(member => member.Works)),
            view.Projects.SelectMany(project => Goals(view, project)).OrderBy(goal => goal.Kind == TeamBriefGoalKinds.Limit)
                .ThenBy(goal => Order(goal.State)).ThenBy(goal => goal.Since ?? DateTime.MaxValue)
                .ThenBy(goal => goal.Key, StringComparer.Ordinal).ToArray(),
            view.Members.Select(member => Member(view, member, last.GetValueOrDefault(member.InstanceId!)))
                .OrderBy(member => member.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            results.Take(ActivityLimit).Select(result => result.Resolve()).ToArray());
    }

    /// <summary>The achieved, closed and dropped goals of the readable projects, newest first (AGT-5558).</summary>
    internal TeamBriefArchiveResponse ReadArchive(HttpContext context, string workspaceId)
    {
        var view = View(context, workspaceId);
        return new(view.Projects.SelectMany(project => view.GoalList(project)
                .Where(goal => GoalContracts.IsArchived(goal.Type, goal.State))
                .Select(goal => new TeamBriefArchivedGoal(project.Id, goal.Key, view.Text.Title(goal.Title), goal.State,
                    Responsible(view, goal), GoalStanding.Date(goal.ArchivedAt))))
            .OrderByDescending(goal => goal.At ?? DateTime.MinValue).ThenBy(goal => goal.Key, StringComparer.Ordinal).ToArray());
    }

    /// <summary>One goal with its steps, journal and documents; null for an unknown, hidden or drafted goal.</summary>
    internal TeamBriefGoalResponse? ReadGoal(HttpContext context, string workspaceId, string projectId, string key)
    {
        var view = View(context, workspaceId);
        if (view.Projects.FirstOrDefault(row => string.Equals(row.Id, projectId, StringComparison.OrdinalIgnoreCase)) is not { } project
            || view.GoalList(project).FirstOrDefault(goal => goal.Key == key) is not { } goal) return null;
        var standing = states.Standings(project.Id, [goal], view.CanRead)[goal.Key];
        var entries = journal.Read(project.Id, goal, null, JournalEntries, view.CanRead).Entries;
        return new(Goal(view, project, goal, standing), Who(view, goal, standing),
            goal.Milestones.OrderBy(step => step.Due, StringComparer.Ordinal)
                .Select(step => new TeamBriefStep(view.Text.Title(step.Title), step.Due, step.DisplayState)
                    { ReachedAt = GoalStanding.Date(step.ReachedAt) }).ToArray(),
            entries.Select(entry => new TeamBriefJournalEntry(entry.At, By(view, entry), JournalText(view, goal, entry)))
                .Where(entry => entry.Text.Length > 0).ToArray(),
            goal.Documents.Select(document => new TeamBriefDocument(project.Id, document.Key ?? document.Id,
                view.Text.Title(document.Title))).ToArray())
        {
            Page = goal.Page is { } page ? new TeamBriefDocument(project.Id, page.Id, view.Text.Title(page.Title)) : null,
        };
    }

    /// <summary>One member with its purpose, last results and budget; null for an unknown or former member.</summary>
    internal TeamBriefMemberResponse? ReadMember(HttpContext context, string workspaceId, string instanceId)
    {
        var view = View(context, workspaceId);
        if (view.Members.FirstOrDefault(row => row.InstanceId == instanceId) is not { } member) return null;
        var results = Results(view, [member]).Take(MemberResults).Select(result => result.Resolve()).ToArray();
        var budget = scheduling.Budget(view.WorkspaceId, view.Now, quota.Snapshot(view.WorkspaceId).Limits?.ModelTokensPerWeek,
            view.Members).TeamMembers.GetValueOrDefault(member.InstanceId!);
        // The chat answers in the context of one project: the member's own, or the first it covers.
        var project = member.State != TeamMemberStates.Active ? null
            : member.Place is { Kind: TeamMemberPlaces.Project } place ? view.Projects.FirstOrDefault(row => row.Id == place.Id)
            : view.Projects.FirstOrDefault(row => TeamMemberGroundsPolicy.AllowsProject(member, row.Id, row.DisplayName));
        return new(Member(view, member, results.FirstOrDefault()), view.Text.Sentence(member.Descriptor.Charter), results,
            new(budget?.UsedTokens ?? 0, budget?.AllowanceTokens ?? member.Allowance.TokensPerWeek))
        {
            Chat = project is not null && member.Handle is { } handle ? new(handle, project.DisplayName) : null,
        };
    }

    private TeamView View(HttpContext context, string workspaceId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var list = activations.List(workspaceId);
        var open = projects.List().Where(project => !project.Archived
            && string.Equals(project.WorkspaceId, list.WorkspaceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        // A former member does not work any more, and neither does the member of an archived project.
        var members = list.Instances.Where(member => member.InstanceId is not null
            && member.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired)
            && (member.Place?.Kind != TeamMemberPlaces.Project || open.Any(project => project.Id == member.Place.Id))).ToArray();
        var permissions = security.TeamMemberPermissions(list.WorkspaceId, now);
        var standing = TeamStandingPolicy.Evaluate(members.Select(member => new TeamMemberStandingFacts(member.InstanceId!,
            member.State, StateSince(member), member.Hiring is not { Onboarded: false }, NeedsPermission(member),
            permissions.GetValueOrDefault(member.InstanceId!))).ToArray(), security.OperatorKillRequested, now);
        return new(list.WorkspaceId, now, members, standing,
            open.Where(project => StudioDecisionEndpoints.CanReadProject(context, project.Id, projects)).ToArray(),
            record => StudioDecisionEndpoints.CanRead(context, record, projects), projects, scanner, goals, docs);
    }

    /// <summary>The start of the current state: a pause, or the last change into running.</summary>
    private static DateTime StateSince(TeamMemberActivationV1 member)
        => member is { State: TeamMemberStates.Paused, PausedAt: { } paused } ? paused
            : member.History.LastOrDefault(change => change.Action is "activate" or "resume")?.At ?? member.ActivatedAt;

    /// <summary>A member whose every operation is observation or dispatch never gets a standing grant.</summary>
    private static bool NeedsPermission(TeamMemberActivationV1 member)
        => member.Operations.Any(AccessSecurityStore.NeedsTeamMemberGrant);

    private TeamBriefMember Member(TeamView view, TeamMemberActivationV1 member, TeamBriefResult? last)
    {
        var standing = view.Standing.Members.First(row => row.InstanceId == member.InstanceId);
        return new(member.InstanceId!, TeamView.Name(member), member.Descriptor.Title, member.Descriptor.Aspect.Replace('-', ' '),
            standing.StopReason ?? TeamStandings.Working)
        {
            LastRun = last is null ? null : new(last.At, last.Text),
            // A planned time of a member that does not work would be a promise nobody keeps.
            NextRunAt = standing.Works ? TeamMemberSchedulingService.NextWake(view.WorkspaceId, member,
                view.Receipts(scheduling), view.Now, TeamMemberSchedulingService.WorkspaceZone(settings, view.WorkspaceId))?.AtUtc : null,
        };
    }

    private IEnumerable<TeamBriefGoal> Goals(TeamView view, ProjectRecord project)
    {
        var listed = view.GoalList(project).Where(goal => goal.Type == GoalContracts.Guardrail
            || goal.State is "proposed" or "active" or "paused").ToArray();
        var standings = states.Standings(project.Id, listed, view.CanRead);
        return listed.Select(goal => Goal(view, project, goal, standings[goal.Key]));
    }

    private static TeamBriefGoal Goal(TeamView view, ProjectRecord project, GoalView goal, GoalStanding standing)
    {
        var limit = goal.Type == GoalContracts.Guardrail;
        var row = new TeamBriefGoal(project.Id, project.DisplayName, goal.Key, view.Text.Title(goal.Title),
            limit ? TeamBriefGoalKinds.Limit : TeamBriefGoalKinds.Goal, standing.State) { Since = standing.SinceUtc };
        string? Title(string? text) => view.Text.Title(text) is { Length: > 0 } title ? title : null;
        return limit
            ? row with { Check = Title(goal.Check?.What), Threshold = Title(goal.Threshold?.Value), Trend = goal.LastReport?.Trend }
            : row with
            {
                Steps = goal.Milestones.Length,
                StepsDone = goal.Milestones.Count(step => step.State == "reached"),
                Next = Title(goal.Milestones.Where(step => step.State == "planned")
                    .OrderBy(step => step.Due, StringComparer.Ordinal).FirstOrDefault()?.Title),
                WaitsFor = Title(standing.Waits.FirstOrDefault(wait => wait.Title is not null)?.Title),
            };
    }

    private static int Order(string state) => state switch
    {
        GoalSteeringStates.WaitingForOwner or "breached" => 0,
        GoalSteeringStates.AtRisk => 1,
        GoalSteeringStates.Stalled => 2,
        GoalSteeringStates.Running => 3,
        GoalSteeringStates.Paused => 4,
        _ => 5,
    };

    /// <summary>Who takes the next step: the owner while the goal waits for them, else the lead of the goal.</summary>
    private static string? Who(TeamView view, GoalView goal, GoalStanding standing)
    {
        if (standing.State is GoalSteeringStates.WaitingForOwner or GoalSteeringStates.Paused or "proposed") return "The owner";
        return Responsible(view, goal);
    }

    /// <summary>The lead of the goal, else the member that owns it.</summary>
    private static string? Responsible(TeamView view, GoalView goal)
    {
        var lead = goal.TeamLeadInstance is null ? null : view.Members.FirstOrDefault(member => TeamView.Answers(member, goal.TeamLeadInstance));
        return lead is not null ? TeamView.Name(lead) : string.IsNullOrWhiteSpace(goal.OwnerName) ? null : goal.OwnerName;
    }

    private static string By(TeamView view, GoalJournalEntry entry) => entry.AuthorKind switch
    {
        "owner" => "The owner",
        _ => view.Members.FirstOrDefault(member => TeamView.Answers(member, entry.Author)) is { } member ? TeamView.Name(member)
            : entry.AuthorKind == "team-member" ? "A former member" : "Studio",
    };

    private static string JournalText(TeamView view, GoalView goal, GoalJournalEntry entry)
    {
        if (entry.Id.StartsWith("history:", StringComparison.Ordinal)
            && int.TryParse(entry.Id.AsSpan(8), out var index) && index < goal.History.Length)
        {
            var change = goal.History[index];
            var text = change.Field switch
            {
                null => $"{StateChange(change.To)}. {change.Reason}",
                // The history names a step by its id ("M2: Added."); the person knows its title.
                "milestone" => entry.Refs.Count == 1 && goal.Milestones.FirstOrDefault(step => step.Id == entry.Refs[0]) is { } step
                    ? $"{step.Title}: {change.Reason[(step.Id.Length + 1)..].Trim()}" : change.Reason,
                "rank" => $"The order of the limits changed. {change.Reason}",
                "threshold" => $"The threshold changed to {change.To}. {change.Reason}",
                _ => change.Reason,
            };
            return view.Text.Title(text);
        }
        // A milestone of the chronicle starts with its id; a goal session lists its machine actions after the assessment.
        var own = entry.Refs.Count > 0 && entry.Text.StartsWith(entry.Refs[0] + " ", StringComparison.Ordinal)
            ? entry.Text[(entry.Refs[0].Length + 1)..] : entry.Text;
        return entry.Kind == GoalJournalKinds.TeamLeadReport ? view.Text.Sentence(own.Split('\n')[0])
            : own.Length == 0 ? "" : view.Text.Title(char.ToUpperInvariant(own[0]) + own[1..]);
    }

    private static string StateChange(string state) => state switch
    {
        "proposed" => "Proposed",
        "active" => "Started",
        "paused" => "Paused",
        "achieved" => "Reached",
        "closed" => "Closed",
        "dropped" => "Given up",
        "healthy" => "Kept",
        "at-risk" => "At risk",
        "breached" => "Not kept",
        _ => "Changed",
    };

    /// <summary>The results of these members, newest first. Texts are written only for the rows a caller takes.</summary>
    private IReadOnlyList<PendingResult> Results(TeamView view, IReadOnlyList<TeamMemberActivationV1> members)
    {
        var found = new List<PendingResult>();
        void Add(TeamMemberActivationV1 member, DateTime at, Func<(string Text, TeamBriefTarget? Target)> read,
            string? run = null, string? milestone = null)
            => found.Add(new(new(at, member.InstanceId!, ""), read) { Run = run, MilestoneState = milestone });

        var byReport = reports.List(view.WorkspaceId).Where(report => report.IsCompleted)
            .ToLookup(report => members.FirstOrDefault(member => member.OwnsRecord(report.TeamMemberId, report.InstanceId)));
        var published = new HashSet<(string? Handle, DateTime At)>();
        foreach (var member in members)
        {
            foreach (var report in byReport[member])
            {
                published.Add((member.Handle, report.PublishedAtUtc));
                Add(member, report.PublishedAtUtc, () => Report(view, report), report.OccurrenceKey);
            }
            if (CardStewardRole.Is(member))
                foreach (var run in scheduling.ProfileRecords(view.WorkspaceId, member).Log.Select(entry => entry.Event)
                             .Where(run => run is { Kind: "run-end", State: TeamMemberOccurrenceStates.Completed, TriggerRefs.Count: > 0 }))
                    Add(member, run.AtUtc, () => Checked(view, run));
        }
        foreach (var project in view.Projects)
        {
            foreach (var milestone in milestones.List(project.Id))
                if (members.FirstOrDefault(member => member.InstanceId == milestone.ProposedBy) is { } author)
                    Add(author, milestone.CreatedAt, () => ($"Proposed a milestone: {view.Text.Title(milestone.Name)}.",
                        milestone.SourceKind == MilestoneSourceKinds.Goal ? view.Target(milestone.SourceRef) : null),
                        milestone: milestone.State);
            foreach (var goal in view.GoalList(project))
                foreach (var entry in journalStore.List(project.Id, goal.Key).Where(entry => entry.Kind == GoalJournalKinds.TeamLeadReport))
                    // A department report about a goal is also copied into its journal; it is one result.
                    if (members.FirstOrDefault(member => TeamView.Answers(member, entry.Author)) is { } author
                        && !published.Contains((author.Handle, entry.At)))
                        Add(author, entry.At, () => (view.Text.Sentence(entry.Text.Split('\n')[0]),
                            new(TeamBriefTargets.Goal, view.Text.Title(goal.Title), project.Id, goal.Key)));
        }
        return found.OrderByDescending(result => result.Result.At).ThenBy(result => result.Result.Member, StringComparer.Ordinal).ToArray();
    }

    private (string, TeamBriefTarget?) Report(TeamView view, TeamMemberReportRecordV1 report)
    {
        var first = report.OpenItems.FirstOrDefault();
        var text = view.Text.Sentence(report.StatusReason);
        if (text.Length == 0) text = view.Text.Sentence(first?.Title);
        if (text.Length == 0 && report.GoalReports.Count > 0) text = "Checked the goal.";
        var targets = report.OpenItems.Select(open => items.Find(view.WorkspaceId, open.ItemId)).OfType<TeamMemberItemV1>()
            .SelectMany(item => new[] { item.PromotedTaskKey, item.DossierKey })
            .Concat(report.GoalReports.Select(goal => goal.Key));
        return (text.Length == 0 ? NothingNew : text, targets.OfType<string>().Select(view.Target).FirstOrDefault(target => target is not null));
    }

    private static (string, TeamBriefTarget?) Checked(TeamView view, TeamMemberLogEventV1 run)
        => (run.OutputIds.Count > 0 ? "Checked a card and noted what is missing." : "Checked a card before the work starts.",
            view.Target(run.TriggerRefs[0]));

    private sealed record PendingResult(TeamBriefResult Result, Func<(string Text, TeamBriefTarget? Target)> Read)
    {
        /// <summary>The session that published the result; its proposals say what came of it.</summary>
        internal string? Run { get; init; }
        internal string? MilestoneState { get; init; }

        internal TeamBriefResult Resolve()
        {
            var (text, target) = Read();
            return Result with { Text = text, Target = target };
        }
    }

    /// <summary>What one request reads more than once: the members, the readable projects and their goals and keys.</summary>
    private sealed class TeamView
    {
        private readonly Dictionary<string, IReadOnlyList<GoalView>> _goals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (TeamBriefName Name, ProjectRecord Project)?> _names = new(StringComparer.Ordinal);
        private readonly ProjectRegistry _registry;
        private readonly TaskScannerService _scanner;
        private readonly GoalService _goalService;
        private readonly ProjectDocsService _docs;
        private IReadOnlyList<TeamMemberOccurrenceReceipt>? _receipts;

        internal TeamView(string workspaceId, DateTime now, IReadOnlyList<TeamMemberActivationV1> members, TeamStanding standing,
            IReadOnlyList<ProjectRecord> projects, Func<StudioDecisionRecord, bool> canRead, ProjectRegistry registry,
            TaskScannerService scanner, GoalService goalService, ProjectDocsService docs)
        {
            (WorkspaceId, Now, Members, Standing, Projects, CanRead) = (workspaceId, now, members, standing, projects, canRead);
            (_registry, _scanner, _goalService, _docs) = (registry, scanner, goalService, docs);
            Text = new(key => Find(key)?.Name);
        }

        internal string WorkspaceId { get; }
        internal DateTime Now { get; }
        internal IReadOnlyList<TeamMemberActivationV1> Members { get; }
        internal TeamStanding Standing { get; }
        /// <summary>The projects of the workspace this person may read.</summary>
        internal IReadOnlyList<ProjectRecord> Projects { get; }
        internal Func<StudioDecisionRecord, bool> CanRead { get; }
        internal TeamBriefText Text { get; }

        internal static string Name(TeamMemberActivationV1 member) => member.Name ?? member.DisplayName ?? member.Descriptor.Title;

        internal static bool Answers(TeamMemberActivationV1 member, string handle)
            => member.Handle == handle || member.PreviousHandles.Contains(handle, StringComparer.Ordinal);

        internal IReadOnlyList<TeamMemberOccurrenceReceipt> Receipts(TeamMemberSchedulingService scheduling)
            => _receipts ??= scheduling.Receipts(WorkspaceId);

        /// <summary>The goals of a project without drafts and rejected drafts.</summary>
        internal IReadOnlyList<GoalView> GoalList(ProjectRecord project)
        {
            if (_goals.TryGetValue(project.Id, out var known)) return known;
            return _goals[project.Id] = (_goalService.ListPublished(project.Id)?.Items ?? [])
                .Where(goal => !GoalService.IsProposalOnly(goal)).ToArray();
        }

        internal TeamBriefTarget? Target(string key)
            => Find(key) is { Name: { Title: { Length: > 0 } title, Kind: var kind }, Project: var project }
                ? new(kind, title, project.Id, key) : null;

        internal WorkbenchListItem? Document(string projectId, string key)
            => _docs.GetPublishedWikiWorkbenches(projectId)
                .FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

        private (TeamBriefName Name, ProjectRecord Project)? Find(string key)
        {
            if (_names.TryGetValue(key, out var known)) return known;
            var dash = key.IndexOf('-');
            if (dash <= 0 || dash == key.Length - 1 || _registry.FindByShortCode(key[..dash]) is not { } project)
                return _names[key] = null;
            var kind = key[dash + 1] switch
            {
                'G' => TeamBriefTargets.Goal,
                'W' => TeamBriefTargets.Document,
                _ => TeamBriefTargets.Card,
            };
            var title = Projects.All(readable => readable.Id != project.Id) ? null : kind switch
            {
                TeamBriefTargets.Goal => GoalList(project).FirstOrDefault(goal => goal.Key == key)?.Title,
                TeamBriefTargets.Document => Document(project.Id, key)?.Title,
                _ => _scanner.FindPublishedJob(key, project.StorageLocation)?.Title,
            };
            return _names[key] = (new(kind, title is null ? null
                : Operator.DecisionShortText.Cut(Operator.DecisionShortText.Plain(title), TeamBriefText.TitleLimit)), project);
        }
    }
}
