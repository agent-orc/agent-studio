using System.Text.Json;
using AgentStudio.CodeQuality;
using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;

namespace AgentStudio.Review;

/// <summary>
/// Builds the Tests tab of one card (AGT-5863) from stored facts: published Git
/// facts, settled review reports, post-merge runs and the coverage measurement.
/// It starts no Git process and no model call. A Git fact that is not stored
/// yet is queued for the producer and the read reports it is warming.
/// </summary>
public sealed class CardTestsReader(
    GitCardFactReader git,
    TaskListGitProjectionCache projections,
    ProjectSettingsService settings,
    ProjectRegistry projects,
    TaskScannerService scanner,
    IntegrationConflictOwnership conflicts,
    PostMergeRunStore postMerge,
    CodeQualityService quality)
{
    /// <summary>The view, and whether facts are still missing from it.</summary>
    internal (CardTestsView View, GitPublishedFacts? Facts, bool Warming) Read(TaskInfo card)
    {
        var rounds = Rounds(card);
        var facts = TaskGitFactReads.Facts(git, card, settings);
        if (facts is null)
            return (View(CardTestDeliveryStates.None, null, [], rounds, new(CardDevelopStates.NotIntegrated, "", null), NoCoverage), null, true);

        var misses = new List<GitFactWork>();
        var attributed = TaskIntegrationStatusService.AttributedCommits(card);
        var commits = GitCardFactJoins.Facts(attributed, facts, misses);
        // Merging the integration branch brings in other cards' lines.
        if (commits.Any(commit => commit.Parents.Count < 2)) commits.RemoveAll(commit => commit.Parents.Count > 1);
        var head = commits.LastOrDefault()?.Sha;
        var delivery = attributed.Count == 0 ? CardTestDeliveryStates.None
            : head is null ? CardTestDeliveryStates.Unavailable : CardTestDeliveryStates.Ready;

        var changes = AddedLines(facts, commits, misses);
        var files = head is null ? [] : Files(facts, head, changes, misses);
        var (branch, merged, integrated, repairCard) = Integrated(card, facts, head, misses);
        var develop = Develop(card, facts, branch, merged, integrated, repairCard, misses);
        var coverage = Coverage(card, facts, integrated, commits.LastOrDefault(), changes, misses);
        var warming = TaskGitFactReads.Queue(git, card, misses);
        return (View(delivery, head, files, rounds, develop, coverage), facts, warming);
    }

    private static readonly CardTestCoverage NoCoverage = new(false, null, null, false, []);

    private static CardTestsView View(string delivery, string? head, IReadOnlyList<CardTestFile> files,
        IReadOnlyList<CardTestRound> rounds, CardDevelopCheck develop, CardTestCoverage coverage)
        => new(delivery, head, new CardTestTotals(
            files.Sum(file => file.NewTests ?? 0), files.Count(file => file.NewTests > 0),
            files.Sum(file => file.Tests.Count), files.Count,
            coverage.Files.Sum(file => file.CoveredLines), coverage.Files.Sum(file => file.Lines)),
            files, rounds, develop, coverage);

    private CardAddedLines AddedLines(GitPublishedFacts facts, List<GitCommitFact> commits, List<GitFactWork> misses)
    {
        var lines = new CardAddedLines();
        foreach (var commit in commits)
        {
            var id = GitDiffObjectKey.Commit(facts.RepoId, commit).ObjectId;
            var relevant = commit.Files.Any(file => TestDeclarations.KindOf(file.Path) is not null);
            var manifest = relevant ? git.DiffObject(facts, id) : null;
            if (relevant && manifest is null) misses.Add(new GitCommitDiffWork(commit.Sha));
            foreach (var file in commit.Files)
            {
                var patch = manifest is { State: GitDiffObjectManifest.Ready } && TestDeclarations.KindOf(file.Path) is not null
                    ? git.DiffPatches(facts, id, file.Path) : [];
                // A change without a patch section has no changed lines, such as a pure rename.
                lines.Apply(file, patch.Any(part => part.Truncated) || patch.Count == 0 && file.Added + file.Removed > 0
                    ? null : string.Concat(patch.Select(part => part.Patch)));
            }
        }
        return lines;
    }

    private List<CardTestFile> Files(GitPublishedFacts facts, string head, CardAddedLines changes, List<GitFactWork> misses)
    {
        var files = new List<CardTestFile>();
        var missing = new List<string>();
        foreach (var path in changes.Paths.Order(StringComparer.Ordinal))
        {
            if (TestDeclarations.KindOf(path) is not { } kind) continue;
            var content = changes.IsDeleted(path) ? null : git.FileObject(facts, head, path);
            if (content is null && !changes.IsDeleted(path))
            {
                missing.Add(path);
                continue;
            }
            var named = TestDeclarations.IsNamedTestFile(path);
            if (content is null or { ContentHash: GitFileObjectFact.Missing })
            {
                if (named) files.Add(new CardTestFile(path, kind, CardTestFileStates.Deleted, 0, []));
                continue;
            }
            if (content.Truncated)
            {
                if (named) files.Add(new CardTestFile(path, kind, CardTestFileStates.TooLarge, null, []));
                continue;
            }
            var tests = TestDeclarations.Read(path, content.Content);
            if (tests.Count == 0 && !named) continue;
            var known = changes.IsComplete(path);
            var added = known ? changes.NewTests(path, content.Content, tests) : new HashSet<TestDeclaration>();
            files.Add(new CardTestFile(path, kind, known ? CardTestFileStates.Ready : CardTestFileStates.ChangesTooLarge,
                known ? added.Count : null,
                tests.Select(test => new CardTest(test.Name, test.Line, added.Contains(test))).ToList()));
        }
        if (missing.Count > 0) misses.Add(new GitFileObjectsWork(head, missing));
        return files;
    }

    /// <summary>Every settled review attempt, oldest first. The journal has the commands; the grade report outlives it.</summary>
    private static List<CardTestRound> Rounds(TaskInfo card)
    {
        if (string.IsNullOrWhiteSpace(card.FolderPath)) return [];
        var rounds = RemoteReviewSettlementJournal.AttemptIds(card.FolderPath)
            .Select(id => RemoteReviewSettlementJournal.Read(card.FolderPath, id).Entry)
            .OfType<RemoteReviewSettlementEntry>()
            .Select(entry => CardTestRounds.FromReport(entry.AttemptId, entry.Report,
                new DateTimeOffset(DateTime.SpecifyKind(entry.ReceivedAtUtc, DateTimeKind.Utc))))
            .ToList();
        var known = rounds.Select(round => round.AttemptId).ToHashSet(StringComparer.Ordinal);
        rounds.AddRange(TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(card)
            .Where(fact => known.Add(fact.AttemptId)).Select(CardTestRounds.FromGrade));
        return rounds.OrderBy(round => round.FinishedAt).Select((round, index) => round with { Number = index + 1 }).ToList();
    }

    /// <summary>The integration branch, the commit that carries the card on it, and the repair card that published it.</summary>
    private (string Branch, bool Merged, GitCommitFact? Commit, string? RepairCard) Integrated(TaskInfo card, GitPublishedFacts facts,
        string? head, List<GitFactWork> misses)
    {
        var status = projections.ReadCacheOnly([card]).Integration.GetValueOrDefault(card.TaskKey);
        var branch = status?.IntegrationBranch ?? facts.IntegrationBranch;
        LinkedIntegrationConflict? conflict = null;
        try { conflict = conflicts.ForDelivery(card, branch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "CardTestsReader: the repair card of a delivery could not be read");
        }
        var published = conflict is { Publication: { } publication, RepairCardId: not null }
            && conflict.OriginalCardId == card.Id ? publication.Sha : null;
        var sha = published ?? (IntegrationStatuses.IsMerged(status?.Status) ? status!.Sha : null)
            ?? (head is not null && facts.IsContainedIn(head, branch) ? head : null);
        if (sha is null) return (branch, false, null, null);
        return (branch, true, GitCardFactJoins.Facts([sha], facts, misses).FirstOrDefault(),
            published is null ? null : scanner.FindJob(conflict!.RepairCardId!, card.WatchPath)?.Key ?? conflict.RepairCardId);
    }

    private CardDevelopCheck Develop(TaskInfo card, GitPublishedFacts facts, string branch, bool merged,
        GitCommitFact? integrated, string? repairCard, List<GitFactWork> misses)
    {
        if (!merged) return new(CardDevelopStates.NotIntegrated, branch, repairCard);
        var waiting = new CardDevelopCheck(CardDevelopStates.Waiting, branch, repairCard);
        if (integrated is null || projects.FindByStorageLocation(card.WatchPath) is not { } project) return waiting;
        var written = new DateTimeOffset(DateTime.SpecifyKind(integrated.AuthorDateUtc, DateTimeKind.Utc));
        // A check that finished before the commit was written cannot contain it.
        var runs = postMerge.Read(project.Id).Runs
            .Where(run => run.Status is "green" or "red" or "inconclusive" && run.FinishedAtUtc >= written
                && !facts.Catalog.IsMissing(run.TipSha))
            .OrderBy(run => run.StartedAtUtc).ToList();
        // Tips of one branch contain the change from some run on, so a binary search needs few range facts.
        int first = 0, end = runs.Count;
        while (first < end)
        {
            var middle = (first + end) / 2;
            if (Contains(facts, runs[middle].TipSha, integrated.Sha, misses) is not { } contains) return waiting;
            if (contains) end = middle; else first = middle + 1;
        }
        var later = runs.Skip(first).ToList();
        var check = later.FirstOrDefault(run => run.Status != "inconclusive") ?? later.FirstOrDefault();
        return check is null ? waiting : CardTestRounds.FromPostMerge(check, branch, repairCard,
            id => string.Equals(id, card.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, card.Key, StringComparison.OrdinalIgnoreCase));
    }

    private CardTestCoverage Coverage(TaskInfo card, GitPublishedFacts facts, GitCommitFact? integrated,
        GitCommitFact? head, CardAddedLines changes, List<GitFactWork> misses)
    {
        var measured = quality.Coverage(card.ProjectName);
        if (!measured.Measured || measured.CoverageCommit is not { } commit) return NoCoverage;
        var changed = changes.Paths.Where(path => !changes.IsDeleted(path)).ToHashSet(StringComparer.Ordinal);
        var files = measured.Files.Where(file => file.Counts is { Lines.Total: > 0 } && changed.Contains(file.Path))
            .Select(file => new CardFileCoverage(file.Path, file.Counts!.Lines.Covered, file.Counts.Lines.Total,
                file.Counts.Branches.Covered, file.Counts.Branches.Total))
            .OrderByDescending(file => file.Lines - file.CoveredLines).ThenBy(file => file.Path, StringComparer.Ordinal)
            .ToList();
        var older = files.Count > 0 && (integrated is null
            ? !string.Equals(commit, head?.Sha, StringComparison.OrdinalIgnoreCase)
            : Contains(facts, commit, integrated.Sha, misses) == false);
        return new CardTestCoverage(true, commit, measured.MeasuredAtUtc, older, files);
    }

    /// <summary>
    /// Whether <paramref name="tip"/> contains <paramref name="sha"/>: no commit
    /// of <c>sha</c> is missing from it. Null while the facts are not stored yet.
    /// A tip the repository does not have contains nothing.
    /// </summary>
    private static bool? Contains(GitPublishedFacts facts, string tip, string sha, List<GitFactWork> misses)
    {
        if (string.Equals(tip, sha, StringComparison.OrdinalIgnoreCase)) return true;
        if (facts.Catalog.IsMissing(tip)) return false;
        if (facts.Catalog.Commit(tip) is null)
        {
            misses.Add(new GitCommitWork(tip));
            return null;
        }
        if (facts.Catalog.Range(GitCommitRangeKeys.Sha(tip, sha)) is { } range) return range.Count == 0;
        misses.Add(new GitRangeWork(tip, sha));
        return null;
    }
}
