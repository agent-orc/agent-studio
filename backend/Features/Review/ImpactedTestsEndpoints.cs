using System.Globalization;
using System.Text.RegularExpressions;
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
internal static partial class ImpactedTestsEndpoints
{
    public static void MapImpactedTestsEndpoints(this WebApplication app)
    {
        const string root = "/api/projects/{project}/impacted-tests";
        app.MapGet(root + "/cards", List);
        app.MapGet(root + "/cards/{cardKey}", Card);
    }

    [GeneratedRegex(@"\Afast \.NET review: (?<decision>selected|deferred) (?<path>.+) \(estimated (?<seconds>[0-9]+(?:\.[0-9]+)?) s\)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex LegacyFileReason();

    private const string ReviewPrefix = "fast .NET review: ";
    private static readonly int[] Limits = [2, 5, 10, 20];
    private static readonly TimeSpan MissedFaultLookback = TimeSpan.FromDays(60);

    internal static IResult List(string project, string? search, TestRunService runs, TaskScannerService scanner,
        AttemptAuthorityService attempts)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var cards = scanner.ScanAutomationJobsWithArchive(record.StorageLocation)
            .Select(card => (Card: card, Review: MissedFaultReviewReader.LastReviewed(card, attempts)))
            .Where(item => item.Review is { Audit: { } audit } && HasDotNetReview(audit))
            .Where(item => string.IsNullOrWhiteSpace(search)
                || (item.Card.Key ?? item.Card.Id).Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Review!.Value.At)
            .Take(30)
            .Select(item => new ImpactedTestsCardSummaryDto(
                item.Card.Key ?? item.Card.Id, item.Card.Title, item.Review!.Value.At))
            .ToArray();
        return Results.Ok(new ImpactedTestsCardListDto(cards));
    }

    internal static IResult Card(string project, string cardKey, TestRunService runs, TaskScannerService scanner,
        AttemptAuthorityService attempts, AgentStudio.Integration.PostMergeRunStore incidents, TimeProvider clock)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var card = scanner.FindJob(cardKey, record.StorageLocation);
        if (card is null) return Results.NotFound();
        var key = card.Key ?? card.Id;

        var review = MissedFaultReviewReader.LastReviewed(card, attempts);
        var (mode, effective) = review?.Audit is { } audit
            ? audit.ImpactedTests is { } structured
                ? (ImpactedTestsAuditMode.Structured, structured)
                : LegacyAudit(audit) is { } legacy
                    ? (ImpactedTestsAuditMode.Legacy, legacy)
                    : (ImpactedTestsAuditMode.NoMatch, (ImpactedTestSelectionAudit?)null)
            : (ImpactedTestsAuditMode.NoMatch, null);
        if (effective is null)
            return Results.Ok(new ImpactedTestsCardAuditDto { CardKey = key, Title = card.Title, Mode = mode });

        var selectedByLimit = Limits.ToDictionary(limit => limit,
            limit => AgentStudio.Gates.DotNetReviewCut.Selected(effective.Files, limit));
        var history = MissedFaultHistory(incidents, record.Id, key, clock);
        var byClass = effective.Files
            .SelectMany(file => file.Classes.Select(name => (Name: name, File: file)))
            .ToArray();
        var redTests = history.Select(test => BuildRedTest(test, byClass, selectedByLimit)).ToArray();
        var limits = Limits.Select(limit => BuildLimitOutcome(effective, limit, selectedByLimit[limit], redTests)).ToArray();

        return Results.Ok(new ImpactedTestsCardAuditDto
        {
            CardKey = key, Title = card.Title, Mode = mode, Audit = effective, Limits = limits, RedTests = redTests,
        });
    }

    private static bool HasDotNetReview(TestSelectionAudit audit)
        => audit.ImpactedTests is not null || audit.Reasons.Any(reason => reason.StartsWith(ReviewPrefix, StringComparison.Ordinal));

    /// <summary>
    /// AGT-5785: recovers a degraded <see cref="ImpactedTestSelectionAudit"/> from a pre-AGT-5785
    /// review's free-text reasons (the exact "fast .NET review: selected|deferred {path} (estimated
    /// {x} s)" lines <c>AgentStudio.Gates.DotNetReviewBudget.Detail</c> writes). Only path and
    /// estimated seconds survive; order is the order the reasons were written in (selected files,
    /// then deferred), which is not the review's real closest-first rank, so replaying the cut at a
    /// limit other than the review's own is only an approximation for a legacy review.
    /// </summary>
    private static ImpactedTestSelectionAudit? LegacyAudit(TestSelectionAudit audit)
    {
        var rows = new List<ImpactedTestFileAudit>();
        foreach (var reason in audit.Reasons)
        {
            var match = LegacyFileReason().Match(reason);
            if (!match.Success) continue;
            rows.Add(new ImpactedTestFileAudit
            {
                Path = match.Groups["path"].Value,
                Order = rows.Count + 1,
                EstimatedSeconds = decimal.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture),
            });
        }
        return rows.Count == 0 ? null : new ImpactedTestSelectionAudit { Files = rows, TotalMatchedFiles = rows.Count };
    }

    /// <summary>The card's confirmed post-merge faults of the last 60 days, newest first.</summary>
    private static IReadOnlyList<PostMergeMissedFault> MissedFaultHistory(
        AgentStudio.Integration.PostMergeRunStore incidents, string projectId, string cardKey, TimeProvider clock)
    {
        var since = clock.GetUtcNow() - MissedFaultLookback;
        return (incidents.Read(projectId).Incidents ?? [])
            .Where(incident => incident.MissedFault is { } fault && fault.CardKey == cardKey
                && incident.FirstRedAtUtc >= since)
            .OrderByDescending(incident => incident.FirstRedAtUtc)
            .Select(incident => incident.MissedFault!)
            .ToArray();
    }

    private static ImpactedTestsRedTestDto BuildRedTest(PostMergeMissedFault test,
        IReadOnlyList<(string Name, ImpactedTestFileAudit File)> byClass,
        IReadOnlyDictionary<int, IReadOnlySet<string>> selectedByLimit)
    {
        var name = AgentStudio.Integration.MissedFaultPolicy.DotNetName(test.Test);
        var type = name?.Class.Split('+')[0];
        var matched = type is null ? null : byClass.FirstOrDefault(entry => entry.Name == type
            || type.EndsWith("." + entry.Name, StringComparison.Ordinal)).File;
        IReadOnlyList<ImpactedTestsRedTestLimitDto> limits = matched is null ? []
            : Limits.Select(limit => new ImpactedTestsRedTestLimitDto(limit, selectedByLimit[limit].Contains(matched.Path))).ToArray();
        return new ImpactedTestsRedTestDto
        {
            TestName = test.Test,
            MatchedFilePath = matched?.Path,
            MatchedFileOrder = matched?.Order,
            MatchedFileEstimatedSeconds = matched?.EstimatedSeconds,
            Limits = limits,
        };
    }

    private static ImpactedTestsLimitOutcomeDto BuildLimitOutcome(ImpactedTestSelectionAudit audit, int limitMinutes,
        IReadOnlySet<string> selected, IReadOnlyList<ImpactedTestsRedTestDto> redTests)
    {
        var run = audit.Files.Where(file => selected.Contains(file.Path)).ToArray();
        return new ImpactedTestsLimitOutcomeDto
        {
            LimitMinutes = limitMinutes,
            IsReviewLimit = limitMinutes == audit.TimeLimitMinutes,
            FilesRun = run.Length,
            FilesMatched = audit.TotalMatchedFiles,
            FilesWaiting = Math.Max(0, audit.TotalMatchedFiles - run.Length),
            RunSeconds = run.Sum(file => file.EstimatedSeconds),
            TotalSeconds = audit.Files.Sum(file => file.EstimatedSeconds),
            EarlierRedCaught = redTests.Count(test => test.Limits.Any(entry => entry.LimitMinutes == limitMinutes && entry.Found)),
        };
    }
}
