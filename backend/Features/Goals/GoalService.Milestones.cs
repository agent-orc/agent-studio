using System.Text;
using System.Text.Json.Nodes;
using AgentStudio.Security;

namespace AgentStudio.Goals;

public sealed partial class GoalService
{
    public bool CanWriteMilestones(StudioUser? user, string goalKey, bool hasCardsWrite, string? operation,
        bool isOperatorPrincipal = false)
    {
        // The resolved team lead's goal.pursue check follows with AGT-5286 (GS-15).
        return user?.Role == StudioRoles.Owner ||
            ((user?.Role == StudioRoles.Operator || isOperatorPrincipal) && hasCardsWrite && operation == OperatorOperationIds.GoalChange);
    }

    public bool HoldsMilestone(string projectName, string goalKey, string milestoneId) =>
        Get(projectName, goalKey)?.Milestones.Any(milestone => milestone.Id == milestoneId) == true;

    public GoalWriteResult AddMilestone(string projectName, string key, AddGoalMilestoneRequest body, StudioUser? user)
    {
        if (GoalContracts.LineError(body.Title, "title", 200) is { } error) return Validation(error);
        if (!GoalContracts.IsDate(body.Due ?? "")) return Validation("due must be a date yyyy-MM-dd.");
        if (body.Criteria == null || body.Criteria.Length > GoalContracts.MaxMilestoneCriteria ||
            body.Criteria.Any(text => GoalContracts.LineError(text, "criterion text", 300) != null))
            return Validation("criteria must contain up to 20 non-empty single lines of at most 300 characters.");

        return Mutate(projectName, key, body.ExpectedRevision, $"Add milestone to {key}", user, (_, goal) =>
        {
            if (Text(goal["type"]) != GoalContracts.Outcome)
                return Refusal("validation", "Only Outcomes may have milestones.");
            if (goal["milestones"] is not JsonArray milestones)
                goal["milestones"] = milestones = [];
            if (milestones.Count >= GoalContracts.MaxMilestones)
                return Refusal("validation", "An Outcome may have at most 20 milestones.");
            var id = Enumerable.Range(1, GoalContracts.MaxMilestones)
                .Select(number => $"M{number}").First(candidate => FindById(milestones, candidate) == null);
            var criteria = new JsonArray();
            for (var index = 0; index < body.Criteria.Length; index++)
                criteria.Add(new JsonObject { ["id"] = $"C{index + 1}", ["text"] = body.Criteria[index]!.Trim(), ["done"] = false });
            milestones.Add(new JsonObject
            {
                ["id"] = id, ["title"] = body.Title!.Trim(), ["due"] = body.Due,
                ["criteria"] = criteria, ["state"] = "planned", ["moves"] = new JsonArray(),
            });
            AppendHistory(goal, MilestoneActor(user), $"{id}: Added.", null, "planned", "milestone");
            return null;
        });
    }

    public GoalWriteResult EditMilestone(string projectName, string key, string id, EditGoalMilestoneRequest body, StudioUser? user) =>
        ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, "Edited.", (milestone, _) =>
        {
            if (body.Title != null && GoalContracts.LineError(body.Title, "title", 200) is { } error)
                return Refusal("validation", error);
            if (body.Due != null && !GoalContracts.IsDate(body.Due ?? ""))
                return Refusal("validation", "due must be a date yyyy-MM-dd.");
            if (body.Due != null && body.Due != Text(milestone["due"]) && milestone["moves"]!.AsArray().Count > 0)
                return Refusal("invalid-transition", "Use the move route to change the due date after a move.");
            if (body.Criteria != null)
            {
                foreach (var (criterionId, text) in body.Criteria)
                {
                    var criterion = FindById(milestone["criteria"]!.AsArray(), criterionId);
                    if (criterion == null) return Refusal("not-found", $"Criterion {criterionId} was not found.");
                    if (GoalContracts.LineError(text, "criterion text", 300) is { } criterionError)
                        return Refusal("validation", criterionError);
                    if (Text(criterion["text"]) == text!.Trim()) continue;
                    criterion["text"] = text.Trim();
                    criterion["done"] = false;
                    criterion.Remove("evidenceRef");
                    criterion.Remove("checkedAt");
                    criterion.Remove("checkedBy");
                }
            }
            if (body.Title != null) milestone["title"] = body.Title.Trim();
            if (body.Due != null) milestone["due"] = body.Due;
            return null;
        });

    public GoalWriteResult CheckMilestoneCriterion(string projectName, string key, string id, string cid,
        CheckGoalMilestoneCriterionRequest body, StudioUser? user) =>
        ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, $"{cid}: Checked {body.Done}.", (milestone, actor) =>
        {
            if (body.Done == null) return Refusal("validation", "done must be true or false.");
            if (body.EvidenceRef != null && GoalContracts.LineError(body.EvidenceRef, "evidenceRef", int.MaxValue) is { } error)
                return Refusal("validation", error);
            var criterion = FindById(milestone["criteria"]!.AsArray(), cid);
            if (criterion == null) return Refusal("not-found", $"Criterion {cid} was not found.");
            criterion["done"] = body.Done.Value;
            criterion["evidenceRef"] = body.EvidenceRef?.Trim();
            criterion["checkedBy"] = actor;
            criterion["checkedAt"] = Now();
            return null;
        });

    public GoalWriteResult MoveMilestone(string projectName, string key, string id, MoveGoalMilestoneRequest body, StudioUser? user)
    {
        if (!GoalContracts.IsDate(body.ToDue ?? "")) return Validation("toDue must be a date yyyy-MM-dd.");
        if (GoalContracts.LineError(body.Reason, "reason", 500) is { } error) return Validation(error);
        return ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, body.Reason!.Trim(), (milestone, actor) =>
        {
            milestone["moves"]!.AsArray().Add(new JsonObject
            {
                ["at"] = Now(), ["actor"] = actor, ["fromDue"] = Text(milestone["due"]),
                ["toDue"] = body.ToDue, ["reason"] = body.Reason!.Trim(),
            });
            milestone["due"] = body.ToDue;
            return null;
        });
    }

    /// <summary>
    /// Reaches a planned milestone, then proposes its chronicle milestone and links it in a
    /// second commit (AGT-5279). A repeated reach of a reached milestone without a link
    /// proposes again; the milestone service reuses a proposal that already stands.
    /// Reaching the last milestone of an active Outcome achieves it in the same commit (AGT-5558).
    /// </summary>
    public GoalWriteResult ReachMilestone(string projectName, string key, string id, ReachGoalMilestoneRequest body, StudioUser? user)
    {
        var achieved = false;
        var reached = ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, "Reached.", (milestone, actor) =>
        {
            if (milestone["criteria"]!.AsArray().Any(criterion => criterion!["done"]!.GetValue<bool>() == false))
                return Refusal("criteria-open", "All milestone criteria must be done.");
            milestone["state"] = "reached";
            milestone["reachedAt"] = Now();
            milestone["reachedBy"] = actor;
            return null;
        }, goal => achieved = AchieveWhenAllReached(goal));
        if (reached.Success)
        {
            var result = _chronicle is null ? reached : Chronicle(projectName, reached.Goal!, id, user) ?? reached;
            return achieved ? FollowPage(projectName, result) : result;
        }
        if (_chronicle is null) return reached;
        if (reached.ErrorCode == "invalid-transition" && Get(projectName, key) is { } goal &&
            (body.ExpectedRevision is null || body.ExpectedRevision == goal.Revision) &&
            goal.Milestones.FirstOrDefault(milestone => milestone.Id == id) is { State: "reached", ChronicleMilestoneId: null })
            return Chronicle(projectName, goal, id, user) ?? reached;
        return reached;
    }

    /// <summary>
    /// Proposes the chronicle milestone of reached milestone <paramref name="id"/> and stores its id,
    /// or records the failed proposal in the goal history. The milestone stays reached either way.
    /// Null when the milestone needs no proposal or the second commit could not be written.
    /// </summary>
    private GoalWriteResult? Chronicle(string projectName, GoalView goal, string id, StudioUser? user)
    {
        if (goal.Milestones.FirstOrDefault(milestone => milestone.Id == id) is not { State: "reached", ChronicleMilestoneId: null } reached)
            return null;
        var actor = MilestoneActor(user);
        var sourceRef = $"{goal.Key}/{id}";
        GoalChronicleResult proposal;
        try
        {
            proposal = _chronicle!.Propose(projectName,
                new GoalChronicleRequest(reached.Title, sourceRef, ChronicleStory(goal, reached), reached.ReachedBy ?? actor));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            proposal = new(null, "proposal-failed", ex.Message);
        }
        if (proposal.MilestoneId is null)
            _logger?.LogWarning("goal-chronicle-proposal-failed project={Project} source={SourceRef} error={Error} message={Message}",
                projectName, sourceRef, proposal.Error, proposal.Message);

        var linked = Mutate(projectName, goal.Key, null, $"Link chronicle milestone of {sourceRef}", user, (_, file) =>
        {
            var milestone = FindById(file["milestones"] as JsonArray, id);
            if (milestone == null || Text(milestone["state"]) != "reached")
                return Refusal("invalid-transition", $"Milestone {id} is not reached.");
            if (Text(milestone["chronicleMilestoneId"]) != null)
                return Refusal("invalid-transition", $"Milestone {id} already has a chronicle milestone.");
            if (proposal.MilestoneId is { } chronicleId)
                milestone["chronicleMilestoneId"] = chronicleId;
            else
                AppendHistory(file, actor, ChronicleFailure(id, proposal), "reached", "reached", "milestone");
            return null;
        });
        if (linked.Success) return linked;
        _logger?.LogWarning("goal-chronicle-link-failed project={Project} source={SourceRef} chronicle={Chronicle} error={Error} message={Message}",
            projectName, sourceRef, proposal.MilestoneId, linked.ErrorCode, linked.Error);
        return null;
    }

    /// <summary>The proposal's story: the goal, the milestone and each criterion with its evidence reference.</summary>
    private static string ChronicleStory(GoalView goal, GoalMilestone milestone)
    {
        var story = new StringBuilder($"Goal {goal.Key} \"{goal.Title}\": milestone {milestone.Id} \"{milestone.Title}\" reached.");
        foreach (var criterion in milestone.Criteria)
            story.Append($"\n- {criterion.Text}").Append(criterion.EvidenceRef is { } evidence ? $" (evidence: {evidence})" : "");
        return story.Length <= ChronicleStoryLimit ? story.ToString() : story.ToString(0, ChronicleStoryLimit - 1) + "\u2026";
    }

    /// <summary>The story limit of a milestone proposal (docs/system/contracts/milestones.md).</summary>
    private const int ChronicleStoryLimit = 8000;

    private static string ChronicleFailure(string id, GoalChronicleResult proposal)
    {
        var reason = $"{id}: Chronicle milestone not proposed ({proposal.Error ?? "proposal-failed"}): {proposal.Message}";
        reason = string.Join(' ', reason.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return reason.Length <= 500 ? reason : reason[..499] + "\u2026";
    }

    public GoalWriteResult MissMilestone(string projectName, string key, string id, MissGoalMilestoneRequest body, StudioUser? user)
    {
        if (GoalContracts.LineError(body.Reason, "reason", 500) is { } error) return Validation(error);
        return ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, body.Reason!.Trim(), (milestone, _) =>
        {
            milestone["state"] = "missed";
            return null;
        });
    }

    private GoalWriteResult ChangeMilestone(string projectName, string key, string id, string? revision,
        StudioUser? user, string reason, Func<JsonObject, string, Refused?> apply, Action<JsonObject>? then = null) =>
        Mutate(projectName, key, revision, $"Change milestone {id} of {key}", user, (_, goal) =>
        {
            var milestone = FindById(goal["milestones"] as JsonArray, id);
            if (milestone == null) return Refusal("not-found", $"Milestone {id} was not found.");
            var state = Text(milestone["state"])!;
            if (state != "planned") return Refusal("invalid-transition", $"Milestone {id} is {state}.");
            var actor = MilestoneActor(user);
            if (apply(milestone, actor) is { } refusal) return refusal;
            AppendHistory(goal, actor, $"{id}: {reason}", state, Text(milestone["state"])!, "milestone");
            then?.Invoke(goal);
            return null;
        });

    private static JsonObject? FindById(JsonArray? items, string id) =>
        items?.OfType<JsonObject>().FirstOrDefault(item => Text(item["id"]) == id);

    private static string MilestoneActor(StudioUser? user) => user?.Id ?? "Operator";
}
