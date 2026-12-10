using AgentStudio.Shared;
using System.Text.Json.Nodes;
using AgentStudio.Personas;
using AgentStudio.Security;

namespace AgentStudio.Goals;

public sealed partial class GoalService
{
    internal static string? DraftError(GoalDraftRequest draft) =>
        !GoalContracts.IsType(draft.Type) ? "Type must be outcome or guardrail."
            : GoalContracts.LineError(draft.Title, "Title", 200)
                ?? GoalContracts.LineError(draft.Measure, "Measure", 500)
                ?? GoalContracts.LineError(draft.Threshold, "Threshold", 500);

    internal GoalWriteResult Draft(string workspaceId, string projectName, PersonaActivationV1 persona, string occurrence, GoalDraftRequest body)
    {
        if (DraftError(body) is { } error) return Validation(error);
        return WithFolder(projectName, context =>
        {
            if (context.Project is not { Archived: false } project || project.WorkspaceId != workspaceId
                || persona.InstanceId is not { } instance || persona.Handle is not { } handle
                || persona.State != PersonaStates.Active || !persona.Operations.Contains(OperatorOperationIds.GoalDraft)
                || persona.Place is { Kind: PersonaPlaces.Project } place && place.Id != project.Id
                || !PersonaGroundsPolicy.AllowsProject(persona, project.Id, project.DisplayName)
                || !PersonaGroundsPolicy.PathAllowed(persona, Folder + "/"))
                return Validation("This Persona cannot draft goals for this project.");

            // Completion publication can replay after the repository commit or the Studio decision write.
            var existing = ReadFolder(context.Root).Goals.FirstOrDefault(row =>
                row.Goal["proposal"] is JsonObject proposal && Text(proposal["occurrence"]) == occurrence
                    && Text(proposal["instanceId"]) == instance);
            if (existing is not null)
                return FinishDraftWrite(projectName, context, existing.Key, existing.Goal);

            var key = IssueKey(context);
            if (key is null) return GoalWriteResult.Failure("write-failed", "No free goal key could be issued.");
            if (!PersonaGroundsPolicy.PathAllowed(persona, RelPath(key)))
                return Validation("This Persona cannot write to the goal document path.");
            var goal = Ordered(new JsonObject
            {
                ["schemaVersion"] = GoalContracts.SchemaVersion, ["type"] = body.Type,
                ["title"] = body.Title!.Trim(), ["owner"] = handle, ["contributors"] = new JsonArray(),
                ["measure"] = body.Measure!.Trim(),
                ["threshold"] = Threshold(body.Threshold!.Trim()),
                ["proposal"] = new JsonObject
                {
                    ["instanceId"] = instance, ["occurrence"] = occurrence, ["title"] = body.Title.Trim(),
                    ["measure"] = body.Measure.Trim(), ["threshold"] = body.Threshold.Trim(),
                },
            }, key, GoalContracts.Draft, Now());
            AppendHistory(goal, handle, "Proposed for Owner review.", null, GoalContracts.Draft, field: null);
            var path = context.PathFor(key);
            var failure = Commit(projectName, context, $"goal-draft-{key}", $"chore(goals): draft {key}",
                [(path, goal)], () => File.Exists(path) ? $"Goal file {key} already exists." : null);
            return failure ?? FinishDraftWrite(projectName, context, key, goal);
        });
    }

    internal GoalWriteResult DecideDraft(string projectName, string key, DecideGoalDraftRequest body, string actor)
    {
        if (!GoalContracts.IsKey(key)) return NotFound(key);
        if (body.Outcome is not ("adopted" or "changed" or "rejected"))
            return Validation("Choose adopted, changed or rejected.");
        if (GoalContracts.LineError(body.Reason, "Reason", 500) is { } reasonError) return Validation(reasonError);
        if (string.IsNullOrWhiteSpace(body.ExpectedRevision)) return Validation("Expected revision is required.");
        if (body.Outcome != "changed" && body is not { Title: null, Owner: null, Measure: null, Threshold: null })
            return Validation("Choose changed to edit the proposal.");
        if (body.Outcome == "rejected" && body is not { Rank: null, Consequence: null, CheckFrequency: null })
            return Validation("A rejection takes only a reason and revision.");

        return WithFolder(projectName, context =>
        {
            if (context.Load(key) is not { } current) return NotFound(key);
            var (goal, revision) = current;
            if (goal["proposal"] is not JsonObject proposal) return NotDraft();
            if (Text(goal["state"]) != GoalContracts.Draft)
            {
                // A retry can finish an interrupted decision write using the original revision.
                if (Text(proposal["reviewedRevision"]) == body.ExpectedRevision
                    && Text(proposal["outcome"]) == body.Outcome && Text(proposal["reason"]) == body.Reason!.Trim()
                    && Text(proposal["actor"]) == actor)
                    return FinishDraftWrite(projectName, context, key, goal);
                return NotDraft();
            }
            if (body.ExpectedRevision != revision) return Stale(key);
            var type = Text(goal["type"])!;
            var state = GoalContracts.Rejected;
            if (body.Outcome != "rejected")
            {
                if (ApplyCommon(goal, body.Title, body.Owner, null, creating: false, context.Project) is { } common)
                    return Validation(common);
                if (body.Measure is not null && GoalContracts.LineError(body.Measure, "Measure", 500) is { } measureError)
                    return Validation(measureError);
                if (body.Threshold is not null && GoalContracts.LineError(body.Threshold, "Threshold", 500) is { } thresholdError)
                    return Validation(thresholdError);
                var measure = body.Measure?.Trim() ?? Text(goal["measure"]);
                var threshold = body.Threshold?.Trim() ?? Text(goal["threshold"]?["value"]);
                if (type == GoalContracts.Guardrail)
                {
                    if (CreateGuardrailFields(goal, measure, body.CheckFrequency, threshold,
                        body.Consequence, null, body.Rank, null) is { } guardrail) return Validation(guardrail);
                    if (RankTaken(context, body.Rank!.Value, key) is { } holder)
                        return GoalWriteResult.Failure("rank-taken", $"Rank {body.Rank} is held by {holder}.");
                    goal.Remove("measure");
                }
                else
                {
                    if (body is not { Rank: null, CheckFrequency: null, Consequence: null })
                        return Validation("Rank, frequency and consequence apply to Guardrails.");
                    goal["measure"] = measure;
                    goal["threshold"] = Threshold(threshold!);
                }
                state = GoalContracts.InitialState(type);
            }

            proposal["reviewedRevision"] = revision;
            proposal["outcome"] = body.Outcome;
            proposal["reason"] = body.Reason!.Trim();
            proposal["actor"] = actor;
            proposal["decidedAt"] = Now();
            AppendHistory(goal, actor, body.Reason.Trim(), GoalContracts.Draft, state, field: null);
            var updated = Ordered(goal, key, state, null);
            var path = context.PathFor(key);
            var failure = Commit(projectName, context, $"goal-review-{key}", $"chore(goals): review {key}",
                [(path, updated)], () => Fingerprint(path) != revision ? $"{key} changed while it was being reviewed." : null);
            return failure ?? FinishDraftWrite(projectName, context, key, updated);
        });

        static GoalWriteResult NotDraft() => GoalWriteResult.Failure("invalid-transition", "This goal is no longer a Draft.");
    }

    private GoalWriteResult FinishDraftWrite(string projectName, FolderContext context, string key, JsonObject goal)
    {
        _docs.InvalidateWikiContent(projectName);
        if (_decisions is not null && context.Project is { } project && ProposalDecision(project.Id, key, goal) is { } decision)
            _decisions.Record(decision.InstanceId, project.Id, decision);
        return Read(projectName, context, key);
    }

    internal IEnumerable<PersonaDecisionV1> DraftDecisions(PersonaActivationV1 persona,
        IReadOnlyList<ProjectRecord> projects)
    {
        if (persona.InstanceId is not { } instance) return [];
        var ids = projects.Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        return (_decisions?.Read(instance, ids) ?? [])
            .Where(row => PersonaGroundsPolicy.PathAllowed(persona, row.Links[1]));
    }

    private static PersonaDecisionV1? ProposalDecision(string projectId, string key, JsonObject goal)
    {
        if (goal["proposal"] is not JsonObject proposal || Text(proposal["instanceId"]) is not { } instance
            || !DateTimeOffset.TryParse(Text(goal["createdAt"]), out var created)) return null;
        var id = $"{projectId}-{key}";
        var answer = Text(proposal["outcome"]) is { } outcome
            && DateTimeOffset.TryParse(Text(proposal["decidedAt"]), out var decided)
            ? new PersonaDecisionOutcomeV1(outcome, Text(proposal["reason"])!, Text(proposal["actor"]), decided.UtcDateTime)
            : null;
        return new(id, instance, OperatorOperationIds.GoalDraft, Text(proposal["title"])!,
            $"Measure: {Text(proposal["measure"])}. Proposed threshold: {Text(proposal["threshold"])}.",
            [key, RelPath(key)], created.UtcDateTime,
            answer?.Outcome switch { "adopted" => "accepted", "changed" => "resolved", "rejected" => "rejected", _ => "draft" },
            answer);
    }

    private static JsonObject Threshold(string value) =>
        new() { ["value"] = value, ["status"] = GoalContracts.ThresholdProposed };

    internal static bool IsProposalOnly(GoalView goal) => goal.State is GoalContracts.Draft or GoalContracts.Rejected;

    private static bool IsProposalOnly(JsonObject goal) =>
        Text(goal["state"]) is GoalContracts.Draft or GoalContracts.Rejected;
}
