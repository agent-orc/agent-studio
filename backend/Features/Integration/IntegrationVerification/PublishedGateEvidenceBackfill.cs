using AgentStudio.Git;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-3747: one-time, idempotent repair of <see cref="PublishedGateEvidenceStore"/>.
/// A per-task publication that ran before its push recorded the gate leaves a
/// first-parent commit without an entry, although the card's own pre-develop
/// build gate passed on exactly that commit. The repair adds an entry only
/// from such a receipt: verdict <c>Ok</c>, executed (not reused), expected and
/// tested SHA are the commit, and the commit is on the first-parent line of the
/// published integration branch. Like the inline per-task push, it accepts the
/// test level the gate's own selection chose for that commit (build-only when
/// no test is affected) and records it in the entry. Containment alone never
/// creates evidence.
/// AGT-4744: an entry carries the time its receipt was written. Stamped with
/// the time of the repair, every start re-added hundreds of old receipts as
/// the newest entries; the per-branch bound then dropped them again together
/// with the gates recorded by real pushes (691 entries in four minutes on
/// 6 December 2026, against a bound of 200).
/// </summary>
public sealed class PublishedGateEvidenceBackfill(
    TaskScannerService scanner, GitService git, IHostApplicationLifetime lifetime,
    ILogger<PublishedGateEvidenceBackfill> logger) : IHostedService
{
    private const string GatePrefix = IntegrationGateJournal.PreDevelopBuildGateStep;
    // Start and stop meet under one lock: the started callback can fire on
    // another thread while the host stops, and a repair started after stop
    // would outlive it.
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop;
    private CancellationTokenRegistration _started;
    private Task? _repair;
    private bool _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopped || _stop is not null) return Task.CompletedTask;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            var token = _stop.Token;
            _started = lifetime.ApplicationStarted.Register(() =>
            {
                lock (_gate)
                {
                    if (_stopped || _repair is not null) return;
                    _repair = Task.Run(() => RunRepairAsync(token), token);
                }
            });
        }
        return Task.CompletedTask;
    }

    private async Task RunRepairAsync(CancellationToken token)
    {
        try
        {
            await scanner.WaitForFirstPublicationAsync(token).ConfigureAwait(false);
            RepairAll(token);
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "PublishedGateEvidenceBackfill: stopped before the first index publication");
        }
        catch (Exception ex) { logger.LogWarning(ex, "Published gate evidence backfill failed"); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? stop;
        Task? repair;
        CancellationTokenRegistration started;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            stop = _stop;
            repair = _repair;
            started = _started;
            _stop = null;
        }
        // After _stopped no callback starts a repair; the registration goes too.
        await started.DisposeAsync();
        if (stop is null) return;
        await stop.CancelAsync();
        if (repair is not null)
            try { await repair.WaitAsync(cancellationToken); }
            catch (OperationCanceledException ex)
            {
                SilentCatch.Note(ex, "PublishedGateEvidenceBackfill: stop cancellation");
            }
        stop.Dispose();
    }

    /// <summary>The repair started for this host, or null before the host started or after it stopped first.</summary>
    internal Task? RepairTask
    {
        get { lock (_gate) return _repair; }
    }

    /// <summary>Backfills every card's qualifying receipts; returns the number of entries added.</summary>
    public int RepairAll(CancellationToken cancellationToken = default)
    {
        var added = 0;
        var counts = new RepairCounts();
        foreach (var job in scanner.ScanAllJobsWithArchive())
        {
            if (cancellationToken.IsCancellationRequested) break;
            counts.Card();
            try { added += Repair(job.ProjectName, job.Id, job.FolderPath, job.WatchPath, counts); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Published gate evidence backfill skipped {Folder}", job.FolderPath);
            }
        }
        logger.LogInformation(
            "published-gate-evidence backfill done cards={Cards} receipts={Receipts} added={Added} alreadyRecorded={Recorded} skipped={Skipped}",
            counts.Cards, counts.Receipts, added, counts.Recorded, counts.Unqualified);
        return added;
    }

    private sealed class RepairCounts
    {
        public int Cards { get; private set; }
        public int Receipts { get; private set; }
        public int Recorded { get; private set; }
        public int Unqualified { get; private set; }
        public void Card() => Cards++;
        public void Read(int receipts) => Receipts += receipts;
        public void AlreadyRecorded() => Recorded++;
        public void Skipped() => Unqualified++;
    }

    /// <summary>Backfills one card's qualifying receipts; an entry already recorded for the tree is kept.</summary>
    public int Repair(string project, string jobId, string jobFolderPath, string? watchPath)
        => Repair(project, jobId, jobFolderPath, watchPath, counts: null);

    private int Repair(string project, string jobId, string jobFolderPath, string? watchPath, RepairCounts? counts)
    {
        if (string.IsNullOrWhiteSpace(watchPath)) return 0;
        // AGT-3756: every pre-develop-build-gate-N.log of the card, not only the newest.
        var receipts = PassedReceipts(jobFolderPath);
        counts?.Read(receipts.Count);
        if (receipts.Count == 0) return 0;
        var repoRoot = git.ResolveRepoRootForWatchPath(watchPath);
        if (repoRoot is null
            || string.Equals(Path.GetFullPath(watchPath).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
            return 0;
        var branch = TaskIntegrationBranch.Name(ReviewSubjectStore.Read(jobFolderPath)?.IntegrationBranch,
            fallback: "develop");
        // The pre-develop gate never proves a release-branch tree.
        if (!string.Equals(branch, "develop", StringComparison.OrdinalIgnoreCase)) return 0;
        var tip = git.GetBranchTip(repoRoot, git.HasOriginRemote(repoRoot)
            ? $"refs/remotes/origin/{branch}" : $"refs/heads/{branch}");
        if (!ReviewSubjectStore.IsValidResultSha(tip)) return 0;
        var recorded = PublishedGateEvidenceStore.Read(watchPath);
        var added = 0;
        foreach (var receipt in receipts)
        {
            // AGT-3756: only an exact entry for this publication counts as
            // already recorded. An entry naming the tree under a later
            // published SHA is refused by acceptance and must not hide it.
            if (recorded.Any(entry => string.Equals(entry.TreeSha, receipt.Sha, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.PublishedSha, receipt.Sha, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.GateStep, GatePrefix, StringComparison.Ordinal)
                    && IntegrationVerificationProjection.SameBranch(entry.IntegrationBranch, branch)))
            {
                counts?.AlreadyRecorded();
                continue;
            }
            if (!git.IsOnFirstParentLine(repoRoot, receipt.Sha, tip!))
            {
                counts?.Skipped();
                continue;
            }
            var gateLog = Path.Combine("post-steps", Path.GetFileName(receipt.Path));
            if (!PublishedGateEvidenceStore.Append(watchPath, new PublishedGateEvidence(
                    project, branch, receipt.Sha, GatePrefix, jobId,
                    nameof(BuildTestGateVerdict.Ok), receipt.Reason, receipt.Sha,
                    receipt.WrittenAtUtc, Backfilled: true, GateLog: $"{jobId}/{gateLog.Replace('\\', '/')}",
                    TestLevel: receipt.TestLevel)))
            {
                counts?.Skipped();
                continue;
            }
            added++;
            logger.LogInformation(
                "published-gate-evidence backfilled project={Project} job={JobId} branch={Branch} tree={Tree} level={Level} log={Log}",
                project, jobId, branch, receipt.Sha, receipt.TestLevel, gateLog);
        }
        return added;
    }

    internal sealed record PassedReceipt(string Path, string Sha, string Reason, string TestLevel,
        DateTimeOffset WrittenAtUtc);

    /// <summary>
    /// The card's executed, green pre-develop gate receipts whose expected and
    /// tested SHA agree, at whatever test level the gate's selection chose.
    /// Red, cancelled, reused and malformed receipts, and receipts without a
    /// test-level header, are skipped.
    /// </summary>
    internal static IReadOnlyList<PassedReceipt> PassedReceipts(string jobFolderPath)
    {
        var dir = Path.Combine(jobFolderPath, "post-steps");
        if (!Directory.Exists(dir)) return [];
        var receipts = new List<PassedReceipt>();
        foreach (var path in Directory.GetFiles(dir, $"{GatePrefix}-*.log").Order(StringComparer.Ordinal))
        {
            try
            {
                using var reader = new StreamReader(path);
                var verdictLine = reader.ReadLine() ?? string.Empty;
                var shaLine = reader.ReadLine() ?? string.Empty;
                var reasonLine = reader.ReadLine() ?? string.Empty;
                var provenanceLine = reader.ReadLine() ?? string.Empty;
                var expected = HeaderValue(shaLine, "expectedSha=");
                var tested = HeaderValue(shaLine, "testedSha=");
                if (HeaderValue(verdictLine, "verdict=") != nameof(BuildTestGateVerdict.Ok)
                    || HeaderValue(verdictLine, "failureKind=") != nameof(BuildTestGateFailureKind.None)
                    || HeaderValue(provenanceLine, "verdictSource=") != nameof(GateVerdictSource.Executed)
                    || !ReviewSubjectStore.IsValidResultSha(tested)
                    || !string.Equals(expected, tested, StringComparison.OrdinalIgnoreCase)
                    || !reasonLine.StartsWith("reason=", StringComparison.Ordinal)
                    || TestLevel(reasonLine) is not { } level) continue;
                receipts.Add(new(path, tested!.ToLowerInvariant(), reasonLine["reason=".Length..], level,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero)));
            }
            catch (IOException ex)
            {
                SilentCatch.Note(ex, "PublishedGateEvidenceBackfill: receipt unavailable");
            }
        }
        return receipts;
    }

    /// <summary>The level the gate's own selection ran, or null when the receipt names none.</summary>
    private static string? TestLevel(string reasonLine)
    {
        var level = HeaderValue(reasonLine, "test-level=")?.TrimEnd(';');
        return string.IsNullOrWhiteSpace(level) ? null : level;
    }

    private static string? HeaderValue(string line, string key)
    {
        var start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return null;
        start += key.Length;
        var end = line.IndexOf(' ', start);
        return end < 0 ? line[start..] : line[start..end];
    }
}
