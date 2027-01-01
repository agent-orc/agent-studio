using System.Security.Cryptography;
using System.Text;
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

/// <summary>Answer of the milestone list; <see cref="Error"/> names a refusal the endpoint maps to a status.</summary>
public sealed record MilestoneListResult(MilestoneList? List, string? Error = null, string? Message = null, int Status = 200);

/// <summary>
/// What a proposal at <see cref="Commit"/> would carry if it were made now: the comparison
/// with the previous confirmed milestone, the usage and the decided card records. The
/// Chronicler (AGT-5025) reads it to write the story; the proposal computes it again.
/// </summary>
public sealed record MilestoneComparisonPreview(string Project, string Commit, string? PreviousMilestoneId,
    MilestoneCodeChange CodeChange, MilestoneUiChange UiChange, MilestoneUsage Usage,
    IReadOnlyList<MilestoneDecisionLink> Decisions);

/// <summary>
/// Proposes, confirms and rejects milestones of a project (AGT-5024). The code
/// and UI comparison with the previous confirmed milestone, the token usage of
/// the cards completed since then and their decision records are computed
/// once, when the milestone is proposed; confirm and reject keep them
/// unchanged and write their decision through the decision record store. Seen
/// marks and course corrections never change the milestone state.
/// </summary>
public sealed class MilestoneService(
    MilestoneStore store,
    StudioDecisionStore decisions,
    GitService git,
    TaskScannerService scanner,
    ScreenshotIndexService screenshots,
    IMilestoneCardUsage usage,
    TimeProvider clock,
    ILogger<MilestoneService> logger)
{
    internal const int NameLimit = 200;
    internal const int SourceRefLimit = 300;
    internal const int StoryLimit = 8000;
    internal const int ActorLimit = 200;
    internal const int ReasonLimit = 1600;
    internal const int VerdictLimit = 300;
    internal const int CourseCorrectionLimit = 4000;
    private const int ProposeAttempts = 3;

    /// <summary>The project's canonical name, or null when no project has this name.</summary>
    public string? ResolveProject(string projectName) => scanner.GetWatchPaths()
        .FirstOrDefault(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>
    /// The milestones of a project newest first, passed through
    /// <paramref name="filter"/> for <paramref name="caller"/>, with the summary
    /// and the day rollup. Reads stored milestones only.
    /// </summary>
    public MilestoneListResult List(string projectName, string? filter, string caller)
    {
        if (ResolveProject(projectName) is not { } project)
            return new(null, "project-not-found", $"Project '{projectName}' does not exist.", 404);
        if (!MilestoneProgress.IsFilter(filter))
            return new(null, "invalid-milestone-filter",
                $"filter is one of {string.Join(", ", MilestoneFilters.All)}, or empty for every milestone.", 400);
        var all = store.List(project);
        var listed = MilestoneProgress.Filter(all, filter, caller);
        return new(new MilestoneList(listed, MilestoneProgress.Summarize(all, listed, caller), MilestoneProgress.Days(listed)));
    }

    /// <summary>The commit reference of the project repository's current head.</summary>
    internal const string Head = "HEAD";

    /// <summary>
    /// The comparison a proposal at <paramref name="commitRef"/>, a commit ID or <see cref="Head"/>,
    /// would store now; null when the project or commit is unknown.
    /// </summary>
    internal MilestoneComparisonPreview? Preview(string projectName, string commitRef)
    {
        if (ResolveProject(projectName) is not { } project || git.ResolveRepoRootForProject(project) is not { } repo
            || (commitRef.Trim() == Head ? git.GetHeadShaCached(repo) : commitRef.Trim()) is not { } commitId
            || git.ResolveCommitId(repo, commitId) is not { } commit)
            return null;
        var previous = PreviousConfirmed(store.List(project));
        var cards = Cards(project, previous, clock.GetUtcNow().UtcDateTime);
        return new(project, commit, previous?.Id, CodeChange(repo, previous, commit), cards.UiChange, cards.Usage, cards.Decisions);
    }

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
        var category = string.IsNullOrWhiteSpace(body.Category) ? MilestoneCategories.Other : body.Category.Trim();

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
            var cards = Cards(project, previous, createdAt);
            var draft = new Milestone("", project, name, kind, sourceRef, commit, story, proposedBy,
                MilestoneStates.Proposed, null, createdAt, null,
                CodeChange(repo, previous, commit), cards.UiChange)
            {
                Category = category,
                PreviousMilestoneId = previous?.Id,
                Usage = cards.Usage,
                Decisions = cards.Decisions,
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
                    "milestone-proposed project={Project} id={Id} source={SourceKind}:{SourceRef} category={Category} commit={Commit} previous={Previous} areas={Areas} views={Views} cards={Cards} tokens={Tokens}",
                    project, stored.Id, kind, sourceRef, category, commit, previous?.Id, stored.CodeChange.Areas.Count,
                    stored.UiChange.ViewsChanged, stored.Usage.Cards, stored.Usage.Tokens);
                return new MilestoneResult(stored, Status: 201);
            }
            if (existing is not null) return Exists(existing);
        }
        return MilestoneResult.Refuse(409, "milestone-base-changed",
            "Milestones were confirmed while this one was compared. Propose it again.");

        // The refusal carries the standing milestone, so an internal caller can reuse it; the endpoint answers with the error only.
        static MilestoneResult Exists(Milestone duplicate) => new(duplicate, "milestone-exists",
            $"Milestone {duplicate.Id} already stands for this {duplicate.SourceKind} and is {duplicate.State}.", 409);
    }

    /// <summary>
    /// <see cref="Propose"/> at the project repository's current head, which the proposal
    /// resolves to a commit ID; a reached goal milestone proposes its chronicle milestone this way.
    /// </summary>
    internal MilestoneResult ProposeAtHead(string projectName, MilestoneProposal body)
    {
        var head = ResolveProject(projectName) is { } project && git.ResolveRepoRootForProject(project) is { } repo
            ? git.GetHeadShaCached(repo)
            : null;
        return Propose(projectName, body with { Commit = head ?? Head });
    }

    public MilestoneResult Confirm(HttpContext context, string projectName, string id, MilestoneDecisionRequest? body)
        => Decide(() => TaskCrudEndpoints.OperatorActor(context), projectName, id, body, MilestoneStates.Confirmed);

    public MilestoneResult Reject(HttpContext context, string projectName, string id, MilestoneDecisionRequest? body)
        => Decide(() => TaskCrudEndpoints.OperatorActor(context), projectName, id, body, MilestoneStates.Rejected);

    /// <summary>Confirms or rejects for the decider the body names; the Chronicler applies a team decision this way.</summary>
    internal MilestoneResult Decide(string projectName, string id, MilestoneDecisionRequest body, string outcome)
        => Decide(() => "", projectName, id, body, outcome);

    private MilestoneResult Decide(Func<string> caller, string projectName, string id, MilestoneDecisionRequest? body,
        string outcome)
    {
        if (ResolveProject(projectName) is not { } project)
            return MilestoneResult.Refuse(404, "project-not-found", $"Project '{projectName}' does not exist.");
        var reason = body?.Reason?.Trim().ReplaceLineEndings("\n");
        if (string.IsNullOrEmpty(reason) || reason.Length > ReasonLimit || reason.Contains('\0'))
            return MilestoneResult.Refuse(400, "invalid-milestone-decision",
                $"Write a reason of up to {ReasonLimit:N0} characters.");
        var decidedBy = body?.DecidedBy is { } named ? Line(named) : caller();
        if (string.IsNullOrEmpty(decidedBy) || decidedBy.Length > ActorLimit)
            return MilestoneResult.Refuse(400, "invalid-milestone-decision",
                $"Name who decides in up to {ActorLimit} characters on one line.");
        (string By, string Verdict)? opinion = null;
        if (body?.SecondOpinion is { } second)
        {
            if (Line(second.By) is not { Length: > 0 and <= ActorLimit } by
                || Line(second.Verdict) is not { Length: > 0 and <= VerdictLimit } verdict
                || string.Equals(by, decidedBy, StringComparison.OrdinalIgnoreCase))
                return MilestoneResult.Refuse(400, "invalid-milestone-decision",
                    $"A second opinion names another decider in up to {ActorLimit} characters and a verdict in up to {VerdictLimit} characters, each on one line.");
            opinion = (by, verdict);
        }
        if (store.Read(project, id) is not { } current)
            return MilestoneResult.Refuse(404, "milestone-not-found", $"Milestone '{id}' does not exist in project '{project}'.");
        if (current.State != MilestoneStates.Proposed)
            return Decided(current);

        var choice = outcome == MilestoneStates.Confirmed ? "confirm" : "reject";
        Milestone? decided;
        try
        {
            decided = store.Decide(project, current.Id, proposed => Record(proposed, choice, outcome, reason, decidedBy, opinion, project));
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
    /// decided milestone, whose decider, second opinion and pitch are read
    /// back from the record. Runs inside the milestone's write lock, so the
    /// milestone row commits only after the record exists.
    /// </summary>
    private Milestone Record(Milestone proposed, string choice, string outcome, string reason, string decidedBy,
        (string By, string Verdict)? opinion, string project)
    {
        var at = clock.GetUtcNow().UtcDateTime;
        var step = StudioDecisionWriter.Step("milestone-" + choice, at, choice, reason, decidedBy, DeciderKind(decidedBy));
        if (opinion is { } second)
            step = step with
            {
                Deciders = [.. step.Deciders, new StudioDecisionDecider(DeciderKind(second.By), second.By, second.Verdict, at)],
            };
        // One decision record per milestone. A retry after the record was
        // written but the milestone was not finds the same record.
        var key = decisions.WriteChoice(DecisionSource(project, proposed.Id), project, Question(proposed), cardKey: null, step,
            options: Options) ?? throw new InvalidOperationException("The decision record could not be written.");
        // A record opened before the decision, as the Chronicler's team decision opens it
        // (AGT-5025), takes the decision as a further step: open, or decided the same way.
        if (decisions.Read(key) is { } opened && Effective(opened).Kind != step.Kind
            && (opened.Status == StudioDecisionStatuses.Open || opened.Choice == choice))
            decisions.Append(key, step.Kind, step);
        if (decisions.Read(key) is not { } record || record.Choice != choice)
            throw new MilestoneDecisionConflict(key);
        var link = MilestoneProgress.Link(record, MilestoneDecisionRelations.Decision);
        // The record's first decider decided; a further one on the same step gave the second opinion.
        var other = record.Timeline.Last(entry => !entry.IsAdvisory).Deciders.Where(entry => !entry.Shadow).Skip(1).LastOrDefault();
        return proposed with
        {
            State = outcome,
            DecisionRecordKey = key,
            DecidedAt = at,
            DecidedBy = link.DecidedBy ?? decidedBy,
            DecidedByKind = link.DecidedByKind,
            SecondOpinion = other is null ? null
                : new MilestoneSecondOpinion(other.Identity, MilestoneProgress.KindOf(other), other.Verdict),
            DecisionReason = record.Reasons ?? reason,
            Pitch = outcome == MilestoneStates.Confirmed ? record.Reasons ?? reason : null,
            Decisions = [link, .. proposed.Decisions.Where(entry => !string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))],
        };
    }

    private string DecisionSource(string project, string id) =>
        StudioDecisionWriter.Source("milestone", decisions.ProjectKey(project), id);

    private static StudioDecisionStep Effective(StudioDecisionRecord record) => record.Timeline.Last(entry => !entry.IsAdvisory);

    /// <summary>
    /// Opens the decision record of a proposed milestone before it is decided, with
    /// <paramref name="proposer"/> as a team member of the record, and returns its key. A record
    /// that already exists is returned unchanged. Confirm and reject then write their step on it.
    /// </summary>
    internal string? OpenDecision(Milestone milestone, string proposer, string reason)
    {
        var at = clock.GetUtcNow().UtcDateTime;
        var step = StudioDecisionWriter.Step("milestone-proposed", at, null, reason, proposer, DeciderKind(proposer),
            StudioDecisionStatuses.Open);
        return decisions.Create(DecisionSource(milestone.Project, milestone.Id), milestone.Project, Question(milestone), Options,
            new StudioDecisionPlaces { TeamMemberIds = [proposer] }, step);
    }

    /// <summary>True while the milestone is still proposed.</summary>
    internal bool Undecided(string projectName, string id) =>
        ResolveProject(projectName) is { } project && store.Read(project, id)?.State == MilestoneStates.Proposed;

    /// <summary>
    /// Writes the stored decision of a decided milestone again as the record's last step when a
    /// team decision step landed after it, so the record shows the outcome the milestone holds.
    /// </summary>
    internal void Reassert(string projectName, string id)
    {
        if (ResolveProject(projectName) is not { } project
            || store.Read(project, id) is not { State: not MilestoneStates.Proposed, DecisionRecordKey: { } key } decided
            || decisions.Read(key) is not { } record)
            return;
        var choice = decided.State == MilestoneStates.Confirmed ? "confirm" : "reject";
        if (record.Status != StudioDecisionStatuses.Open && record.Choice == choice) return;
        var actor = decided.DecidedBy ?? decided.ProposedBy;
        var step = StudioDecisionWriter.Step("milestone-" + choice, decided.DecidedAt ?? clock.GetUtcNow().UtcDateTime, choice,
            decided.DecisionReason, actor, DeciderKind(actor));
        var operation = $"milestone-{choice}:reassert:{record.Timeline.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        decisions.Append(key, operation, step);
    }

    /// <summary>
    /// The decider kind a milestone decision record stores: <c>team-member</c>
    /// for a team member, otherwise the kind the decision records give an actor.
    /// </summary>
    private static string DeciderKind(string actor) =>
        MilestoneProgress.KindOf(actor) == MilestoneDeciderKinds.TeamMember
            ? MilestoneDeciderKinds.TeamMember
            : StudioDecisionDecider.ActorKind(actor);

    /// <summary>Marks the milestone seen for <paramref name="caller"/>; marking it again changes nothing.</summary>
    public MilestoneResult MarkSeen(string projectName, string id, string caller)
    {
        if (ResolveProject(projectName) is not { } project)
            return MilestoneResult.Refuse(404, "project-not-found", $"Project '{projectName}' does not exist.");
        if (string.IsNullOrWhiteSpace(caller) || caller.Length > ActorLimit)
            return MilestoneResult.Refuse(400, "invalid-milestone-seen", "The caller has no user to mark the milestone seen for.");
        var seen = store.Update(project, id, current => MilestoneProgress.SeenBy(current, caller)
            ? null
            : current with { SeenBy = [.. current.SeenBy, caller] });
        return seen is null
            ? MilestoneResult.Refuse(404, "milestone-not-found", $"Milestone '{id}' does not exist in project '{project}'.")
            : new MilestoneResult(seen);
    }

    /// <summary>
    /// Stores an open course correction of the milestone by
    /// <paramref name="author"/> and writes a decision record with its text.
    /// The record is written inside the milestone's write lock, so the entry
    /// commits only after the record exists; a retry with the same text finds the same record.
    /// </summary>
    public MilestoneResult CorrectCourse(string projectName, string id, MilestoneCourseCorrectionRequest? body, string author)
    {
        if (ResolveProject(projectName) is not { } project)
            return MilestoneResult.Refuse(404, "project-not-found", $"Project '{projectName}' does not exist.");
        var text = body?.Text?.Trim().ReplaceLineEndings("\n");
        if (string.IsNullOrEmpty(text) || text.Length > CourseCorrectionLimit || text.Contains('\0'))
            return MilestoneResult.Refuse(400, "invalid-course-correction",
                $"Write the course correction as text of up to {CourseCorrectionLimit:N0} characters.");
        if (string.IsNullOrWhiteSpace(author) || author.Length > ActorLimit)
            return MilestoneResult.Refuse(400, "invalid-course-correction", "The caller has no user to write the course correction as.");
        var corrected = store.Update(project, id, current =>
        {
            var at = clock.GetUtcNow().UtcDateTime;
            var entryId = "CC-" + (current.CourseCorrections.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var step = StudioDecisionWriter.Step("milestone-course-correction", at, null, text, author,
                DeciderKind(author), StudioDecisionStatuses.Open);
            var key = decisions.WriteChoice(StudioDecisionWriter.Source("milestone-course-correction",
                    decisions.ProjectKey(project), current.Id, entryId, Fingerprint(author + "\n" + text)),
                project, $"Course correction {entryId} of milestone {current.Id} \"{current.Name}\"", cardKey: null, step)
                ?? throw new InvalidOperationException("The decision record could not be written.");
            var link = decisions.Read(key) is { } record
                ? MilestoneProgress.Link(record, MilestoneDecisionRelations.CourseCorrection)
                : new MilestoneDecisionLink(key, null, author, MilestoneProgress.KindOf(author), MilestoneDecisionRelations.CourseCorrection);
            return current with
            {
                CourseCorrections = [.. current.CourseCorrections,
                    new MilestoneCourseCorrection(entryId, text, author, at, MilestoneCourseCorrectionStates.Open, key)],
                Decisions = [.. current.Decisions, link],
            };
        });
        if (corrected is null)
            return MilestoneResult.Refuse(404, "milestone-not-found", $"Milestone '{id}' does not exist in project '{project}'.");
        var entry = corrected.CourseCorrections[^1];
        logger.LogInformation("milestone-course-correction project={Project} id={Id} entry={Entry} decision={Decision} by={Actor}",
            project, corrected.Id, entry.Id, entry.DecisionRecordKey, author);
        return new MilestoneResult(corrected, Status: 201);
    }

    private static string Fingerprint(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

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
        return MilestoneComparison.Compared(previous.Id, previous.Commit, files);
    }

    private sealed record CardWindow(MilestoneUiChange UiChange, MilestoneUsage Usage, IReadOnlyList<MilestoneDecisionLink> Decisions);

    /// <summary>
    /// What the cards between the previous confirmed milestone and
    /// <paramref name="until"/> contribute: the before and after screenshot
    /// per view, and, of the cards that entered the completed lane in that
    /// window, the summed token usage and their decided decision records.
    /// </summary>
    private CardWindow Cards(string project, Milestone? previous, DateTime until)
    {
        var watch = scanner.GetWatchPaths().FirstOrDefault(entry => entry.Name == project);
        if (watch is null) return new(MilestoneUiChange.Of([]), MilestoneUsage.None, []);
        var shots = new List<MilestoneComparison.CardScreenshot>();
        var summaries = new List<TaskTokenSummary>();
        var links = new List<MilestoneDecisionLink>();
        foreach (var task in scanner.ScanAutomationJobsWithArchive(watch.Path))
        {
            var key = string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
            try
            {
                shots.AddRange(screenshots.ListJobScreenshots(task.Id, task.WatchPath)
                    .Select(shot => new MilestoneComparison.CardScreenshot(key, shot)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "milestone-screenshots-read-failed project={Project} task={TaskId}", project, task.Id);
            }
            if (task.State != TaskStates.Completed
                || previous is not null && task.EnteredLaneAt <= previous.CreatedAt || task.EnteredLaneAt > until) continue;
            try
            {
                if (usage.Read(project, task.WatchPath, task.Id) is { } summary) summaries.Add(summary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "milestone-usage-read-failed project={Project} task={TaskId}", project, task.Id);
            }
            links.AddRange(decisions.List("card", key)
                .Where(record => record.Status != StudioDecisionStatuses.Open)
                .Select(record => MilestoneProgress.Link(record, MilestoneDecisionRelations.Card, key)));
        }
        var decided = links
            .GroupBy(link => link.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(link => link.CardKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(link => link.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(MilestoneUiChange.Of(MilestoneComparison.SelectViews(shots, previous?.CreatedAt, until, project)),
            MilestoneProgress.SumUsage(summaries), decided);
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
        if (!string.IsNullOrWhiteSpace(body.Category) && !MilestoneCategories.All.Contains(body.Category.Trim()))
            return Invalid($"category is one of {string.Join(", ", MilestoneCategories.All)}.");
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
