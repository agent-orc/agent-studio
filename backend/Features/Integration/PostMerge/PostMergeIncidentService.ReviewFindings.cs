using System.Text.RegularExpressions;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5621: a settled review that found the integration branch red opens the repair without
/// waiting for a post-merge run. Quarantines and the develop stop stay with the post-merge run.
/// </summary>
public sealed partial class PostMergeIncidentService
{
    [GeneratedRegex(@"^(?<name>[A-Za-z_][\w.+`]*)\(")]
    private static partial Regex DotNetTheoryCase();

    /// <summary>
    /// Opens one repair card per finding for its named tests, or adds the review to the repair that
    /// already names them. Repeating a call has no further effect, so a caller may retry a failure.
    /// Throws an <see cref="IOException"/> when the integration branch cannot be read.
    /// </summary>
    public void ReportReviewFindings(ProjectRecord project, string reviewAttemptId, string? taskKey,
        IReadOnlyList<IntegrationBranchRedFinding> findings, CancellationToken ct = default)
    {
        foreach (var finding in findings)
        {
            var tests = finding.FailingTests.Select(TestIdentity).Distinct(StringComparer.Ordinal).ToArray();
            if (tests.Length == 0) continue;
            var evidence = new PostMergeReviewEvidence(reviewAttemptId, taskKey, finding.Command,
                finding.BaselineSha ?? "", tests, _clock.GetUtcNow());
            // This can fetch, so it runs before the incident lock.
            var onBranch = _history?.IsPublished(project, evidence.ComparedSha, ct) == true;
            lock (_gate) ReportReviewFinding(project, evidence, onBranch);
        }
    }

    /// <summary>
    /// Closes the incidents that only reviews reported once their repair card is settled. Such an
    /// incident may never see a post-merge run, so its card is the only signal that is certain to come.
    /// </summary>
    public void CloseCompletedReviewIncidents(ProjectRecord project)
    {
        lock (_gate)
        {
            // The board can be unread after a restart, so a card that is not found proves nothing here.
            CloseReviewIncidents(project, item =>
                _scanner.FindJob(item.RepairCardId, project.StorageLocation) is { } card
                && MonolithTransitionAdapter.ReviewIncidentClosesWithRepair(card.State));
        }
    }

    private void CloseReviewIncidents(ProjectRecord project, Func<PostMergeIncident, bool> settled)
    {
        var closing = (_store.Read(project.Id).Incidents ?? [])
            .Where(item => item.ResolvedAtUtc is null && OnlyReviewed(item) && settled(item)).ToArray();
        if (closing.Length == 0) return;
        var now = _clock.GetUtcNow();
        _store.UpdateIncidents(project.Id, items => items.Select(item => item.ResolvedAtUtc is null
            && closing.Any(closed => SameIncident(closed, item)) ? item with { ResolvedAtUtc = now } : item).ToArray());
        foreach (var incident in closing)
            _logger.LogInformation("Review incident {Fingerprint} for {Project} closed with its repair card {Card}",
                incident.Fingerprint, project.Id, incident.RepairCardId);
    }

    private void ReportReviewFinding(ProjectRecord project, PostMergeReviewEvidence evidence, bool onBranch)
    {
        // Reviews settle after the first board scan, so a card that is missing here is gone.
        CloseReviewIncidents(project, item => MonolithTransitionAdapter.ReviewIncidentClosesWithRepair(
            _scanner.FindJob(item.RepairCardId, project.StorageLocation)?.State));
        var state = _store.Read(project.Id);
        var incidents = state.Incidents ?? [];
        var quarantined = ActiveQuarantines(project).Select(entry => TestIdentity(entry.Test)).ToHashSet(StringComparer.Ordinal);
        var repairs = OpenRepairCards(project);
        var open = new List<string>();
        var known = new List<(string Test, string Card)>();
        foreach (var test in evidence.Tests)
        {
            var card = incidents.FirstOrDefault(item => item.ResolvedAtUtc is null && Names(item, test))?.RepairCardId
                ?? repairs.FirstOrDefault(repair => Names(repair, test)).Card?.Id;
            var decision = MonolithTransitionAdapter.ReviewRedTest(new(
                AlreadyRecorded: incidents.Any(item => item.ReviewEvidence.Any(prior =>
                    prior.ReviewAttemptId == evidence.ReviewAttemptId && prior.Tests.Contains(test, StringComparer.Ordinal))),
                ComparedCommitOnIntegrationBranch: onBranch,
                NamedByOpenRepair: card is not null,
                Quarantined: quarantined.Contains(test),
                PassedOnLaterTip: onBranch && PassedOnLaterTip(project, state, test, evidence),
                RepairedAfterComparison: onBranch && RepairedAfterComparison(project, incidents, test, evidence.ComparedSha)));
            if (decision.Action == ReviewRedTestAction.OpenRepair) open.Add(test);
            else if (decision.Action == ReviewRedTestAction.AddEvidence) known.Add((test, card!));
            _logger.LogInformation("Review {Review} of {Project} found {Test} red at {Commit}: {Action}. {Reason}",
                evidence.ReviewAttemptId, project.Id, test, evidence.ComparedSha, decision.Action, decision.Reason);
        }
        foreach (var group in known.GroupBy(item => item.Card, StringComparer.Ordinal))
            AddReviewEvidence(project, group.Key, evidence with { Tests = group.Select(item => item.Test).ToArray() });
        if (open.Count == 0) return;

        var repair = evidence with { Tests = open };
        var cardId = CreateTestRepair(project, "",
            open.Count == 1 ? TestRepairTitle(open[0]) : $"Repair {open.Count} red tests: {open[0]} and others",
            SystemPrincipal, MonolithTransitionAdapter.RedRepairCreationLane, ReviewBrief(project, repair));
        _states.SetOrderInLane(cardId, project.StorageLocation, 0);
        // An interruption before this write leaves an open card that names the tests. The retry links it.
        _store.UpdateIncidents(project.Id, items => [.. items, ReviewIncident(cardId, repair)]);
    }

    private void AddReviewEvidence(ProjectRecord project, string cardId, PostMergeReviewEvidence evidence)
    {
        var card = _scanner.FindJob(cardId, project.StorageLocation);
        // A settled card keeps its text; the open incident of a post-merge run still takes the evidence.
        if (card is not null && !MonolithTransitionAdapter.ReviewIncidentClosesWithRepair(card.State)
            && !ReadBrief(card).Contains(ReviewFacts(evidence), StringComparison.Ordinal)
            && !_mutations.AppendContinuationNote(cardId, "# A review found these tests red\n\n" + ReviewFacts(evidence),
                project.StorageLocation))
            throw new InvalidOperationException("The open repair card could not receive the review evidence.");
        _store.UpdateIncidents(project.Id, items =>
        {
            var named = new HashSet<string>(StringComparer.Ordinal);
            var updated = items.Select(item =>
            {
                if (item.ResolvedAtUtc is not null || item.RepairCardId != cardId) return item;
                var own = evidence.Tests.Where(test => Names(item, test)).ToArray();
                if (own.Length == 0) return item;
                named.UnionWith(own);
                return item with { ReviewEvidence = [.. item.ReviewEvidence, evidence with { Tests = own }] };
            }).ToList();
            var unlinked = evidence.Tests.Where(test => !named.Contains(test)).ToArray();
            if (unlinked.Length > 0) updated.Add(ReviewIncident(cardId, evidence with { Tests = unlinked }));
            return updated;
        });
    }

    private static PostMergeIncident ReviewIncident(string cardId, PostMergeReviewEvidence evidence)
        => new(Digest("review\n" + evidence.Command + "\n" + string.Join("\n", evidence.Tests))[..16], cardId,
            nameof(RedDevelopRepairAction.FixForward), evidence.RecordedAtUtc, null, null, evidence.Tests, [])
        {
            SourceReviewAttemptId = evidence.ReviewAttemptId,
            ReviewEvidence = [evidence],
        };

    /// <summary>A review opened the incident and no post-merge receipt has joined it.</summary>
    private static bool OnlyReviewed(PostMergeIncident incident)
        => incident.SourceReviewAttemptId is not null && incident.LatestEvidenceRunId is null;

    private static bool SameIncident(PostMergeIncident first, PostMergeIncident second)
        => first.Fingerprint == second.Fingerprint && first.TestId == second.TestId
            && first.RepairCardId == second.RepairCardId && first.FirstRedAtUtc == second.FirstRedAtUtc;

    private static bool Names(PostMergeIncident incident, string test)
        => incident.TestId is { } id ? TestIdentity(id) == test
            : incident.FailingTests.Any(name => TestIdentity(name) == test);

    private static bool Names((TaskInfo Card, string Brief) repair, string test)
        => repair.Card.Title == TestRepairTitle(test)
            || repair.Brief.Split('\n').Select(line => line.Trim()).Any(line => line.StartsWith("- ", StringComparison.Ordinal)
                && (TestIdentity(line[2..]) == test || line.StartsWith("- " + test + ": ", StringComparison.Ordinal)));

    private (TaskInfo Card, string Brief)[] OpenRepairCards(ProjectRecord project)
        => _scanner.ScanAllJobsWithArchive().Where(card => card.ProjectName == project.DisplayName
                && card.CreationSource == HumanReviewEscalationCategories.PostMergeRepairCreationSource
                && !MonolithTransitionAdapter.ReviewIncidentClosesWithRepair(card.State)
                && !_guardian.IsWithdrawnDraft(project.Id, card.Id))
            .Select(card => (card, ReadBrief(card))).ToArray();

    private static string ReadBrief(TaskInfo card)
    {
        var path = Path.Combine(card.FolderPath, "prompt.md");
        return File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
    }

    /// <summary>
    /// A post-merge receipt names a theory by its method, a review report can name one case of it.
    /// Both are the same test for a repair. Other names, such as Vitest titles, stay as they are.
    /// </summary>
    private static string TestIdentity(string test)
        => DotNetTheoryCase().Match(test) is { Success: true } theory ? theory.Groups["name"].Value : test;

    /// <summary>
    /// The newest conclusive run that measured the test after the compared commit decides. The branch
    /// only moves forward, so a few recent runs are enough; each one costs a Git call.
    /// </summary>
    private bool PassedOnLaterTip(ProjectRecord project, PostMergeProjectState state, string test,
        PostMergeReviewEvidence evidence)
        => state.Runs.Where(run => run.Status is "green" or "red")
            .OrderByDescending(run => run.FinishedAtUtc)
            .Select(run => (run.TipSha, Result: ReviewedTestResult(run, test, evidence.Command)))
            .Where(run => run.Result is RedTestResult.Pass or RedTestResult.Fail)
            .Take(5)
            .FirstOrDefault(run => Contains(project, run.TipSha, evidence.ComparedSha))
            .Result == RedTestResult.Pass;

    private bool PassedSinceReviews(ProjectRecord project, PostMergeIncident incident, PostMergeRunRecord run)
        => incident.ReviewEvidence.All(evidence => evidence.Tests.All(test =>
                ReviewedTestResult(run, test, evidence.Command) == RedTestResult.Pass)
            && Contains(project, run.TipSha, evidence.ComparedSha));

    /// <summary>A run's result for a test that a review measured with <paramref name="command"/>; null when not covered.</summary>
    private static RedTestResult? ReviewedTestResult(PostMergeRunRecord run, string test, string command)
    {
        if (run.HasMissingEnvelopeEvidence() || PostMergeEnvironmentFault.CanaryFailed(run)) return null;
        if (run.TestVerdicts?.Any(item => item.Test == test) != true
            && run.Failure?.FailingTests.Contains(test, StringComparer.Ordinal) == true) return RedTestResult.Fail;
        var suite = run.SuiteSelection?.SuiteCommands.FirstOrDefault(pair => SameCommand(pair.Value, command)).Key;
        if (MeasuredResult(run, test, suite) is { } measured) return measured;
        var verdicts = run.Verdicts.Where(verdict => SameCommand(verdict.Command, command)).ToArray();
        return verdicts.Length > 0 && verdicts.All(verdict => verdict.ExitCode == 0) ? RedTestResult.Pass : null;
    }

    // The finding's command has lost its shell wrapper and its outer quotes.
    private static bool SameCommand(string first, string second)
        => first.Trim().Trim('"', '\'') == second.Trim().Trim('"', '\'');

    /// <summary>
    /// Reviews that started before a repair was published still compare with the old commit. Their red
    /// result describes the state that the repair has already changed.
    /// </summary>
    private bool RepairedAfterComparison(ProjectRecord project, IReadOnlyList<PostMergeIncident> incidents,
        string test, string comparedSha)
        => incidents.Where(item => item.ResolvedAtUtc is not null && Names(item, test))
            .Select(item => _scanner.FindJob(item.RepairCardId, project.StorageLocation))
            .Any(card => card is not null && IntegrationVerificationStore.Read(card.FolderPath) is { Sha: { } repair }
                && _history?.Contains(project, comparedSha, repair) == false);

    private bool Contains(ProjectRecord project, string tip, string commit)
        => _history?.Contains(project, tip, commit) == true;

    /// <summary>
    /// The review facts of a repair brief and of an evidence note. The exact text also tells a retry
    /// that a card already has this evidence.
    /// </summary>
    private static string ReviewFacts(PostMergeReviewEvidence evidence)
        => $"Review: {evidence.ReviewAttemptId}{(evidence.TaskKey is { Length: > 0 } key ? $" of {key}" : "")}\n"
            + $"Command: `{evidence.Command}`\nCompared commit: {evidence.ComparedSha}\nFailing tests:\n"
            + string.Join("\n", evidence.Tests.Select(test => "- " + test));

    private CardBrief ReviewBrief(ProjectRecord project, PostMergeReviewEvidence evidence)
    {
        var branch = _history?.Branch(project) ?? "develop";
        var subject = evidence.Tests.Count == 1 ? $"test {evidence.Tests[0]}" : $"{evidence.Tests.Count} tests";
        return new CardBrief(
            Summary: $"Review {evidence.ReviewAttemptId} found {subject} of project {project.DisplayName} red on {branch} "
                + $"at {evidence.ComparedSha}, without the reviewed change. This card repairs the named tests, or ends "
                + "without a change when they pass on the current tip. New evidence for the same tests is appended to this card.",
            Goal: $"The named tests pass on the current tip of {branch}.",
            Why: ReviewFacts(evidence) + "\n\nThe review ran the command on the compared commit, without the reviewed change, "
                + "and the tests failed there too. No post-merge run has confirmed or attributed the failure.",
            Do: $"1. Repeat the named tests on the current tip of {branch}. When all of them pass, end without a change and name the tested commit.\n"
                + "2. Otherwise fix the failing tests and deliver through the normal review and integration pipeline.",
            NotInThisCard: "Other failing tests; each keeps its own repair card. "
                + "Quarantine and a stop of the integration branch are decided by a post-merge run.",
            Acceptance: $"- The tests listed under Why pass on {branch}.\n"
                + "- A change is delivered through the normal review and integration pipeline, "
                + "or the result says on which commit the tests already passed.");
    }
}
