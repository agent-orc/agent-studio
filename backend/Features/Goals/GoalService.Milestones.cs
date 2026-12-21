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

    public GoalWriteResult ReachMilestone(string projectName, string key, string id, ReachGoalMilestoneRequest body, StudioUser? user) =>
        ChangeMilestone(projectName, key, id, body.ExpectedRevision, user, "Reached.", (milestone, actor) =>
        {
            if (milestone["criteria"]!.AsArray().Any(criterion => criterion!["done"]!.GetValue<bool>() == false))
                return Refusal("criteria-open", "All milestone criteria must be done.");
            milestone["state"] = "reached";
            milestone["reachedAt"] = Now();
            milestone["reachedBy"] = actor;
            return null;
        });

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
        StudioUser? user, string reason, Func<JsonObject, string, Refused?> apply) =>
        Mutate(projectName, key, revision, $"Change milestone {id} of {key}", user, (_, goal) =>
        {
            var milestone = FindById(goal["milestones"] as JsonArray, id);
            if (milestone == null) return Refusal("not-found", $"Milestone {id} was not found.");
            var state = Text(milestone["state"])!;
            if (state != "planned") return Refusal("invalid-transition", $"Milestone {id} is {state}.");
            var actor = MilestoneActor(user);
            if (apply(milestone, actor) is { } refusal) return refusal;
            AppendHistory(goal, actor, $"{id}: {reason}", state, Text(milestone["state"])!, "milestone");
            return null;
        });

    private static JsonObject? FindById(JsonArray? items, string id) =>
        items?.OfType<JsonObject>().FirstOrDefault(item => Text(item["id"]) == id);

    private static string MilestoneActor(StudioUser? user) => user?.Id ?? "Operator";
}
