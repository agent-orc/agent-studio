using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Review;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Durable, attempt-id deduped counter carried with the card across lane moves.</summary>
public static class ReviewRoundBudgetStore
{
    public const string FileName = "review-round-budget.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static ReviewRoundBudgetLedger Read(string folder, IReadOnlyList<ReviewAttempt>? legacyAttempts = null)
    {
        var path = Path.Combine(folder, FileName);
        if (File.Exists(path))
        {
            try
            {
                var ledger = JsonSerializer.Deserialize<ReviewRoundBudgetLedger>(File.ReadAllText(path), Json);
                if (ledger?.Rounds is null)
                    throw new JsonException("Review round budget was incomplete.");
                var rounds = ledger.Rounds.Where(round =>
                    round is not null && !string.IsNullOrWhiteSpace(round.AttemptId)
                    && round.BlockingAspects is not null && round.DegradedAspects is not null).ToArray();
                if (rounds.Length == ledger.Rounds.Count) return ledger;
                System.Diagnostics.Trace.TraceWarning("Skipped incomplete review rounds at {0}.", path);
                return ledger with { Rounds = rounds };
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Invalid review round budget at {0}: {1}", path, ex.Message);
                return ReviewRoundBudgetLedger.Empty;
            }
        }
        // Existing cards already have delivered rounds. Seed from their review
        // artifacts so deploying this policy does not grant a fresh budget.
        return new ReviewRoundBudgetLedger((legacyAttempts ?? [])
            .Where(attempt => attempt.Plane == ReviewPlane.Local
                              || MonolithTransitionAdapter.ReviewRoundBudgetPolicyIsDeliveredOutcome(attempt.Outcome)
                              || (string.IsNullOrWhiteSpace(attempt.Outcome) && attempt.Aspects.Count > 0))
            .Reverse()
            .Select(attempt => new DeliveredReviewRound(
                attempt.AttemptId,
                MonolithTransitionAdapter.ReviewRoundBudgetPolicyCountedBlockingAspects(attempt.Aspects.Select(aspect =>
                    new ReviewFollowUpFinding(aspect.Aspect, aspect.Status, aspect.Summary,
                        Classification: aspect.Classification))),
                []))
            .ToArray());
    }

    public static ReviewRoundBudgetLedger Record(
        string folder,
        ReviewRoundBudgetLedger seed,
        DeliveredReviewRound round)
    {
        lock (Gates.GetOrAdd(Path.GetFullPath(folder), _ => new object()))
        {
            var current = File.Exists(Path.Combine(folder, FileName)) ? Read(folder) : seed;
            if (current.Rounds.Any(item => item.AttemptId == round.AttemptId)) return current;
            var updated = current with { Rounds = current.Rounds.Append(round).ToArray() };
            Write(folder, updated);
            return updated;
        }
    }

    public static void RecordAcceptedEngineReview(string folder, StagePayload payload)
    {
        if (payload.ReviewAttemptId is null
            || !MonolithTransitionAdapter.ReviewRoundBudgetPolicyIsDeliveredOutcome(payload.ReviewOutcome))
            return;
        var blocked = MonolithTransitionAdapter.ReviewRoundBudgetPolicyCountedBlockingAspects(
            payload.Verdicts ?? []);
        var seed = payload.DeliveredRounds ?? ReviewRoundBudgetLedger.Empty;
        var decision = MonolithTransitionAdapter.ReviewRoundBudget(seed, payload.ReviewAttemptId, blocked,
            payload.MaximumDeliveredRounds, ReviewRoundBudgetPolicy.DefaultConsecutiveBlockRounds,
            payload.ReissuesUsed, payload.MaximumReissues);
        Record(folder, seed, new DeliveredReviewRound(payload.ReviewAttemptId, blocked,
            decision.DegradedAspects, SpentBy: decision.SpentBy,
            BlockingFindingKeys: MonolithTransitionAdapter.BlockingReviewFindingKeys(payload.Verdicts ?? [])));
    }

    public static void MarkFollowUp(string folder, string attemptId, string taskKey)
    {
        lock (Gates.GetOrAdd(Path.GetFullPath(folder), _ => new object()))
        {
            var current = Read(folder);
            var updated = current with
            {
                Rounds = current.Rounds.Select(round => round.AttemptId == attemptId
                    ? round with { FollowUpTaskKey = taskKey }
                    : round).ToArray(),
            };
            Write(folder, updated);
        }
    }

    private static void Write(string folder, ReviewRoundBudgetLedger ledger)
    {
        // The sidecar lives inside the card folder. A lane move renames that
        // folder, so a caller holding a stale path must fail instead of
        // recreating an empty card folder in the lane the card already left.
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"Card folder {folder} no longer exists.");
        var path = Path.Combine(folder, FileName);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(ledger, Json));
        File.Move(temp, path, overwrite: true);
        AgentStudio.Tasks.SidecarFileGeneration.Changed(path);
    }
}
