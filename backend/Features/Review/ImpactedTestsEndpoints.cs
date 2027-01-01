using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Review;

/// <summary>
/// AGT-5785: read-only HTTP surface for the "Impacted tests" tab of the project's Builds &amp; tests
/// panel. Both endpoints read only a card's already-stored selection audit (a local gate's
/// <see cref="TestSelectionAudit"/> block, or a remote review's sealed
/// <see cref="ReviewPlanDto.SuiteSelection"/>) through <see cref="MissedFaultReviewReader"/>. Neither
/// replans nor touches git, which keeps both well under the panel's latency budget even with the
/// maximum 500 stored files.
/// </summary>
internal static class ImpactedTestsEndpoints
{
    public static void MapImpactedTestsEndpoints(this WebApplication app)
    {
        const string root = "/api/projects/{project}/impacted-tests";
        app.MapGet(root + "/cards", List);
        app.MapGet(root + "/cards/{cardKey}", Card);
    }

    private static IResult List(string project, string? search, TestRunService runs, TaskScannerService scanner,
        AttemptAuthorityService attempts)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var cards = scanner.ScanAutomationJobsWithArchive(record.StorageLocation)
            .Where(card => string.IsNullOrWhiteSpace(search)
                || (card.Key ?? card.Id).Contains(search, StringComparison.OrdinalIgnoreCase))
            .Select(card => (Card: card, Review: MissedFaultReviewReader.LastReviewed(card, attempts)))
            .Where(item => item.Review is { Audit: { } audit } && ImpactedTestsPolicy.HasDotNetReview(audit))
            .OrderByDescending(item => item.Review!.Value.At)
            .Take(30)
            .Select(item => new ImpactedTestsCardSummary(
                item.Card.Key ?? item.Card.Id, item.Card.Title, item.Review!.Value.At))
            .ToArray();
        return Results.Ok(new ImpactedTestsCardListResponse(cards));
    }

    private static IResult Card(string project, string cardKey, TestRunService runs, TaskScannerService scanner,
        AttemptAuthorityService attempts, AgentStudio.Integration.PostMergeRunStore incidents, TimeProvider clock)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var card = scanner.FindJob(cardKey, record.StorageLocation);
        if (card is null) return Results.NotFound();
        var key = card.Key ?? card.Id;

        var review = MissedFaultReviewReader.LastReviewed(card, attempts);
        var audit = review?.Audit;
        var effective = audit is null ? null : ImpactedTestsPolicy.StoredAudit(audit);
        var mode = audit?.ImpactedTests is not null ? ImpactedTestsAuditMode.Structured
            : effective is not null ? ImpactedTestsAuditMode.Legacy : ImpactedTestsAuditMode.NoMatch;
        if (effective is null)
            return Results.Ok(new ImpactedTestsCardAuditResponse { CardKey = key, Title = card.Title, Mode = mode });

        var cache = new Dictionary<(string Card, string? Review), ImpactedTestsPolicy.Selection?>();
        var own = new ImpactedTestsPolicy.Selection(effective);
        var history = new List<ImpactedTestsRedTest>();
        var redTests = new List<ImpactedTestsRedTest>();
        var projectHistory = incidents.Read(record.Id).Incidents ?? [];
        foreach (var (incidentId, fault) in ImpactedTestsPolicy.MissedFaultHistory(projectHistory, clock.GetUtcNow()))
        {
            var cause = (Card: fault.CardKey!, Review: fault.ReviewId);
            var current = cause.Card == key && (cause.Review is null || cause.Review == review?.Id);
            if (!cache.TryGetValue(cause, out var selection))
            {
                selection = current ? own : ResolveSelection(cause.Card, cause.Review, scanner, record.StorageLocation, attempts);
                cache[cause] = selection;
            }
            if (selection is null || ImpactedTestsPolicy.BuildRedTest(incidentId, fault, selection) is not { } matched) continue;
            history.Add(matched);
            if (current) redTests.Add(matched);
        }
        var limits = own.Selected.Where(entry => mode != ImpactedTestsAuditMode.Legacy || entry.Key == effective.TimeLimitMinutes)
            .Select(entry => ImpactedTestsPolicy.BuildLimitOutcome(effective, entry.Key, entry.Value, history)).ToArray();

        return Results.Ok(new ImpactedTestsCardAuditResponse
        {
            CardKey = key, Title = card.Title, Mode = mode, Audit = effective,
            Limits = limits, RedTests = redTests, EarlierRedMatched = history.Count,
        });
    }

    private static ImpactedTestsPolicy.Selection? ResolveSelection(string causingCardKey, string? reviewId,
        TaskScannerService scanner, string storageLocation, AttemptAuthorityService attempts)
    {
        var card = scanner.FindJob(causingCardKey, storageLocation);
        if (card is null) return null;
        var audit = reviewId is null ? MissedFaultReviewReader.LastReviewed(card, attempts)?.Audit
            : MissedFaultReviewReader.Recorded(card, attempts, reviewId)?.Audit;
        // Historic class attribution requires the stored class names.
        return audit?.ImpactedTests is { } stored
            ? new ImpactedTestsPolicy.Selection(ImpactedTestsPolicy.RecoverDecisions(stored, audit))
            : null;
    }
}
