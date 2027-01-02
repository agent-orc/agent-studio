using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5469: every recorded full check of exactly one commit. A run that
/// selected only the suites of the changed files proves no full check, so its
/// green verdict is left out; its red verdict still counts.
/// </summary>
public sealed class FullCheckEvidence(ProjectRegistry projects, PostMergeRunStore postMerge, BatchGateStore batches,
    ReleaseCandidateGate candidates, TaskScannerService scanner, ILogger<FullCheckEvidence> logger)
{
    private static readonly TimeSpan SuiteTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<FullCheckFact>> ReadAsync(string project, string commit, CancellationToken ct)
    {
        var checks = new List<FullCheckFact>();
        void Add(string name, Func<FullCheckFact?> read)
        {
            try { if (read() is { } check) checks.Add(check); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                checks.Add(Unreadable(name, project, commit, exception));
            }
        }
        if (projects.FindByIdOrDisplayName(project) is { } record)
            Add("post-merge run", () => PostMerge(postMerge.Read(record.Id), commit));
        Add("batch gate", () => BatchGate(batches.ListBaseVerdicts(project), commit));
        Add("pre-main test gate", () => PreMain(scanner.ScanAllJobsWithArchive()
            .Where(card => string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .Select(card => card.FolderPath), commit));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SuiteTimeout);
            var suite = await candidates.InspectAsync(project, commit, timeout.Token).ConfigureAwait(false);
            if (suite.Verdict is { Status: "green" or "red" } verdict)
                checks.Add(new("release suite", verdict.Status == "green" ? FullCheckStatus.Green : FullCheckStatus.Red));
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            checks.Add(Unreadable("release suite", project, commit, exception));
        }
        return checks;
    }

    /// <summary>The verification step of the installation's own deploy chain. A red run the operator accepted stays red.</summary>
    internal static FullCheckFact? DeployStep(DeployRecord deploy)
    {
        const string name = "deploy verification";
        var step = (deploy.Steps ?? []).LastOrDefault(step => step.Name is "Full verification" or "verification");
        return step switch
        {
            { Outcome: "succeeded", Note: null or "" } => new(name, FullCheckStatus.Green),
            { Outcome: "failed" } => new(name, FullCheckStatus.Red),
            { Outcome: "succeeded", Note: { } note } when note.StartsWith("Accepted red verification", StringComparison.Ordinal)
                => new(name, FullCheckStatus.Red),
            { Outcome: "running" } => new(name, FullCheckStatus.Unfinished),
            _ => null,
        };
    }

    internal static FullCheckFact? PostMerge(PostMergeProjectState state, string commit)
    {
        PostMergeRunRecord? green = null;
        var red = new List<PostMergeRunRecord>();
        foreach (var run in state.Runs.Where(run => Same(run.TipSha, commit)).OrderBy(run => run.StartedAtUtc))
        {
            if (run.Status == "red") red.Add(run);
            else if (run.Status == "green" && IsFull(run))
            {
                green = run;
                red.RemoveAll(earlier => Repeats(run, earlier));
            }
        }
        if (red.Count > 0) return new(Name(red[^1]), FullCheckStatus.Red);
        if (green is not null) return new(Name(green), FullCheckStatus.Green);
        return state.ActiveRun is { } active && Same(active.TipSha, commit)
            ? new(Name(active), FullCheckStatus.Unfinished) : null;
    }

    internal static FullCheckFact? BatchGate(IEnumerable<BatchGateBaseVerdict> verdicts, string commit)
        => verdicts.Where(verdict => !verdict.Provisional && Same(verdict.BaseSha, commit)
                && (verdict.VerifiedSha is null || Same(verdict.VerifiedSha, commit)))
            .OrderByDescending(verdict => verdict.RecordedAtUtc)
            .Select(verdict => verdict.Outcome switch
            {
                "fail" => new FullCheckFact("batch gate", FullCheckStatus.Red),
                // Both sources record a pass only after the whole routine inventory ran.
                "pass" when verdict.Source is null or BatchGateBaseCheckSources.FullSuite or BatchGateBaseCheckSources.PublishedBatch
                    => new("batch gate", FullCheckStatus.Green),
                _ => null,
            })
            .FirstOrDefault(check => check is not null);

    internal static FullCheckFact? PreMain(IEnumerable<string> taskFolders, string commit)
    {
        const string name = "pre-main test gate";
        FullCheckFact? check = null;
        foreach (var folder in taskFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var receipt = IntegrationGateReceipts.ReadExact(folder, ReleaseCandidateEvidence.PreMainReceiptPrefix, commit);
            if (receipt is { Verdict: BuildTestGateVerdict.Fail, FailureKind: BuildTestGateFailureKind.Code })
                return new(name, FullCheckStatus.Red);
            if (receipt?.Verdict == BuildTestGateVerdict.Ok && SuiteSelectionEvidence.SupportsFullBaseVerdict(receipt.TestSelection))
                check = new(name, FullCheckStatus.Green);
        }
        return check;
    }

    internal static bool IsFull(PostMergeRunRecord run)
        => run.Kind == "nightly" || run.SuiteSelection is { OmittedSuites.Count: 0 };

    /// <summary>
    /// Whether a green run answers a red one: it ran every suite the red run selected.
    /// A merge window never runs a nightly suite and does not list it as omitted.
    /// </summary>
    private static bool Repeats(PostMergeRunRecord green, PostMergeRunRecord red)
        => red.SuiteSelection is not { } selection
            || !selection.SelectedSuites.Except(green.SuiteSelection?.SelectedSuites ?? [], StringComparer.Ordinal).Any();

    private static string Name(PostMergeRunRecord run) => run.Kind == "nightly" ? "nightly post-merge run" : "post-merge run";

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private FullCheckFact Unreadable(string name, string project, string commit, Exception exception)
    {
        logger.LogWarning(exception, "full-check-unreadable check={Check} project={Project} commit={Commit}", name, project, commit);
        return new(name, FullCheckStatus.Unreadable);
    }
}
