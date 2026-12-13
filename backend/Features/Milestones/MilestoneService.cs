using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Milestones;

/// <summary>Outcome of a milestone request; <see cref="Error"/> names a refusal the endpoint maps to a status.</summary>
public sealed record MilestoneResult(Milestone? Milestone, string? Error = null, string? Message = null, int Status = 200)
{
    internal static MilestoneResult Refuse(int status, string error, string message) => new(null, error, message, status);
}

/// <summary>
/// Proposes, confirms and rejects milestones of a project (AGT-5024). The code
/// and UI comparison with the previous confirmed milestone are computed once,
/// when the milestone is proposed; confirm and reject keep them unchanged and
/// write their decision through the decision record store.
/// </summary>
public sealed class MilestoneService(
    MilestoneStore store,
    StudioDecisionStore decisions,
    GitService git,
    TaskScannerService scanner,
    ScreenshotIndexService screenshots,
    TimeProvider clock,
    ILogger<MilestoneService> logger)
{
    internal const int NameLimit = 200;
    internal const int SourceRefLimit = 300;
    internal const int StoryLimit = 8000;
    internal const int ActorLimit = 200;
    internal const int ReasonLimit = 1600;
    private const int ProposeAttempts = 3;

    /// <summary>The project's canonical name, or null when no project has this name.</summary>
    public string? ResolveProject(string projectName) => scanner.GetWatchPaths()
        .FirstOrDefault(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))?.Name;

    public IReadOnlyList<Milestone>? List(string projectName) =>
        ResolveProject(projectName) is { } project ? store.List(project) : null;

    public MilestoneResult Propose(string projectName, MilestoneProposal? body)
    {
        if (ResolveProject(projectName) is not { } project)
            return MilestoneResult.Refuse(404, "project-not-found", $"Project '{projectName}' does not exist.");
        if (!store.Available)
            return MilestoneResult.Refuse(503, "milestones-unavailable", "Milestones need the installation task repository.");
        if (Validate(body) is { } invalid) return invalid;

        var name = Line(body!.Name)!;
        var kind = body.SourceKind!.Trim();
        var sourceRef = Line(body.SourceRef)!;
        var proposedBy = Line(body.ProposedBy)!;
        var story = string.IsNullOrWhiteSpace(body.Story) ? null : body.Story.Trim().ReplaceLineEndings("\n");

        if (git.ResolveRepoRootForProject(project) is not { } repo)
            return MilestoneResult.Refuse(409, "project-repository-unavailable",
                $"Project '{project}' has no repository to read the commit from.");
        if (git.ResolveCommitId(repo, body.Commit!.Trim()) is not { } commit)
            return MilestoneResult.Refuse(400, "unknown-commit",
                $"Commit '{body.Commit.Trim()}' is not a commit of the project repository.");

        for (var attempt = 1; attempt <= ProposeAttempts; attempt++)
        {
            var known = store.List(project);
            if (Duplicate(known, kind, sourceRef) is { } duplicate) return Exists(duplicate);
            var previous = PreviousConfirmed(known);
            var createdAt = clock.GetUtcNow().UtcDateTime;
            var draft = new Milestone("", project, name, kind, sourceRef, commit, story, proposedBy,
                MilestoneStates.Proposed, null, createdAt, null,
                CodeChange(repo, previous, commit), UiChange(project, previous, createdAt))
            {
                PreviousMilestoneId = previous?.Id,
            };

            Milestone? existing = null;
            var stored = store.Add(project, (id, current) =>
            {
                existing = Duplicate(current, kind, sourceRef);
                // A confirmation in between moves the comparison base: compare again.
                return existing is null && PreviousConfirmed(current)?.Id == previous?.Id ? draft with { Id = id } : null;
            });
            if (stored is not null)
            {
                logger.LogInformation(
                    "milestone-proposed project={Project} id={Id} source={SourceKind}:{SourceRef} commit={Commit} previous={Previous} areas={Areas} views={Views}",
                    project, stored.Id, kind, sourceRef, commit, previous?.Id, stored.CodeChange.Areas.Count, stored.UiChange.Count);
                return new MilestoneResult(stored, Status: 201);
            }
            if (existing is not null) return Exists(existing);
        }
        return MilestoneResult.Refuse(409, "milestone-base-changed",
            "Milestones were confirmed while this one was compared. Propose it again.");

        static MilestoneResult Exists(Milestone duplicate) => MilestoneResult.Refuse(409, "milestone-exists",
            $"Milestone {duplicate.Id} already stands for this {duplicate.SourceKind} and is {duplicate.State}.");
    }

    public MilestoneResult Confirm(HttpContext context, string projectName, string id, MilestoneDecisionRequest? body)
        => Decide(context, projectName, id, body, MilestoneStates.Confirmed);

    public MilestoneResult Reject(HttpContext context, string projectName, string id, MilestoneDecisionRequest? body)
        => Decide(context, projectName, id, body, MilestoneStates.Rejected);

    private MilestoneResult Decide(HttpContext context, string projectName, string id, MilestoneDecisionRequest? body,
        string outcome)
    {
        if (ResolveProject(projectName) is not { } project)
            return MilestoneResult.Refuse(404, "project-not-found", $"Project '{projectName}' does not exist.");
        var reason = body?.Reason?.Trim().ReplaceLineEndings("\n");
        if (string.IsNullOrEmpty(reason) || reason.Length > ReasonLimit || reason.Contains('\0'))
            return MilestoneResult.Refuse(400, "invalid-milestone-decision",
                $"Write a reason of up to {ReasonLimit:N0} characters.");
        var decidedBy = body?.DecidedBy is { } named ? Line(named) : TaskCrudEndpoints.OperatorActor(context);
        if (string.IsNullOrEmpty(decidedBy) || decidedBy.Length > ActorLimit)
            return MilestoneResult.Refuse(400, "invalid-milestone-decision",
                $"Name who decides in up to {ActorLimit} characters on one line.");
        if (store.Read(project, id) is not { } current)
            return MilestoneResult.Refuse(404, "milestone-not-found", $"Milestone '{id}' does not exist in project '{project}'.");
        if (current.State != MilestoneStates.Proposed)
            return Decided(current);

        var choice = outcome == MilestoneStates.Confirmed ? "confirm" : "reject";
        Milestone? decided;
        try
        {
            decided = store.Decide(project, current.Id, proposed => Record(proposed, choice, outcome, reason, decidedBy, project));
        }
        catch (MilestoneDecisionConflict conflict)
        {
            return MilestoneResult.Refuse(409, "milestone-decision-conflict",
                $"Decision record {conflict.DecisionRecordKey} of milestone {current.Id} holds the other outcome. Repeat the request with that outcome.");
        }
        if (decided is null)
            return store.Read(project, id) is { } now ? Decided(now)
                : MilestoneResult.Refuse(404, "milestone-not-found", $"Milestone '{id}' does not exist in project '{project}'.");
        logger.LogInformation("milestone-decided project={Project} id={Id} state={State} decision={Decision} by={Actor}",
            project, decided.Id, decided.State, decided.DecisionRecordKey, decidedBy);
        return new MilestoneResult(decided);

        static MilestoneResult Decided(Milestone milestone) => MilestoneResult.Refuse(409, "milestone-decided",
            $"Milestone {milestone.Id} is already {milestone.State}.");
    }

    /// <summary>
    /// Writes the decision record of a proposed milestone and returns the
    /// decided milestone. Runs inside the milestone's write lock, so the
    /// milestone row commits only after the record exists.
    /// </summary>
    private Milestone Record(Milestone proposed, string choice, string outcome, string reason, string decidedBy, string project)
    {
        var at = clock.GetUtcNow().UtcDateTime;
        var step = StudioDecisionWriter.Step("milestone-" + choice, at, choice, reason, decidedBy,
            StudioDecisionDecider.ActorKind(decidedBy));
        // One decision record per milestone. A retry after the record was
        // written but the milestone was not finds the same record.
        var key = decisions.WriteChoice(StudioDecisionWriter.Source("milestone", decisions.ProjectKey(project), proposed.Id),
            project, Question(proposed), cardKey: null, step, options: Options)
            ?? throw new InvalidOperationException("The decision record could not be written.");
        if (decisions.Read(key)?.Choice != choice)
            throw new MilestoneDecisionConflict(key);
        return proposed with
        {
            State = outcome,
            DecisionRecordKey = key,
            DecidedAt = at,
            DecidedBy = decidedBy,
            DecisionReason = reason,
        };
    }

    private static readonly IReadOnlyList<StudioDecisionOption> Options =
    [
        new("confirm", "Confirm the milestone"),
        new("reject", "Reject the milestone"),
    ];

    private static string Question(Milestone milestone) =>
        $"Milestone {milestone.Id} \"{milestone.Name}\" from {milestone.SourceKind} {milestone.SourceRef} at commit {milestone.Commit[..Math.Min(12, milestone.Commit.Length)]}";

    /// <summary>The latest confirmed milestone, by proposal order; both comparisons start from it.</summary>
    internal static Milestone? PreviousConfirmed(IReadOnlyList<Milestone> milestones) => milestones
        .Where(milestone => milestone.State == MilestoneStates.Confirmed)
        .MaxBy(milestone => Number(milestone.Id));

    private static Milestone? Duplicate(IReadOnlyList<Milestone> milestones, string kind, string sourceRef) =>
        milestones.FirstOrDefault(milestone => milestone.State != MilestoneStates.Rejected
            && milestone.SourceKind == kind
            && string.Equals(milestone.SourceRef, sourceRef, StringComparison.OrdinalIgnoreCase));

    private static long Number(string id) => long.TryParse(id.AsSpan(id.IndexOf('-') + 1),
        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;

    private MilestoneCodeChange CodeChange(string repo, Milestone? previous, string commit)
    {
        if (previous is null)
            return new(MilestoneCodeChangeStates.FirstMilestone, null, null,
                "This is the first milestone of the project; there is no confirmed milestone to compare with.", []);
        if (git.LineChangesBetween(repo, previous.Commit, commit) is not { } files)
            return new(MilestoneCodeChangeStates.Unavailable, previous.Id, previous.Commit,
                $"Git could not compare commit {previous.Commit} of milestone {previous.Id} with {commit}.", []);
        return new(MilestoneCodeChangeStates.Compared, previous.Id, previous.Commit, null,
            MilestoneComparison.GroupByArea(files));
    }

    private IReadOnlyList<MilestoneViewChange> UiChange(string project, Milestone? previous, DateTime until)
    {
        var watch = scanner.GetWatchPaths().FirstOrDefault(entry => entry.Name == project);
        if (watch is null) return [];
        var shots = new List<MilestoneComparison.CardScreenshot>();
        foreach (var task in scanner.ScanAutomationJobsWithArchive(watch.Path))
        {
            try
            {
                var key = string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
                shots.AddRange(screenshots.ListJobScreenshots(task.Id, task.WatchPath)
                    .Select(shot => new MilestoneComparison.CardScreenshot(key, shot)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "milestone-screenshots-read-failed project={Project} task={TaskId}", project, task.Id);
            }
        }
        return MilestoneComparison.SelectViews(shots, previous?.CreatedAt, until);
    }

    private static MilestoneResult? Validate(MilestoneProposal? body)
    {
        if (body is null) return Invalid("Send a name, sourceKind, sourceRef, commit and proposedBy.");
        if (Line(body.Name) is not { Length: > 0 and <= NameLimit })
            return Invalid($"Name the milestone in up to {NameLimit} characters on one line.");
        if (body.SourceKind?.Trim() is not (MilestoneSourceKinds.Release or MilestoneSourceKinds.Concept or MilestoneSourceKinds.Goal))
            return Invalid("sourceKind is release, concept or goal.");
        if (Line(body.SourceRef) is not { Length: > 0 and <= SourceRefLimit })
            return Invalid($"Name the release, concept or goal in sourceRef, up to {SourceRefLimit} characters on one line.");
        if (string.IsNullOrWhiteSpace(body.Commit))
            return Invalid("Name the commit of the milestone.");
        if (body.Story is { Length: > StoryLimit } || body.Story?.Contains('\0') == true)
            return Invalid($"The story holds up to {StoryLimit:N0} characters.");
        if (Line(body.ProposedBy) is not { Length: > 0 and <= ActorLimit })
            return Invalid($"Name who proposes the milestone in up to {ActorLimit} characters on one line.");
        return null;

        static MilestoneResult Invalid(string message) => MilestoneResult.Refuse(400, "invalid-milestone", message);
    }

    /// <summary>A trimmed one-line value; null when it is missing or spans lines or holds control characters.</summary>
    private static string? Line(string? value) =>
        value?.Trim() is { } trimmed && !trimmed.Any(char.IsControl) ? trimmed : null;
}

/// <summary>The milestone's decision record already holds the other outcome.</summary>
public sealed class MilestoneDecisionConflict(string decisionRecordKey)
    : InvalidOperationException($"Decision record {decisionRecordKey} already holds the other outcome for this milestone.")
{
    public string DecisionRecordKey { get; } = decisionRecordKey;
}
