using AgentStudio.Tasks;

namespace AgentStudio.Review;

/// <summary>What a list needs to explain why one Human Review card waits.</summary>
public sealed record CardAcceptanceFacts(
    ReviewAcceptanceHint Hint, TaskIntegrationStatus? Integration, DateTime? ReviewedAt);

/// <summary>
/// AGT-5490: reads the facts of <see cref="AcceptanceHintPolicy"/>. It starts no
/// Git process: integration comes from the published Git facts.
/// </summary>
public sealed class AcceptanceHintReader(ReviewProjectionService projections, AttemptAuthorityService authority,
    TaskListGitProjectionCache gitSnapshots, IConfiguration configuration)
{
    /// <summary>
    /// The review projection from the card's own files, so a decision sees the
    /// newest report. A card in Human Review also gets its hint.
    /// </summary>
    public ReviewProjectionView Read(TaskInfo card)
    {
        var projection = projections.Read(card);
        if (card.State != TaskStates.HumanReview) return projection;
        projection = WithEvidenceClass(card, projection,
            gitSnapshots.ReadCacheOnly([card]).Integration.GetValueOrDefault(card.TaskKey));
        return projection with { AcceptanceHint = AcceptanceHintPolicy.Evaluate(WithVerdicts([card])[0], projection) };
    }

    /// <summary>
    /// The facts of many cards from the published projection, keyed by task key.
    /// A card outside Human Review, or without published facts, is absent.
    /// </summary>
    public IReadOnlyDictionary<string, CardAcceptanceFacts> ReadPublished(IReadOnlyCollection<TaskInfo> cards)
    {
        var result = new Dictionary<string, CardAcceptanceFacts>(StringComparer.Ordinal);
        var waiting = cards.Where(card => card.State == TaskStates.HumanReview).ToArray();
        if (waiting.Length == 0) return result;
        var published = gitSnapshots.ReadCacheOnly(waiting);
        foreach (var card in WithVerdicts(waiting))
        {
            if (!published.ReviewProjection.TryGetValue(card.TaskKey, out var projection)) continue;
            var integration = published.Integration.GetValueOrDefault(card.TaskKey);
            var hint = AcceptanceHintPolicy.Evaluate(card, projection);
            if (AcceptanceHintPolicy.NeedsEvidenceClass(hint))
                hint = AcceptanceHintPolicy.Evaluate(card, WithEvidenceClass(card, projection, integration));
            result[card.TaskKey] = new(hint, integration, projection.LatestReceivedAt);
        }
        return result;
    }

    // AGT-5228: no page content is read here, so a delivery with a
    // documentation page counts as unknown, not as documentation.
    private ReviewProjectionView WithEvidenceClass(TaskInfo card, ReviewProjectionView projection, TaskIntegrationStatus? integration)
    {
        var docsOnly = DocsOnlyAcceptanceEvidenceReader.Read(card, authority, integration, readFile: null);
        return projection with
        {
            AcceptanceEvidence = new ReviewAcceptanceEvidenceView(docsOnly.EvidenceClass, docsOnly.Satisfied,
                docsOnly.Reason, docsOnly.ReviewId, docsOnly.IntegrationSha),
        };
    }

    private TaskInfo[] WithVerdicts(IReadOnlyCollection<TaskInfo> cards)
    {
        var verdicts = TaskEndpointHelpers.BuildOrchestratorVerdictLookup(cards, configuration);
        return cards.Select(card => card with { OrchestratorVerdict = verdicts.GetValueOrDefault(card.TaskKey) }).ToArray();
    }
}
