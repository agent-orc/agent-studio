using System.Collections.Concurrent;

namespace AgentStudio.Git;

public partial class GitService
{
    private static readonly ConcurrentDictionary<string, object> CheckoutIntegrityLocks = new();
    // One full check at a time over all repositories. Taken inside the lock of
    // one common directory and only around fsck itself, never around a repair.
    private static readonly SemaphoreSlim FullCheckGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CheckoutIntegrityState> _checkoutIntegrity = new();
    private readonly TimeProvider _integrityClock;
    public const string CheckoutDamagePrefix = "Server checkout damaged";

    /// <summary>
    /// Checks the shared object store, including the unpublished integration refs.
    /// Every call searches for empty loose objects. The full <c>git fsck</c> runs
    /// only when <see cref="CheckoutIntegritySchedule"/> names a reason. After a
    /// failed repair, calls return the recorded damage until its pause ends.
    /// Repair only quarantines empty loose objects and imports objects from origin.
    /// No local ref or working file is changed.
    /// </summary>
    internal string? RepairCheckoutIntegrity(string root, CancellationToken ct = default, Action<string>? observedDamage = null)
    {
        if (GitRefFiles.CommonDirectory(root) is not { } common) return null;
        lock (CheckoutIntegrityLocks.GetOrAdd(common, _ => new object()))
        {
            ct.ThrowIfCancellationRequested();
            var detail = $"{CheckoutDamagePrefix} at {common}";
            var state = _checkoutIntegrity.GetOrAdd(common, _ => new CheckoutIntegrityState());
            string[] empty = [];
            var repairing = false;
            try
            {
                var objects = Path.Combine(common, "objects");
                empty = Directory.EnumerateDirectories(objects)
                    .Where(directory => Path.GetFileName(directory) is { Length: 2 } prefix && prefix.All(Uri.IsHexDigit))
                    .SelectMany(directory => Directory.EnumerateFiles(directory))
                    .Where(file => Path.GetFileName(file) is { Length: 38 or 62 } suffix
                        && suffix.All(Uri.IsHexDigit) && new FileInfo(file).Length == 0)
                    .ToArray();
                if (CheckoutIntegritySchedule.RepairPaused(
                        state.FailedRepairs,
                        state.LastRepairFailure is { } failed ? _integrityClock.GetElapsedTime(failed) : null,
                        state.HasNewDamage(common, empty)))
                    return state.RecordedDamage;
                var reason = CheckoutIntegritySchedule.FullCheckReason(
                    empty.Length > 0, state.Damaged,
                    state.LastSuccess is { } last ? _integrityClock.GetElapsedTime(last) : null,
                    GitObjectDamageReports.Count(common) != state.CoveredReports);
                if (reason is null) return null;
                state.RepairStarted();
                var (output, error, code) = RunFullCheck(root, common, reason, state, ct);
                if (code == 0 && empty.Length == 0)
                {
                    state.Healthy();
                    return null;
                }
                // Until a full check succeeds again, the next call repeats it when
                // the repair below is cancelled, and waits for a pause when it fails.
                state.Damaged = true;
                repairing = true;
                detail += $": {output.Trim()} {error.Trim()}";
                if (empty.Length > 0)
                    detail += " Empty objects: " + string.Join(", ", empty.Select(file =>
                        Path.GetFileName(Path.GetDirectoryName(file)) + Path.GetFileName(file)));
                observedDamage?.Invoke(detail);

                var quarantine = Path.Combine(common, "studio-damaged-objects");
                foreach (var file in empty)
                {
                    ct.ThrowIfCancellationRequested();
                    if (new FileInfo(file).Length != 0) continue;
                    Directory.CreateDirectory(quarantine);
                    var sha = Path.GetFileName(Path.GetDirectoryName(file)) + Path.GetFileName(file);
                    File.Move(file, Path.Combine(quarantine, sha + "-" + Guid.NewGuid().ToString("N")));
                }

                // Re-fetch without negotiating against the damaged local objects
                // or updating any tracking or local branch refs.
                if (HasRemote(root, "origin"))
                {
                    var (refs, listError, listCode) = RunGitArgs(root, ct, "ls-remote", "--refs", "origin");
                    ct.ThrowIfCancellationRequested();
                    if (listCode != 0)
                        detail += " Recovery ref listing: " + listError.Trim();
                    else
                    {
                        var names = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .Select(line => line.Split('\t'))
                            .Where(parts => parts.Length == 2 && GitRefFiles.IsPlainRefName(parts[1].Trim()))
                            .Select(parts => parts[1].Trim()).ToArray();
                        if (names.Length > 0)
                        {
                            var (fetchCode, _, fetchError, _) = FetchWithCatchUpBudget(root, ct,
                                ["fetch", "--refetch", "--no-tags", "--no-prune", "--no-auto-maintenance", "--no-write-fetch-head", "--refmap=",
                                    "origin", .. names]);
                            if (fetchCode != 0) detail += " Recovery fetch: " + fetchError.Trim();
                        }
                    }
                }

                var (remaining, remainingError, verified) = RunFullCheck(root, common, "after-repair", state, ct);
                if (verified == 0)
                {
                    state.Healthy();
                    _logger.LogWarning("{Damage}; repaired from origin", detail);
                    return null;
                }
                return RepairFailed(" Remaining damage: " + remaining.Trim() + " " + remainingError.Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                state.Damaged = true;
                // An unreadable object store stops the call before any check or fetch.
                return repairing ? RepairFailed(" Repair failed: " + ex.Message) : detail + " Repair failed: " + ex.Message;
            }

            string RepairFailed(string cause)
            {
                detail += cause;
                state.RepairFailed(common, detail, empty.Where(File.Exists), _integrityClock.GetTimestamp());
                _logger.LogWarning(
                    "checkout-repair-failed repository={Repository} failures={Failures} nextAttemptInMinutes={Minutes}",
                    common, state.FailedRepairs, CheckoutIntegritySchedule.RepairPause(state.FailedRepairs).TotalMinutes);
                return detail;
            }
        }
    }

    /// <summary>Runs one full check, logs it and records its success in <paramref name="state"/>.</summary>
    private (string Out, string Err, int Code) RunFullCheck(
        string root, string common, string reason, CheckoutIntegrityState state, CancellationToken ct)
    {
        var remembersUnknown = CheckoutIntegritySchedule.RemembersUnknownObjects(reason);
        if (!remembersUnknown) GitObjectDamageReports.ForgetUnknown(common);
        var cause = reason == "git-error" ? GitObjectDamageReports.FirstAfter(common, state.CoveredReports) : null;
        FullCheckGate.Wait(ct);
        var started = _integrityClock.GetTimestamp();
        var outcome = "error";
        try
        {
            // Read before the check: a report that arrives while it runs is not covered.
            var reports = GitObjectDamageReports.Count(common);
            var result = RunGitArgs(root, ct, "fsck", "--connectivity-only", "--no-dangling");
            outcome = ct.IsCancellationRequested ? "cancelled" : result.Code == 0 ? "passed" : "failed";
            ct.ThrowIfCancellationRequested();
            state.CheckedReports = reports;
            if (result.Code != 0)
                GitObjectDamageReports.ForgetUnknown(common);
            else
            {
                if (remembersUnknown) GitObjectDamageReports.RememberUnknown(common, state.CoveredReports, reports);
                state.LastSuccess = _integrityClock.GetTimestamp();
                state.CoveredReports = reports;
                state.Damaged = false;
            }
            return result;
        }
        finally
        {
            FullCheckGate.Release();
            _logger.LogInformation(
                "checkout-full-check repository={Repository} reason={Reason} durationMs={DurationMs} result={Result} command={Command} object={ObjectId}",
                common, reason, (long)_integrityClock.GetElapsedTime(started).TotalMilliseconds, outcome,
                cause?.Command ?? "none", cause?.ObjectId ?? "none");
        }
    }

    internal static bool IsCheckoutDamage(string? detail)
        => detail?.StartsWith(CheckoutDamagePrefix, StringComparison.Ordinal) == true;
}
