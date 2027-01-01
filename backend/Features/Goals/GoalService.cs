using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Docs;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;

namespace AgentStudio.Goals;

/// <summary>
/// Goal objects (AGT-4768): one JSON file per goal. Since AGT-4983 the files live in the
/// installation data repository at <c>workspaces/&lt;workspace&gt;/projects/&lt;project&gt;/goals/&lt;KEY&gt;.json</c>
/// and a goal's revision is its data-repository file version. Until a project's migration
/// commit exists, the legacy files in <c>docs/goals/</c> of the published Wiki snapshot fill
/// in keys the data repository does not hold. A read request starts no Git process
/// (AGT-3321). Every write holds the data gate, checks the revision the caller read, and
/// publishes one data commit under the acting person's name; nothing is written into the
/// project repository. Keys <c>AGT-G&lt;n&gt;</c> come from a per-project registry counter
/// whose floor is derived from the files, like document keys.
/// </summary>
public sealed partial class GoalService
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true, NewLine = "\n" };

    private readonly TaskScannerService _scanner;
    private readonly ProjectRegistry _registry;
    private readonly ProjectDocsService _docs;
    private readonly TeamMemberCatalogue _teamMembers;
    private readonly StudioProjectData _data;
    private readonly TimeProvider _clock;
    private readonly TeamMemberReportStore? _reports;
    private readonly TeamMemberActivationStore? _activations;
    private readonly TeamMemberGoalDecisionStore? _decisions;
    private readonly AgentStudio.DecisionRecords.StudioDecisionStore? _versions;
    private readonly ILogger<GoalService>? _logger;
    private readonly IGoalChronicle? _chronicle;
    private readonly DocumentStateService? _pages;

    internal GoalService(
        TaskScannerService scanner,
        ProjectRegistry registry,
        ProjectDocsService docs,
        TeamMemberCatalogue teamMembers,
        StudioProjectData data,
        TimeProvider? clock = null,
        TeamMemberReportStore? reports = null,
        TeamMemberActivationStore? activations = null,
        TeamMemberGoalDecisionStore? decisions = null,
        AgentStudio.DecisionRecords.StudioDecisionStore? versions = null,
        ILogger<GoalService>? logger = null,
        IGoalChronicle? chronicle = null,
        DocumentStateService? pages = null)
    {
        _pages = pages;
        _versions = versions;
        _scanner = scanner;
        _registry = registry;
        _docs = docs;
        _teamMembers = teamMembers;
        _data = data;
        _clock = clock ?? TimeProvider.System;
        _reports = reports;
        _activations = activations;
        _decisions = decisions;
        _logger = logger;
        _chronicle = chronicle;
    }

    /// <summary>
    /// The legacy repository-relative goal folder. Scope rules for team members still name
    /// it, and the migration reads it from project repositories.
    /// </summary>
    public const string Folder = WikiProducerTargets.GoalsFolder;

    // ---- Reads -------------------------------------------------------------

    public GoalList? List(string projectName) => List(projectName, includeReports: true);

    internal GoalList? ListForOrdering(string projectName) => List(projectName, includeReports: false);

    /// <summary>
    /// The goals beside the published Wiki catalogue. It never fills the catalogue and never starts Git;
    /// a goal has no documents, and a goal that still lies in the project repository is missing, until
    /// the warmup has published the project.
    /// </summary>
    internal GoalList? ListPublished(string projectName) =>
        ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry) is { } project
            ? ListFromSource(projectName, project, _docs.GetPublishedWikiSource(projectName)?.BaseDir, includeReports: true,
                catalogueItems: _docs.GetPublishedWikiWorkbenches(projectName))
            : null;

    private GoalList? List(string projectName, bool includeReports)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry);
        if (project == null) return null;
        return ListFromSource(projectName, project, _docs.GetWikiSource(projectName)?.BaseDir, includeReports);
    }

    internal GoalList ListForGraph(string projectName, string root, IReadOnlyList<WorkbenchListItem> documents) =>
        ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry) is { } project
            ? ListFromSource(projectName, project, root, includeReports: false, catalogueItems: documents)
            : new GoalList(projectName, Folder, 0, [], []);

    private GoalList ListFromSource(string projectName, ProjectRecord project, string? legacyRoot, bool includeReports,
        IReadOnlyList<WorkbenchListItem>? catalogueItems = null)
    {
        StudioProjectView view;
        List<LoadedGoal> goals;
        List<GoalFileError> invalid;
        try { view = _data.View(project); (goals, invalid) = ReadGoals(view, legacyRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Goals of {Project} could not be read from the Studio data repository.", project.Id);
            return new GoalList(projectName, Folder, 0, [],
                [new GoalFileError(StudioProjectDataPaths.GoalFolder(project.WorkspaceId, project.Id), ex.Message)]);
        }
        if (goals.Count == 0) return new GoalList(projectName, Folder, 0, [], invalid);
        var documents = catalogueItems == null ? Documents(projectName) : Documents(catalogueItems);
        var teamMembers = GoalTeamMembers(project);
        var recentReports = includeReports ? LatestReports(project) : null;
        var items = goals.Select(loaded =>
        {
            var goal = Project(loaded, documents, teamMembers, project, view.Snapshot);
            return includeReports ? WithReport(goal, loaded, recentReports?[(goal.Key, goal.OwnerInstanceId ?? goal.Owner)].FirstOrDefault()) : goal;
        }).OrderBy(SortKey).ToList();
        return new GoalList(projectName, Folder, items.Count, items, invalid);
    }

    internal bool ValidDecisionGoals(string projectName, IReadOnlyList<string>? keys)
    {
        if (keys is null || keys.Count == 0) return true;
        if (keys.Any(key => !GoalContracts.IsKey(key))) return false;
        var available = ListForOrdering(projectName)?.Items;
        return available is not null && keys.All(key => available.Any(goal => goal.Key == key));
    }

    public GoalView? Get(string projectName, string key) =>
        GoalContracts.IsKey(key) ? List(projectName)?.Items.FirstOrDefault(goal => goal.Key == key) : null;

    /// <summary>The registered project id a route name, id or short code resolves to; null for an unknown project.</summary>
    internal string? ProjectId(string projectName) =>
        ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry)?.Id;

    /// <summary>
    /// AGT-5281: the paused Outcomes of a project for the pickup paths, read from the
    /// published data snapshot so a board or status read starts no Git. A pause is a data
    /// repository write, so the legacy goal folder holds no paused Outcome.
    /// </summary>
    internal IReadOnlyList<PausedOutcome> PausedOutcomes(string projectName)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry);
        if (project == null) return [];
        return StudioProjectData.View(_data.Published(), project.WorkspaceId, project.Id).Goals.Values
            .Select(Loaded)
            .Where(loaded => Text(loaded.Goal["type"]) == GoalContracts.Outcome && Text(loaded.Goal["state"]) == "paused")
            .Select(loaded => new PausedOutcome(loaded.Key,
                (loaded.Goal["history"] as JsonArray ?? []).OfType<JsonObject>()
                    .LastOrDefault(entry => entry["field"] == null && Text(entry["to"]) == "paused") is { } pause
                    ? Text(pause["at"]) : null,
                Text(loaded.Goal["pausedUntil"])))
            .ToArray();
    }

    private ILookup<(string Key, string Owner), GoalReportView>? LatestReports(ProjectRecord? project)
    {
        if (project is null || _reports is null) return null;
        return _reports.List(project.WorkspaceId).Where(report => report.IsCompleted)
            .OrderByDescending(report => report.PublishedAtUtc)
            .SelectMany(report => report.GoalReports.Where(row => row.ProjectId == project.Id)
                .SelectMany(row => new[] { report.InstanceId, report.RoleId }.OfType<string>()
                    .Select(owner => (row.Key, Owner: owner, Report: new GoalReportView(report.PublishedAtUtc, row.State, row.Trend)))))
            .ToLookup(entry => (entry.Key, entry.Owner), entry => entry.Report);
    }

    private GoalView WithReport(GoalView goal, LoadedGoal loaded, GoalReportView? report)
    {
        if (goal.State is GoalContracts.Draft or GoalContracts.Rejected) return goal;
        var frequency = goal.Check?.Frequency.Trim().ToLowerInvariant();
        TimeSpan? interval = frequency switch
        {
            "hourly" => TimeSpan.FromHours(1),
            "daily" => TimeSpan.FromDays(1),
            "weekly" => TimeSpan.FromDays(7),
            "monthly" => TimeSpan.FromDays(30),
            null when _teamMembers.Find(goal.OwnerRoleId ?? goal.Owner) is { } owner =>
                TeamMemberDescriptorValidator.ReportPeriod(owner.Descriptor.Cadence),
            _ => ParseCheckInterval(frequency),
        };
        var baseline = report?.AtUtc ?? (DateTimeOffset.TryParse(Text(loaded.Goal["createdAt"]) ??
            goal.History.FirstOrDefault()?.At, out var created) ? created.UtcDateTime : (DateTime?)null);
        return goal with
        {
            LastReport = report,
            Stale = interval is { } elapsed && baseline is { } start &&
                _clock.GetUtcNow().UtcDateTime - start > elapsed,
        };
    }

    private static TimeSpan? ParseCheckInterval(string? frequency)
    {
        if (frequency?.StartsWith("p", StringComparison.Ordinal) != true) return null;
        try
        {
            var duration = System.Xml.XmlConvert.ToTimeSpan(frequency.ToUpperInvariant());
            return duration > TimeSpan.Zero ? duration : null;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return null; }
    }

    internal sealed record BreachIncident(int Ordinal, string Reason);

    // Keep the breach identity in the goal's append-only state history. Publication
    // retries can find the same incident even after an Owner has recovered it.
    internal BreachIncident? RecordBreach(string project, string key, int observedChanges,
        GoalThreshold observedThreshold, string actor, string reason)
    {
        if (!GoalContracts.IsKey(key) || GoalContracts.NormalizeActor(actor) != actor ||
            GoalContracts.LineError(reason, "reason", 500) is not null) return null;
        BreachIncident? incident = null;
        var result = WithFolder(project, StudioDataAuthor.Studio, context =>
        {
            var current = context.Load(key);
            if (current is null) return NotFound(key);
            var (goal, revision) = current.Value;
            if (Text(goal["type"]) != GoalContracts.Guardrail || IsProposalOnly(goal)) return NotFound(key);
            var changes = (goal["history"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(entry => entry["field"] is null).ToArray();
            if (observedChanges < 0 || observedChanges > changes.Length) return Stale(key);
            var currentState = Text(goal["state"]);
            if (observedChanges > 0 && Text(changes[observedChanges - 1]["to"]) == "breached")
                incident = new(observedChanges, Text(changes[observedChanges - 1]["reason"]) ?? reason);
            else if (observedChanges < changes.Length && Text(changes[observedChanges]["to"]) == "breached")
                incident = new(observedChanges + 1, Text(changes[observedChanges]["reason"]) ?? reason);
            if (incident is not null) return new GoalWriteResult(true, null, null, null);
            if (observedChanges != changes.Length || currentState == "breached" ||
                goal["threshold"] is not JsonObject threshold ||
                Text(threshold["status"]) != GoalContracts.ThresholdConfirmed ||
                Text(threshold["value"]) != observedThreshold.Value)
                return Stale(key);

            AppendHistory(goal, actor, reason.Trim(), currentState, "breached", field: null);
            var failure = Commit(context, $"Record breach of goal {key}", [(key, Ordered(goal, key, "breached", null))]);
            if (failure is not null)
                return GoalWriteResult.Failure("write-failed", failure.Error ?? "The breach could not be recorded.");
            incident = new(changes.Length + 1, reason.Trim());
            return new GoalWriteResult(true, null, null, null);
        });
        if (result.ErrorCode == "write-failed") throw new IOException(result.Error);
        if (incident is not null) _docs.InvalidateWikiContent(project);
        return incident;
    }

    /// <summary>Keys of the valid goals of a project, for the Dossier link write; null for an unknown project.</summary>
    public IReadOnlySet<string>? WritableKeys(string projectName)
    {
        if (ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry) is not { } project) return null;
        return ReadGoals(_data.View(project), _docs.GetWikiSource(projectName)?.BaseDir).Goals
            .Select(goal => goal.Key).ToHashSet(StringComparer.Ordinal);
    }

    // ---- Writes ------------------------------------------------------------

    public GoalWriteResult Create(string projectName, CreateGoalRequest body, StudioUser? user = null)
    {
        var type = body.Type?.Trim().ToLowerInvariant();
        if (!GoalContracts.IsType(type)) return Validation("type must be 'outcome' or 'guardrail'.");
        var actor = GoalContracts.NormalizeActor(body.Actor);
        if (actor == null) return Validation("actor is invalid.");
        var reason = string.IsNullOrWhiteSpace(body.Reason) ? "Created." : body.Reason.Trim();
        if (GoalContracts.LineError(reason, "reason", 500) is { } reasonError) return Validation(reasonError);
        var draft = new JsonObject { ["schemaVersion"] = GoalContracts.SchemaVersion, ["type"] = type };
        var error = (type == GoalContracts.Outcome
                ? ApplyOutcome(draft, body.Measure, body.TargetDate)
                : CreateGuardrailFields(draft, body.CheckWhat, body.CheckFrequency, body.Threshold,
                    body.Consequence, body.ReviewDate, body.Rank, body.HardLimit));
        if (error != null) return Validation(error);
        if (type == GoalContracts.Outcome && (body.Rank != null || body.HardLimit != null || body.CheckWhat != null
            || body.CheckFrequency != null || body.Threshold != null || body.Consequence != null || body.ReviewDate != null))
            return Validation("rank, hard limit, check, threshold, consequence and review date apply to Guardrails.");
        if (type == GoalContracts.Guardrail && (body.Measure != null || body.TargetDate != null))
            return Validation("measure and target date apply to Outcomes.");

        return WithFolder(projectName, Author(user), context =>
        {
            if (ApplyTeamFields(draft, body.HumanOwner, body.Team, body.TeamLeadRole, context, out var lead) is { } teamError)
                return Validation(teamError);
            if (ApplyCommon(draft, body.Title, lead ?? body.Owner, body.Contributors, creating: true, context.Project) is { } common)
                return Validation(common);
            if (type == GoalContracts.Guardrail && RankTaken(context, draft["rank"]!.GetValue<int>(), exceptKey: null) is { } holder)
                return GoalWriteResult.Failure("rank-taken", $"Rank {draft["rank"]} is held by {holder}.");
            var key = IssueKey(context);
            if (key == null) return GoalWriteResult.Failure("write-failed", "No free goal key could be issued.");
            var goal = Ordered(draft, key, GoalContracts.InitialState(type!), Now());
            AppendHistory(goal, actor, reason, from: null, to: GoalContracts.InitialState(type!), field: null);
            var result = Commit(context, $"Create goal {key}", [(key, goal)]);
            return result ?? Read(projectName, context, key);
        });
    }

    public GoalWriteResult Set(string projectName, string key, SetGoalFieldsRequest body, StudioUser? user = null) =>
        SetFromEditor(projectName, key, body, user);

    internal GoalWriteResult SetFromEditor(string projectName, string key, SetGoalFieldsRequest body, StudioUser? user, string? reason = null) =>
        Mutate(projectName, key, body.ExpectedRevision, $"Set fields of goal {key}", user, (context, goal) =>
        {
            var type = goal["type"]!.GetValue<string>();
            if (body is { Title: null, Owner: null, Contributors: null, Measure: null, TargetDate: null, Health: null,
                CheckWhat: null, CheckFrequency: null, Threshold: null, Consequence: null, ReviewDate: null,
                HumanOwner: null, Team: null, TeamLeadRole: null })
                return Refusal("validation", "Nothing to change.");
            if (ApplyTeamFields(goal, body.HumanOwner, body.Team, body.TeamLeadRole, context, out var lead) is { } teamError)
                return Refusal("validation", teamError);
            if (ApplyCommon(goal, body.Title, lead ?? body.Owner, body.Contributors, creating: false, context.Project) is { } common)
                return Refusal("validation", common);
            if (type == GoalContracts.Outcome)
            {
                if (body.CheckWhat != null || body.CheckFrequency != null || body.Threshold != null
                    || body.Consequence != null || body.ReviewDate != null)
                    return Refusal("validation", "check, threshold, consequence and review date apply to Guardrails.");
                // Owner decision E3 (21 December 2026): the Studio computes the state; a stored health stays readable.
                if (body.Health != null)
                    return Refusal("validation", "health is computed");
                return ApplyOutcome(goal, body.Measure, body.TargetDate) is { } outcome
                    ? Refusal("validation", outcome) : null;
            }
            if (body.Measure != null || body.TargetDate != null || body.Health != null)
                return Refusal("validation", "measure, target date and health apply to Outcomes.");
            return ApplyGuardrailFields(goal, body.CheckWhat, body.CheckFrequency, body.Threshold,
                body.Consequence, body.ReviewDate) is { } guardrail ? Refusal("validation", guardrail) : null;
        }, reason);

    public GoalWriteResult Move(string projectName, string key, MoveGoalRequest body, StudioUser? user = null)
    {
        var actor = GoalContracts.NormalizeActor(body.Actor);
        if (actor == null) return Validation("actor is invalid.");
        if (GoalContracts.LineError(body.Reason, "reason", 500) is { } reasonError) return Validation(reasonError);
        var to = body.To?.Trim().ToLowerInvariant() ?? "";
        return FollowPage(projectName, Mutate(projectName, key, body.ExpectedRevision, $"Move goal {key} to {to}", user, (context, goal) =>
        {
            var type = goal["type"]!.GetValue<string>();
            var from = goal["state"]!.GetValue<string>();
            if (!GoalContracts.IsState(type, to))
                return Refusal("validation", $"'{to}' is not a {type} state.");
            if ((to == "paused" || from == "paused" || type == GoalContracts.Outcome && GoalContracts.IsReturn(from, to))
                && user?.Role != StudioRoles.Owner)
                return Refusal("owner-required", "Owner role is required.");
            if (!GoalContracts.CanMove(type, from, to))
            {
                var next = GoalContracts.NextStates(type, from);
                return Refusal("invalid-transition", next.Count == 0
                    ? $"{key} is {from}; that state is final."
                    : $"{key} is {from}; it can move to {string.Join(" or ", next)}.");
            }
            if (GoalResponsiblePolicy.RefusesMove(type, to, Responsible(goal, GoalTeamMembers(context.Project), context.Project, context.Snapshot)))
                return Refusal("responsible-missing", $"No one is responsible for {key}. Choose a member, then start the goal.");
            if (body.PausedUntil is { } date)
            {
                if (to != "paused") return Refusal("validation", "pausedUntil is only allowed when pausing an Outcome.");
                var today = _clock.GetUtcNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (!GoalContracts.IsDate(date) || string.CompareOrdinal(date, today) <= 0)
                    return Refusal("validation", "pausedUntil must be a future date yyyy-MM-dd.");
            }
            goal["state"] = to;
            if (to == "paused" && body.PausedUntil != null) goal["pausedUntil"] = body.PausedUntil;
            else goal.Remove("pausedUntil");
            if (type == GoalContracts.Outcome)
            {
                if (to == "active") goal["health"] ??= "on-track";
                else goal.Remove("health");
            }
            AppendHistory(goal, actor, body.Reason!.Trim(), from, to, field: null);
            return null;
        }));
    }

    /// <summary>
    /// Continues an Achieved Outcome as a new Guardrail in state Defined. Both
    /// files land in one commit: the new Guardrail names the Outcome it
    /// continues, and the Outcome records the Guardrail that now holds it.
    /// </summary>
    public GoalWriteResult ContinueAsGuardrail(string projectName, string key, ContinueAsGuardrailRequest body,
        StudioUser? user = null)
    {
        var actor = GoalContracts.NormalizeActor(body.Actor);
        if (actor == null) return Validation("actor is invalid.");
        if (GoalContracts.LineError(body.Reason, "reason", 500) is { } reasonError) return Validation(reasonError);
        if (!GoalContracts.IsKey(key)) return NotFound(key);
        return WithFolder(projectName, Author(user), context =>
        {
            var current = context.Load(key);
            if (current == null) return NotFound(key);
            var (outcome, revision) = current.Value;
            if (body.ExpectedRevision != null && body.ExpectedRevision != revision) return Stale(key);
            if (outcome["type"]?.GetValue<string>() != GoalContracts.Outcome)
                return Validation($"{key} is a Guardrail; only an Outcome continues as a Guardrail.");
            if (outcome["state"]?.GetValue<string>() != "achieved")
                return GoalWriteResult.Failure("invalid-transition", $"{key} must be achieved before it continues as a Guardrail.");
            if (outcome["heldAs"] is JsonValue held)
                return GoalWriteResult.Failure("invalid-transition", $"{key} already continues as {held}.");

            var draft = new JsonObject { ["schemaVersion"] = GoalContracts.SchemaVersion, ["type"] = GoalContracts.Guardrail };
            var error = ApplyCommon(draft, body.Title ?? outcome["title"]?.GetValue<string>(),
                    outcome["owner"]?.GetValue<string>(), Strings(outcome["contributors"]).OfType<string>().ToList(), creating: true, context.Project)
                ?? CreateGuardrailFields(draft, body.CheckWhat, body.CheckFrequency, body.Threshold,
                    body.Consequence, body.ReviewDate, body.Rank, body.HardLimit);
            if (error != null) return Validation(error);
            if (RankTaken(context, draft["rank"]!.GetValue<int>(), exceptKey: null) is { } holder)
                return GoalWriteResult.Failure("rank-taken", $"Rank {draft["rank"]} is held by {holder}.");
            var newKey = IssueKey(context);
            if (newKey == null) return GoalWriteResult.Failure("write-failed", "No free goal key could be issued.");
            draft["continuesOutcome"] = key;
            var guardrail = Ordered(draft, newKey, "defined", Now());
            AppendHistory(guardrail, actor, body.Reason!.Trim(), from: null, to: "defined", field: null);
            outcome["heldAs"] = newKey;
            var updated = Ordered(outcome, key, outcome["state"]!.GetValue<string>(), null);
            AppendHistory(updated, actor, body.Reason!.Trim(), from: null, to: newKey, field: "heldAs");

            var failure = Commit(context, $"Continue goal {key} as {newKey}", [(key, updated), (newKey, guardrail)]);
            if (failure != null) return failure;
            var created = Read(projectName, context, newKey);
            return created with { Outcome = Read(projectName, context, key).Goal };
        });
    }

    /// <summary>
    /// The Owner's governance write: the fixed rank, the hard-limit marker, and
    /// the confirmation of a proposed threshold. Each change appends a history
    /// entry that names its field.
    /// </summary>
    public GoalWriteResult SetGovernance(string projectName, string key, SetGoalGovernanceRequest body, StudioUser? user = null)
    {
        var actor = GoalContracts.NormalizeActor(body.Actor);
        if (actor == null) return Validation("actor is invalid.");
        if (GoalContracts.LineError(body.Reason, "reason", 500) is { } reasonError) return Validation(reasonError);
        if (body is { Rank: null, HardLimit: null, ConfirmThreshold: null or false })
            return Validation("Nothing to change: give rank, hardLimit or confirmThreshold.");
        return Mutate(projectName, key, body.ExpectedRevision, $"Set governance of goal {key}", user, (context, goal) =>
        {
            if (goal["type"]?.GetValue<string>() != GoalContracts.Guardrail)
                return Refusal("validation", "rank, hard limit and threshold confirmation apply to Guardrails.");
            var reason = body.Reason!.Trim();
            var changed = false;
            if (body.Rank is { } rank)
            {
                if (rank is < 1 or > GoalContracts.MaxRank)
                    return Refusal("validation", $"rank must be between 1 and {GoalContracts.MaxRank}.");
                var before = goal["rank"]?.GetValue<int>();
                if (before != rank)
                {
                    if (RankTaken(context, rank, key) is { } holder)
                        return Refusal("rank-taken", $"Rank {rank} is held by {holder}.");
                    goal["rank"] = rank;
                    AppendHistory(goal, actor, reason, before?.ToString(), rank.ToString(), "rank");
                    changed = true;
                }
            }
            if (body.HardLimit is { } hardLimit && (goal["hardLimit"]?.GetValue<bool>() ?? false) != hardLimit)
            {
                AppendHistory(goal, actor, reason, (!hardLimit).ToString().ToLowerInvariant(),
                    hardLimit.ToString().ToLowerInvariant(), "hardLimit");
                goal["hardLimit"] = hardLimit;
                changed = true;
            }
            if (body.ConfirmThreshold == true)
            {
                if (goal["threshold"] is not JsonObject threshold)
                    return Refusal("validation", $"{key} has no threshold to confirm.");
                if (threshold["status"]?.GetValue<string>() != GoalContracts.ThresholdConfirmed)
                {
                    threshold["status"] = GoalContracts.ThresholdConfirmed;
                    AppendHistory(goal, actor, reason, GoalContracts.ThresholdProposed, GoalContracts.ThresholdConfirmed, "threshold");
                    changed = true;
                }
            }
            return changed ? null : Refusal("validation", "Nothing changed: the goal already has these values.");
        });
    }

    // ---- Write plumbing ----------------------------------------------------

    private sealed record Refused(string Code, string Message);

    private static Refused Refusal(string code, string message) => new(code, message);

    /// <summary>
    /// The goals of one project read under the data gate: the data repository files and,
    /// until the migration commit exists, the legacy files the data repository does not hold.
    /// </summary>
    private sealed class FolderContext(ProjectRecord project, StudioProjectData.Scope scope, StudioDataSnapshot snapshot,
        IReadOnlyDictionary<string, LoadedGoal> goals, IReadOnlySet<string> invalidKeys, StudioDataAuthor author)
    {
        public ProjectRecord? Project { get; } = project;
        public StudioProjectData.Scope Scope { get; } = scope;
        public StudioDataSnapshot Snapshot { get; } = snapshot;
        public IReadOnlyDictionary<string, LoadedGoal> Goals { get; } = goals;
        /// <summary>Keys of invalid legacy goal files; a new goal never takes one.</summary>
        public IReadOnlySet<string> InvalidKeys { get; } = invalidKeys;
        public StudioDataAuthor Author { get; } = author;

        public (JsonObject Goal, string Revision)? Load(string key) =>
            Goals.TryGetValue(key, out var loaded) ? ((JsonObject)loaded.Goal.DeepClone(), loaded.Revision) : null;
    }

    private static StudioDataAuthor Author(StudioUser? user) => user is null ? StudioDataAuthor.Studio : StudioDataAuthor.For(user);

    private GoalWriteResult WithFolder(string projectName, StudioDataAuthor author, Func<FolderContext, GoalWriteResult> action)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry);
        if (project == null)
            return GoalWriteResult.Failure("not-found", $"Project '{projectName}' was not found.");
        try
        {
            lock (_data.Data.Gate)
            {
                var scope = _data.ScopeOf(project);
                // A write first copies the legacy files, so no goal is written into the project repository.
                _data.Migrate(scope);
                var view = StudioProjectData.View(_data.Snapshot(), project.WorkspaceId, project.Id);
                var (goals, invalid) = ReadGoals(view, view.Migrated ? null : _docs.GetWikiSource(projectName)?.BaseDir);
                var invalidKeys = invalid.Select(file => System.IO.Path.GetFileNameWithoutExtension(file.Path))
                    .ToHashSet(StringComparer.Ordinal);
                return action(new FolderContext(project, scope, view.Snapshot,
                    goals.ToDictionary(goal => goal.Key, StringComparer.Ordinal), invalidKeys, author));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return GoalWriteResult.Failure("write-failed", $"The goals could not be read: {ex.Message}");
        }
    }

    private GoalWriteResult Mutate(string projectName, string key, string? expectedRevision, string commitMessage,
        StudioUser? user, Func<FolderContext, JsonObject, Refused?> apply, string? reason = null)
    {
        if (!GoalContracts.IsKey(key)) return NotFound(key);
        return WithFolder(projectName, Author(user), context =>
        {
            var current = context.Load(key);
            if (current == null) return NotFound(key);
            var (goal, revision) = current.Value;
            if (expectedRevision != null && expectedRevision != revision) return Stale(key);
            if (IsProposalOnly(goal))
                return GoalWriteResult.Failure("invalid-transition", "Use the Owner draft decision to review this goal.");
            if (apply(context, goal) is { } refused) return GoalWriteResult.Failure(refused.Code, refused.Message);
            if (reason is not null && user is not null)
                AppendHistory(goal, "human:" + user.Id, reason, null, goal["state"]!.GetValue<string>(), "fields");
            var ordered = Ordered(goal, key, goal["state"]!.GetValue<string>(), null);
            var failure = Commit(context, commitMessage, [(key, ordered)]);
            return failure ?? Read(projectName, context, key);
        });
    }

    /// <summary>
    /// Publishes the goal files in one data commit against the snapshot the context read.
    /// The data gate is held, so the files cannot change between that read and the commit.
    /// </summary>
    private GoalWriteResult? Commit(FolderContext context, string message, IReadOnlyList<(string Key, JsonObject Goal)> files)
    {
        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, goal) in files)
        {
            var before = context.Goals.GetValueOrDefault(key);
            changes[context.Scope.GoalPath(key)] = RepositoryTextLayout.Detect(before?.Text).Apply(goal.ToJsonString(IndentedJson));
        }
        string? commit;
        try { commit = _data.Data.Write(context.Snapshot.CommitSha, changes, context.Author, message); }
        catch (IOException ex)
        {
            return GoalWriteResult.Failure("write-failed", $"The goal could not be persisted: {ex.Message}");
        }
        var published = _data.Data.Published;
        foreach (var (key, goal) in files)
        {
            var path = context.Scope.GoalPath(key);
            if (published?.Versions.GetValueOrDefault(path) is { } version && commit is not null)
                RecordChange(context, key, goal, context.Goals.GetValueOrDefault(key), changes[path]!, version);
        }
        return null;
    }

    /// <summary>
    /// AGT-4976: a goal write is a watched change. The before and after file versions are
    /// kept with their file text, and the actor and reason are those of the history entry
    /// the write appended. A new goal is a creation, not a change.
    /// </summary>
    private void RecordChange(FolderContext context, string key, JsonObject goal, LoadedGoal? before, string after, string to)
    {
        if (_versions is null || before is null || context.Project?.Id is not { } project || before.Revision == to) return;
        try
        {
            var id = project + ":" + key;
            var entry = goal["history"] is JsonArray { Count: > 0 } history ? history[^1] as JsonObject : null;
            var actor = entry?["actor"]?.GetValue<string>() ?? GoalContracts.DefaultActor;
            var at = _clock.GetUtcNow().UtcDateTime;
            if (_versions.KeptVersion(AgentStudio.DecisionRecords.StudioVersionKinds.Goal, id, before.Revision) is null)
                _versions.KeepVersion(AgentStudio.DecisionRecords.StudioVersionKinds.Goal, id, before.Revision, at, before.Text);
            _versions.KeepVersion(AgentStudio.DecisionRecords.StudioVersionKinds.Goal, id, to, at, after,
                actor: new(AgentStudio.DecisionRecords.StudioChangeActorKinds.Of(actor), actor,
                    entry?["reason"]?.GetValue<string>())
                { Diff = AgentStudio.DecisionRecords.StudioChanges.Diff(before.Text, after) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            AgentStudio.Shared.SilentCatch.Warn(ex, "A goal change record could not be queued.");
        }
    }

    /// <summary>The goal as published by the write that just committed.</summary>
    private GoalWriteResult Read(string projectName, FolderContext context, string key)
    {
        var view = StudioProjectData.View(_data.Data.Published ?? context.Snapshot, context.Scope.WorkspaceId, context.Scope.ProjectId);
        var loaded = view.Goals.TryGetValue(key, out var file) ? Loaded(file) : context.Goals.GetValueOrDefault(key);
        if (loaded == null) return GoalWriteResult.Failure("write-failed", $"{key} could not be read back after the write.");
        var goal = Project(loaded, Documents(projectName), GoalTeamMembers(context.Project), context.Project, view.Snapshot);
        return new GoalWriteResult(true, null, null,
            WithReport(goal, loaded, LatestReports(context.Project)?[(key, goal.OwnerInstanceId ?? goal.Owner)].FirstOrDefault()));
    }

    private string? IssueKey(FolderContext context)
    {
        if (context.Project is not { } project || string.IsNullOrWhiteSpace(project.ShortCode)) return null;
        var highest = 0;
        var taken = context.Goals.Keys.Concat(context.InvalidKeys).ToHashSet(StringComparer.Ordinal);
        foreach (var key in taken)
            if (GoalContracts.TryKeyNumber(key, project.ShortCode, out var number))
                highest = Math.Max(highest, number);
        _registry.EnsureGoalKeyFloor(project.Id, highest + 1);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var key = $"{project.ShortCode}-G{_registry.IssueNextGoalKey(project.Id)}";
            if (!taken.Contains(key)) return key;
        }
        return null;
    }

    private static string? RankTaken(FolderContext context, int rank, string? exceptKey) =>
        context.Goals.Values.Where(loaded => loaded.Key != exceptKey).FirstOrDefault(loaded =>
            loaded.Goal["type"]?.GetValue<string>() == GoalContracts.Guardrail && loaded.Goal["rank"]?.GetValue<int>() == rank)?.Key;

    // ---- Field rules -------------------------------------------------------

    private string? ApplyCommon(JsonObject goal, string? title, string? owner, List<string>? contributors,
        bool creating, ProjectRecord? project)
    {
        if (title != null || creating)
        {
            if (GoalContracts.LineError(title, "title", 200) is { } error) return error;
            goal["title"] = title!.Trim();
        }
        var teamMembers = GoalTeamMembers(project);
        string? Canonical(string id) => ResolveTeamMember(id, teamMembers, project)?.Handle
            ?? (GoalContracts.IsTeamMemberId(id) && _teamMembers.Find(id) != null ? id : null);
        if (owner != null || creating)
        {
            var id = owner?.Trim() ?? "";
            if (Canonical(id) is not { } handle) return $"Owner '{id}' is unavailable for this project.";
            goal["owner"] = handle;
        }
        if (contributors != null || creating)
        {
            var ids = (contributors ?? []).Select(id => id?.Trim() ?? "").ToArray();
            if (ids.Length > GoalContracts.MaxContributors)
                return $"A goal has at most {GoalContracts.MaxContributors} contributors.";
            var handles = ids.Select(Canonical).ToArray();
            var missing = Array.IndexOf(handles, null);
            if (missing >= 0)
                return $"Contributor '{ids[missing]}' is unavailable for this project.";
            if (handles.Distinct(StringComparer.Ordinal).Count() != handles.Length) return "Contributors must be unique.";
            goal["contributors"] = new JsonArray(handles.Select(id => (JsonNode?)id).ToArray());
        }
        string Identity(string id) => Canonical(id) ?? id;
        var ownerId = Identity(Text(goal["owner"]) ?? "");
        return Strings(goal["contributors"]).OfType<string>().Select(Identity).Contains(ownerId)
            ? "The owner is not also a contributor; every goal has exactly one owner." : null;
    }

    internal IReadOnlyList<TeamMemberActivationV1> GoalTeamMembers(ProjectRecord? project) =>
        project is null || _activations is null ? [] : _activations.Instances(project.WorkspaceId)
            .Where(teamMember => teamMember.Place == new TeamMemberPlace(TeamMemberPlaces.Project, project.Id)
                || teamMember.Place == new TeamMemberPlace(TeamMemberPlaces.Workspace, project.WorkspaceId)
                    && TeamMemberGroundsPolicy.AllowsProject(teamMember, project.Id, project.DisplayName)).ToArray();

    internal static TeamMemberActivationV1? ResolveTeamMember(string reference,
        IReadOnlyList<TeamMemberActivationV1> teamMembers, ProjectRecord? project) =>
        GoalContracts.IsTeamMemberHandle(reference)
            ? teamMembers.FirstOrDefault(teamMember => teamMember.Handle == reference || teamMember.PreviousHandles.Contains(reference))
            : teamMembers.Where(teamMember => teamMember.RoleId == reference && teamMember.State != TeamMemberStates.Retired)
                .OrderByDescending(teamMember => teamMember.Place?.Id == project?.Id)
                .ThenBy(teamMember => teamMember.ActivatedAt).FirstOrDefault();

    private string? ApplyTeamFields(JsonObject goal, string? humanOwner, string? team, string? role, FolderContext context, out string? leadHandle)
    {
        leadHandle = null;
        foreach (var (field, value) in new[] { ("humanOwner", humanOwner), ("team", team), ("teamLeadRole", role) })
            if (value is not null) goal[field] = value.Trim();
        if (GoalContracts.OutcomeTeamError(goal) is { } error) return error;
        if (Text(goal["teamLeadRole"]) is not { } roleId) return null;
        var members = GoalTeamMembers(context.Project);
        var candidates = TeamLeadCandidates(goal, members, context.Project, context.Snapshot);
        if ((team is not null || role is not null) && candidates.Count == 0)
            return $"Role '{roleId}' is not a member of the named team.";
        leadHandle = ResolveTeamLead(roleId, candidates, context.Project)?.Handle;
        return null;
    }

    private IReadOnlyList<TeamMemberActivationV1> TeamLeadCandidates(JsonObject goal,
        IReadOnlyList<TeamMemberActivationV1> members, ProjectRecord? project, StudioDataSnapshot snapshot)
    {
        if (project is null || Text(goal["teamLeadRole"]) is not { } role || _teamMembers.Find(role) is null)
            return [];
        var scope = Text(goal["team"]) switch
        {
            "workspace" => new TeamScope(project.WorkspaceId),
            "project" => new TeamScope(project.WorkspaceId, project.Id),
            _ => null,
        };
        if (scope is null || !snapshot.Files.TryGetValue(scope.Path, out var content)) return [];
        var team = TeamDefinition.Parse(content);
        var place = scope.ProjectId is { } projectId
            ? new TeamMemberPlace(TeamMemberPlaces.Project, projectId)
            : new TeamMemberPlace(TeamMemberPlaces.Workspace, scope.WorkspaceId);
        return members.Where(member => member.RoleId == role && member.Place == place
            && member.InstanceId is { } id && team.Members.Contains(id)).ToArray();
    }

    private static TeamMemberActivationV1? ResolveTeamLead(string role,
        IReadOnlyList<TeamMemberActivationV1> candidates, ProjectRecord? project) =>
        ResolveTeamMember(role, candidates.Where(member => member.State != TeamMemberStates.Inactive).ToArray(), project);

    /// <summary>Collects who could answer for a goal; a member that left the team does not count.</summary>
    private GoalResponsible Responsible(JsonObject goal, IReadOnlyList<TeamMemberActivationV1> teamMembers,
        ProjectRecord? project, StudioDataSnapshot snapshot)
    {
        var owner = Text(goal["owner"])!;
        var role = Text(goal["teamLeadRole"]);
        var present = teamMembers.Where(member => member.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired)).ToArray();
        return GoalResponsiblePolicy.Decide(new(
            role is null ? null : ResolveTeamLead(role, TeamLeadCandidates(goal, present, project, snapshot), project),
            ResolveTeamMember(owner, present, project))
        {
            HeldByOwner = owner == OwnerReference,
            LeadRole = role,
            OwnerRole = ResolveTeamMember(owner, teamMembers, project)?.RoleId ?? (GoalContracts.IsTeamMemberId(owner) ? owner : null),
        });
    }

    /// <summary>Goal-specific authority, evaluated against current team membership and instance identity.</summary>
    public bool HoldsPursue(string goalKey, string memberHandle)
    {
        if (!GoalContracts.IsKey(goalKey) || !GoalContracts.IsTeamMemberHandle(memberHandle)) return false;
        var projects = _registry.List().Where(project => GoalContracts.TryKeyNumber(goalKey, project.ShortCode, out _)).ToArray();
        return projects.Length == 1 && Get(projects[0].Id, goalKey)?.TeamLeadInstance == memberHandle;
    }

    private static string? ApplyOutcome(JsonObject goal, string? measure, string? targetDate)
    {
        if (measure != null)
        {
            if (measure.Trim().Length == 0) goal.Remove("measure");
            else if (GoalContracts.LineError(measure, "measure", 500) is { } error) return error;
            else goal["measure"] = measure.Trim();
        }
        if (targetDate != null)
        {
            if (targetDate.Trim().Length == 0) goal.Remove("targetDate");
            else if (!GoalContracts.IsDate(targetDate.Trim())) return "targetDate must be a date yyyy-MM-dd.";
            else goal["targetDate"] = targetDate.Trim();
        }
        return null;
    }

    private static string? CreateGuardrailFields(JsonObject goal, string? checkWhat, string? checkFrequency,
        string? threshold, string? consequence, string? reviewDate, int? rank, bool? hardLimit)
    {
        if (rank is not { } value || value < 1 || value > GoalContracts.MaxRank)
            return $"rank is required and must be between 1 and {GoalContracts.MaxRank}.";
        foreach (var (field, text) in new[] { ("check", checkWhat), ("frequency", checkFrequency),
                     ("threshold", threshold), ("consequence", consequence) })
            if (GoalContracts.LineError(text, field, 500) is { } error) return error;
        goal["rank"] = value;
        goal["hardLimit"] = hardLimit ?? false;
        return ApplyGuardrailFields(goal, checkWhat, checkFrequency, threshold, consequence, reviewDate);
    }

    private static string? ApplyGuardrailFields(JsonObject goal, string? checkWhat, string? checkFrequency,
        string? threshold, string? consequence, string? reviewDate)
    {
        if (checkWhat != null || checkFrequency != null)
        {
            var check = goal["check"] as JsonObject ?? new JsonObject();
            if (checkWhat != null)
            {
                if (GoalContracts.LineError(checkWhat, "check", 500) is { } error) return error;
                check["what"] = checkWhat.Trim();
            }
            if (checkFrequency != null)
            {
                if (GoalContracts.LineError(checkFrequency, "frequency", 100) is { } error) return error;
                check["frequency"] = checkFrequency.Trim();
            }
            if (check["what"] == null || check["frequency"] == null) return "check needs both what and frequency.";
            goal["check"] = check.DeepClone();
        }
        if (threshold != null)
        {
            if (GoalContracts.LineError(threshold, "threshold", 500) is { } error) return error;
            // A changed threshold is a proposal again until the Owner confirms it.
            if ((goal["threshold"] as JsonObject)?["value"]?.GetValue<string>() != threshold.Trim())
                goal["threshold"] = new JsonObject { ["value"] = threshold.Trim(), ["status"] = GoalContracts.ThresholdProposed };
        }
        if (consequence != null)
        {
            if (GoalContracts.LineError(consequence, "consequence", 500) is { } error) return error;
            goal["consequence"] = consequence.Trim();
        }
        if (reviewDate != null)
        {
            if (reviewDate.Trim().Length == 0) goal.Remove("reviewDate");
            else if (!GoalContracts.IsDate(reviewDate.Trim())) return "reviewDate must be a date yyyy-MM-dd.";
            else goal["reviewDate"] = reviewDate.Trim();
        }
        return null;
    }

    private void AppendHistory(JsonObject goal, string actor, string reason, string? from, string to, string? field)
    {
        if (goal["history"] is not JsonArray history)
        {
            history = [];
            goal["history"] = history;
        }
        var entry = new JsonObject { ["at"] = Now(), ["actor"] = actor, ["reason"] = reason, ["from"] = from, ["to"] = to };
        if (field != null) entry["field"] = field;
        history.Add(entry);
    }

    /// <summary>Rewrites a goal in the documented key order; unknown keys a later schema adds stay behind them.</summary>
    private static JsonObject Ordered(JsonObject source, string key, string state, string? createdAt)
    {
        string[] order = ["schemaVersion", "key", "type", "title", "state", "owner", "contributors", "humanOwner", "team", "teamLeadRole",
            "measure", "targetDate", "health", "pausedUntil", "heldAs", "milestones",
            "rank", "hardLimit", "check", "threshold", "consequence", "reviewDate", "continuesOutcome",
            "createdAt", "history"];
        var copy = (JsonObject)source.DeepClone();
        copy["key"] = key;
        copy["state"] = state;
        if (createdAt != null) copy["createdAt"] = createdAt;
        var result = new JsonObject();
        foreach (var name in order)
            if (copy[name] is { } value) result[name] = value.DeepClone();
        foreach (var (name, value) in copy)
            if (!order.Contains(name)) result[name] = value?.DeepClone();
        return result;
    }

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",
        System.Globalization.CultureInfo.InvariantCulture);

    // ---- Projection --------------------------------------------------------

    private sealed record LoadedGoal(string Key, JsonObject Goal, string RelPath, string Revision, string Text);

    private static LoadedGoal Loaded(StudioProjectFile file) =>
        new(file.Name, (JsonObject)JsonNode.Parse(file.Content)!, file.Path, file.Version, file.Content);

    /// <summary>
    /// The goals of a project view: data repository files with their file versions and,
    /// before the migration commit, the legacy files of <paramref name="legacyRoot"/> for
    /// keys the data repository does not hold.
    /// </summary>
    private static (List<LoadedGoal> Goals, List<GoalFileError> Invalid) ReadGoals(StudioProjectView view, string? legacyRoot)
    {
        // The data validator accepted every published file against the goal schema.
        var goals = view.Goals.Values.Select(Loaded).ToList();
        var invalid = new List<GoalFileError>();
        if (!view.Migrated && legacyRoot is not null)
        {
            var (legacy, legacyInvalid) = ReadFolder(legacyRoot);
            goals.AddRange(legacy.Where(goal => !view.Goals.ContainsKey(goal.Key)));
            invalid.AddRange(legacyInvalid);
        }
        goals.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        return (goals, invalid);
    }

    private static (List<LoadedGoal> Goals, List<GoalFileError> Invalid) ReadFolder(string root)
    {
        var goals = new List<LoadedGoal>();
        var invalid = new List<GoalFileError>();
        var directory = System.IO.Path.Combine(root, Folder.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (!System.IO.Directory.Exists(directory)
            || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return (goals, invalid);
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            var key = System.IO.Path.GetFileNameWithoutExtension(file);
            var rel = RelPath(key);
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("A goal file must not be a link.");
                var text = File.ReadAllText(file);
                if (JsonNode.Parse(text) is not JsonObject goal) throw new InvalidDataException("A goal file holds one JSON object.");
                GoalContracts.Validate(goal, key);
                goals.Add(new LoadedGoal(key, goal, rel, FingerprintOf(text), text));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or InvalidOperationException or FormatException)
            {
                invalid.Add(new GoalFileError(System.IO.Path.GetRelativePath(root, file).Replace('\\', '/'), ex.Message));
            }
        }
        return (goals, invalid);
    }

    private GoalView Project(LoadedGoal loaded, GoalDocuments documents,
        IReadOnlyList<TeamMemberActivationV1> teamMembers, ProjectRecord? project, StudioDataSnapshot snapshot)
    {
        var goal = loaded.Goal;
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var milestones = (goal["milestones"] as JsonArray ?? []).Select(item => ProjectMilestone(item!.AsObject(), today));
        var history = (goal["history"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(entry => new GoalHistoryEntry(
                Text(entry["at"]) ?? "", Text(entry["actor"]) ?? "", Text(entry["reason"]) ?? "",
                Text(entry["from"]), Text(entry["to"]) ?? "") { Field = Text(entry["field"]) })
            .ToArray();
        var check = goal["check"] as JsonObject;
        var threshold = goal["threshold"] as JsonObject;
        var owner = Text(goal["owner"])!;
        var lead = Text(goal["teamLeadRole"]) is { } role
            ? ResolveTeamLead(role, TeamLeadCandidates(goal, teamMembers, project, snapshot), project) : null;
        var resolvedOwner = lead ?? ResolveTeamMember(owner, teamMembers, project);
        var contributors = Strings(goal["contributors"]).OfType<string>().ToArray();
        var resolvedContributors = contributors.Select(id => ResolveTeamMember(id, teamMembers, project)).ToArray();
        var type = goal["type"]!.GetValue<string>();
        var state = goal["state"]!.GetValue<string>();
        return new GoalView
        {
            Key = loaded.Key,
            Type = type,
            Title = goal["title"]!.GetValue<string>(),
            State = state,
            Owner = resolvedOwner?.Handle ?? owner,
            OwnerName = resolvedOwner?.DisplayName ?? (owner == OwnerReference ? "Owner" : null),
            Responsible = Responsible(goal, teamMembers, project, snapshot),
            OwnerInstanceId = resolvedOwner?.InstanceId,
            OwnerRoleId = resolvedOwner?.RoleId,
            Contributors = contributors.Select((id, i) => resolvedContributors[i]?.Handle ?? id).ToArray(),
            ContributorNames = contributors.Select((id, i) => resolvedContributors[i]?.DisplayName ?? id).ToArray(),
            HumanOwner = Text(goal["humanOwner"]),
            Team = Text(goal["team"]),
            TeamLeadRole = Text(goal["teamLeadRole"]),
            TeamLeadInstance = lead?.Handle,
            Mode = Text(goal["mode"]) ?? "shadow",
            ShadowSince = Text(goal["shadowSince"]),
            Measure = Text(goal["measure"]),
            TargetDate = Text(goal["targetDate"]),
            Health = Text(goal["health"]),
            PausedUntil = Text(goal["pausedUntil"]),
            ArchivedAt = GoalContracts.IsArchived(type, state)
                ? history.LastOrDefault(entry => entry.Field == null && entry.To == state)?.At : null,
            HeldAs = Text(goal["heldAs"]),
            Check = check == null ? null : new GoalCheck(Text(check["what"]) ?? "", Text(check["frequency"]) ?? ""),
            Threshold = threshold == null ? null
                : new GoalThreshold(Text(threshold["value"]) ?? "", Text(threshold["status"]) ?? GoalContracts.ThresholdProposed),
            Consequence = Text(goal["consequence"]),
            ReviewDate = Text(goal["reviewDate"]),
            Rank = goal["rank"]?.GetValue<int>(),
            HardLimit = goal["hardLimit"]?.GetValue<bool>() ?? false,
            ContinuesOutcome = Text(goal["continuesOutcome"]),
            Limits = goal["limits"] is JsonObject limits
                ? new GoalLimits(Strings(limits["ownerOnly"]).OfType<string>().ToArray(),
                    Strings(limits["forbidden"]).OfType<string>().ToArray())
                : null,
            Milestones = milestones.OrderBy(milestone => milestone.Due, StringComparer.Ordinal)
                .ToArray(),
            History = history,
            LastStateChange = history.LastOrDefault(entry => entry.Field == null),
            Documents = documents.Links.TryGetValue(loaded.Key, out var links) ? [.. links] : [],
            Page = GoalDocumentPolicy.PageOf(loaded.Key, documents.Items) is { } page
                ? new GoalPageLink(page.Id, page.Title, page.EntryPath) : null,
            Path = loaded.RelPath,
            Revision = loaded.Revision,
        };
    }

    private static GoalMilestone ProjectMilestone(JsonObject milestone, DateOnly today)
    {
        var criteria = milestone["criteria"]!.AsArray().Select(entry => new GoalMilestoneCriterion(
            Text(entry!["id"])!, Text(entry["text"])!, entry["done"]!.GetValue<bool>(),
            Text(entry["evidenceRef"]), Text(entry["checkedBy"]), Text(entry["checkedAt"]))).ToArray();
        var moves = milestone["moves"]!.AsArray().Select(entry => new GoalMilestoneMove(
            Text(entry!["at"])!, Text(entry["actor"])!, Text(entry["fromDue"])!,
            Text(entry["toDue"])!, Text(entry["reason"])!)).ToArray();
        var result = new GoalMilestone(Text(milestone["id"])!, Text(milestone["title"])!, Text(milestone["due"])!,
            criteria, Text(milestone["state"])!, moves, Text(milestone["reachedAt"]),
            Text(milestone["reachedBy"]), Text(milestone["chronicleMilestoneId"]));
        return result with { DisplayState = result.DisplayStateOn(today) };
    }

    /// <summary>Guardrails first by rank, then Outcomes by key number.</summary>
    private static (int, int, int) SortKey(GoalView goal) => goal.Type == GoalContracts.Guardrail
        ? (0, goal.Rank ?? int.MaxValue, GoalContracts.KeyNumber(goal.Key))
        : (1, 0, GoalContracts.KeyNumber(goal.Key));

    /// <summary>The project's Dossiers, and their links by the goal keys their <c>goals</c> field names.</summary>
    private sealed record GoalDocuments(IReadOnlyList<WorkbenchListItem> Items,
        IReadOnlyDictionary<string, List<GoalDocumentLink>> Links);

    private GoalDocuments Documents(string projectName) =>
        Documents(_docs.GetWikiWorkbenchCatalogue(projectName, includeHistory: true)?.Items ?? []);

    private static GoalDocuments Documents(IReadOnlyList<WorkbenchListItem> items)
    {
        var result = new Dictionary<string, List<GoalDocumentLink>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!item.Valid) continue;
            foreach (var key in item.Goals)
            {
                if (!result.TryGetValue(key, out var links)) result[key] = links = [];
                links.Add(new GoalDocumentLink(item.Id, item.Key, item.Title, item.Status, item.EntryPath));
            }
        }
        return new(items, result);
    }

    private static string RelPath(string key) => $"{Folder}/{key}.json";

    private static IEnumerable<string?> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null) : [];

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string FingerprintOf(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static GoalWriteResult Validation(string error) => GoalWriteResult.Failure("validation", error);

    private static GoalWriteResult NotFound(string key) => GoalWriteResult.Failure("not-found", $"Goal {key} was not found.");

    private static GoalWriteResult Stale(string key) =>
        GoalWriteResult.Failure("stale-revision", $"{key} changed since it was read; read it again and repeat the change.");
}
