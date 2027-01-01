using System.Globalization;
using System.Text.RegularExpressions;
using AgentStudio.Gates;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>Interpret stored review decisions and calculate alternatives from the listed rows.</summary>
internal static partial class ImpactedTestsPolicy
{
    [GeneratedRegex(@"\Afast \.NET review: (?<decision>selected|deferred) (?<path>.+) \(estimated (?<seconds>[0-9]+(?:\.[0-9]+)?) s\)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex LegacyFileReason();

    private const string ReviewPrefix = "fast .NET review: ";
    private static readonly int[] Limits = [2, 5, 10, 20];
    private static readonly TimeSpan MissedFaultLookback = TimeSpan.FromDays(60);

    internal static bool HasDotNetReview(TestSelectionAudit audit)
        => audit.ImpactedTests is not null || audit.Reasons.Any(reason => reason.StartsWith(ReviewPrefix, StringComparison.Ordinal));

    internal static ImpactedTestSelectionAudit? StoredAudit(TestSelectionAudit audit)
        => audit.ImpactedTests is { } stored ? RecoverDecisions(stored, audit) : LegacyAudit(audit);

    internal static ImpactedTestSelectionAudit RecoverDecisions(ImpactedTestSelectionAudit stored, TestSelectionAudit audit)
    {
        if (stored.Files.All(file => file.Selected.HasValue)) return stored;

        // Older structured audits predate the decision flag. The accompanying
        // details include shadow overrides that a budget replay cannot infer.
        var decisions = new Dictionary<string, bool?>(StringComparer.Ordinal);
        foreach (var row in FileDecisions(audit)) decisions[row.Path] = row.Selected;
        if (decisions.Count == 0) return stored;
        return stored with
        {
            Files = stored.Files.Select(row => row with
            {
                Selected = row.Selected ?? (row.PartOfChange ? true : decisions.GetValueOrDefault(row.Path)),
            }).ToArray(),
        };
    }

    [GeneratedRegex(@"limit (?<seconds>[0-9]+) s\.\z", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyLimit();

    // Detail lines describe the actual commands, including shadow coverage.
    // They carry no closest-first rank or partial class information.
    internal static ImpactedTestSelectionAudit? LegacyAudit(TestSelectionAudit audit)
    {
        var summary = audit.Reasons.FirstOrDefault(reason => reason.StartsWith(DotNetReviewBudget.SummaryPrefix, StringComparison.Ordinal));
        var recorded = LegacyLimit().Match(summary ?? "");
        var minutes = int.TryParse(recorded.Groups["seconds"].Value, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 && seconds % 60 == 0 ? seconds / 60 : 0;
        var rows = FileDecisions(audit).ToArray();
        if (rows.Length == 0) return null;
        var selected = rows.Where(row => row.Selected == true).ToArray();
        return new ImpactedTestSelectionAudit
        {
            Files = rows.OrderByDescending(row => row.Selected).Take(ImpactedTestSelectionAudit.FileCap).ToArray(),
            TimeLimitMinutes = minutes,
            TotalMatchedFiles = rows.Length,
            TotalSeconds = rows.Sum(row => row.EstimatedSeconds),
            SelectedFiles = selected.Length,
            SelectedSeconds = selected.Sum(row => row.EstimatedSeconds),
        };
    }

    private static IEnumerable<ImpactedTestFileAudit> FileDecisions(TestSelectionAudit audit)
    {
        foreach (var reason in audit.Reasons)
        {
            var match = LegacyFileReason().Match(reason);
            if (!match.Success || !decimal.TryParse(match.Groups["seconds"].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var estimate)) continue;
            yield return new ImpactedTestFileAudit
            {
                Path = match.Groups["path"].Value,
                Selected = match.Groups["decision"].Value == "selected",
                EstimatedSeconds = estimate,
            };
        }
    }

    /// <summary>
    /// The project's confirmed post-merge faults of the last 60 days, newest first, whatever card
    /// caused each: the figure judges the chosen time limit itself, not only the card on screen, so
    /// it must see every eligible fault, each later matched against its own causing card's review.
    /// </summary>
    internal static IEnumerable<(string Id, PostMergeMissedFault Fault)> MissedFaultHistory(
        IReadOnlyList<PostMergeIncident> incidents, DateTimeOffset now)
    {
        var since = now - MissedFaultLookback;
        return incidents
            .Where(incident => incident.MissedFault is { CardKey: not null } && incident.FirstRedAtUtc >= since && incident.FirstRedAtUtc <= now)
            .OrderByDescending(incident => incident.FirstRedAtUtc)
            .Select(incident => (incident.Fingerprint, incident.MissedFault!));
    }

    internal sealed class Selection(ImpactedTestSelectionAudit audit)
    {
        internal IReadOnlyList<ImpactedTestFileAudit> Files => audit.Files;
        internal IReadOnlyDictionary<int, IReadOnlySet<string>> Selected { get; } =
            Limits.Append(audit.TimeLimitMinutes).Distinct().ToDictionary(limit => limit, limit => PathsAt(audit, limit));

        // A missing decision authorises replay only for that row. Shadow
        // coverage can deliberately exceed the budget or defer a cheap file.
        private static IReadOnlySet<string> PathsAt(ImpactedTestSelectionAudit audit, int limit)
        {
            if (limit != audit.TimeLimitMinutes) return DotNetReviewCut.Selected(audit.Files, limit);
            var replay = audit.Files.Any(file => file.Selected is null)
                ? DotNetReviewCut.Selected(audit.Files, limit) : null;
            return audit.Files.Where(file => (file.Selected ?? replay?.Contains(file.Path)) == true)
                .Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        }
    }

    internal static ImpactedTestsRedTest? BuildRedTest(string incidentId, PostMergeMissedFault test, Selection selection)
    {
        var byClass = selection.Files.SelectMany(file => file.Classes.Select(name => (Name: name, File: file)));
        var name = AgentStudio.Integration.MissedFaultPolicy.DotNetName(test.Test);
        var type = name?.Class.Split('+')[0];
        var matched = type is null ? null : byClass.FirstOrDefault(entry => entry.Name == type
            || type.EndsWith("." + entry.Name, StringComparison.Ordinal)).File;
        if (matched is null) return null;
        var limits = selection.Selected.Select(entry =>
            new ImpactedTestsRedTestLimit(entry.Key, entry.Value.Contains(matched.Path))).ToArray();
        return new ImpactedTestsRedTest
        {
            IncidentId = incidentId,
            TestName = test.Test,
            MatchedFilePath = matched.Path,
            MatchedFileOrder = matched.Order,
            MatchedFileEstimatedSeconds = matched.EstimatedSeconds,
            Limits = limits,
        };
    }

    internal static ImpactedTestsLimitOutcome BuildLimitOutcome(ImpactedTestSelectionAudit audit, int limitMinutes,
        IReadOnlySet<string> selected, IReadOnlyList<ImpactedTestsRedTest> redTests)
    {
        var run = audit.Files.Where(file => selected.Contains(file.Path)).ToArray();
        var actual = limitMinutes == audit.TimeLimitMinutes;
        var matched = actual && audit.SelectedFiles.HasValue ? audit.TotalMatchedFiles : audit.Files.Count;
        var count = actual ? audit.SelectedFiles ?? run.Length : run.Length;
        return new ImpactedTestsLimitOutcome
        {
            LimitMinutes = limitMinutes,
            IsReviewLimit = actual,
            SelectedPaths = run.Select(file => file.Path).ToArray(),
            FilesRun = count,
            FilesMatched = matched,
            FilesWaiting = matched - count,
            RunSeconds = actual && audit.SelectedSeconds is { } seconds ? seconds : run.Sum(file => file.EstimatedSeconds),
            TotalSeconds = actual && audit.TotalSeconds > 0 && matched == audit.TotalMatchedFiles
                ? audit.TotalSeconds : audit.Files.Sum(file => file.EstimatedSeconds),
            EarlierRedCaught = redTests.Count(test => test.Limits.Any(entry => entry.LimitMinutes == limitMinutes && entry.Found)),
        };
    }
}
