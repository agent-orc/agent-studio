using System.Text.Json;

namespace AgentStudio.Runner;

/// <summary>
/// Pure policy for a remote attempt whose detached worker disappeared before it
/// recorded a result (AGT-2870).
///
/// <para>
/// The runner detects the loss while it still holds the attempt identity and the
/// fence, so it publishes the worktree under that attempt's generation-scoped
/// salvage ref and names the ref on the lease release. A release that carries
/// such a ref is the same shape as the AGT-2861 timeout: the work exists and
/// only lacks its finishing round, so it gets one automatic continuation per
/// delivery generation and escalates on a repeat.
/// </para>
///
/// <para>
/// A loss without a salvage ref is not continued and not escalated: there is
/// nothing to continue from, and returning the card to Ready is the behaviour
/// the runner and the liveness monitor already produce for a crashed worker.
/// </para>
/// </summary>
public static class LostWorkerContinuationPolicy
{
    /// <summary>The release outcome a runner reports for a lost detached worker.</summary>
    public const string ReleaseOutcome = "worker-lost";

    /// <summary>Recorded on the timeline entry, the saved intent, and the lane transition.</summary>
    public const string ContinuationReason = "lost-worker-with-salvage";

    public static bool IsLostWorkerRelease(string? outcome)
        => string.Equals(
            (outcome ?? string.Empty).Trim(),
            ReleaseOutcome,
            StringComparison.OrdinalIgnoreCase);

    public static RunTimeoutSalvageAction Decide(
        string? outcome,
        bool hasSalvageCommit,
        int automaticContinuationRoundsUsed)
    {
        if (!IsLostWorkerRelease(outcome)) return RunTimeoutSalvageAction.None;
        if (!hasSalvageCommit) return RunTimeoutSalvageAction.None;

        return Math.Max(0, automaticContinuationRoundsUsed)
               < RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds
            ? RunTimeoutSalvageAction.StartContinuation
            : RunTimeoutSalvageAction.Escalate;
    }

    /// <summary>
    /// The escalation sentence for a repeated worker loss. It names the salvage
    /// so the manual recovery needs no journal reading, and the worker's own
    /// last line when the runner captured one.
    /// </summary>
    public static string ComposeEscalationReason(
        string? crashLine,
        RunSalvageReference? salvage,
        int automaticContinuationRoundsUsed)
    {
        var text = "The remote worker was lost before it recorded a result";
        if (salvage is not null) text += $"; salvaged as {salvage.Describe()}";
        var rounds = Math.Max(0, automaticContinuationRoundsUsed);
        if (rounds > 0)
        {
            text += rounds == 1
                ? "; 1 automatic continuation round was already spent"
                : $"; {rounds} automatic continuation rounds were already spent";
        }
        var line = (crashLine ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length > 300) line = line[..300];
        if (line.Length > 0) text += $"; last worker line: {line}";
        return text + ".";
    }
}

/// <summary>
/// The commit a continuation round starts its worktree from, saved on the card
/// so the next claim can hand it to the runner. Single use: the claim that reads
/// it clears it, because a later round of the same card must not silently start
/// on a stale generation's salvage. A review fix-round base lives until its run
/// completes (<see cref="ContinuationBaseStore.ConsumeForClaim"/>). Integration
/// recovery pins remain until successful integration retires them.
/// </summary>
/// <param name="Ref">Full <c>refs/heads/...</c> name of the salvage ref.</param>
public sealed record ContinuationBaseRecord(
    string Ref,
    string CommitSha,
    string Reason,
    string AttemptId,
    DateTime SavedAtUtc,
    bool RetainUntilIntegrated = false,
    string? RecoveryOperation = null);

/// <summary>
/// File boundary for <see cref="ContinuationBaseRecord"/>
/// (<c>continuation-base.json</c> in the job folder). The file travels with the
/// folder through the lane move, exactly like <c>pending-intent.json</c>.
/// </summary>
public static class ContinuationBaseStore
{
    public const string FileName = "continuation-base.json";
    private static readonly object Sync = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static bool Save(string folderPath, ContinuationBaseRecord record)
    {
        lock (Sync)
        {
            string? temporary = null;
            try
            {
                Directory.CreateDirectory(folderPath);
                var path = Path.Combine(folderPath, FileName);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(record, Json));
                File.Move(temporary, path, overwrite: true);
                return true;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
            finally
            {
                if (temporary is not null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        SilentCatch.Note(exception, "continuation base temporary file cleanup");
                    }
                }
            }
        }
    }

    /// <summary>Ordinary attempt results leave a retained integration delivery in place.</summary>
    public static bool SaveAttemptResult(string folderPath, ContinuationBaseRecord record)
    {
        lock (Sync)
            return Read(folderPath) is { RetainUntilIntegrated: true } || Save(folderPath, record);
    }

    /// <summary>Compare the live base and lane under the same lock used by base writers and consumers.</summary>
    public static bool TrySaveWhen(string folderPath, ContinuationBaseRecord? expected,
        ContinuationBaseRecord replacement, Func<bool> isReady)
    {
        lock (Sync)
        {
            if (!isReady() || Read(folderPath) != expected
                || expected is null && File.Exists(Path.Combine(folderPath, FileName))) return false;
            return Save(folderPath, replacement);
        }
    }

    public static ContinuationBaseRecord? Read(string folderPath)
    {
        lock (Sync)
        try
        {
            var path = Path.Combine(folderPath, FileName);
            if (!File.Exists(path)) return null;
            var record = JsonSerializer.Deserialize<ContinuationBaseRecord>(File.ReadAllText(path), Json);
            return record is null
                   || string.IsNullOrWhiteSpace(record.Ref)
                   || string.IsNullOrWhiteSpace(record.CommitSha)
                ? null
                : record;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the record and removes it in one step.</summary>
    public static ContinuationBaseRecord? Consume(string folderPath)
    {
        lock (Sync)
        {
            var record = Read(folderPath);
            if (record is not null) Clear(folderPath);
            return record;
        }
    }

    /// <summary>
    /// The claim path's read. Every base is single use and cleared by the claim
    /// that reads it, except an outstanding integration delivery or a review
    /// fix round's (AGT-3056). Preparation retries keep the same delivery. A
    /// review base stays until completion; an integration pin stays until the
    /// delivery integrates or a newer delivery explicitly replaces it.
    /// </summary>
    public static ContinuationBaseRecord? ConsumeForClaim(string folderPath)
    {
        lock (Sync)
        {
            var record = Read(folderPath);
            if (record is not null && !record.RetainUntilIntegrated
                && !ReviewFixRoundBase.IsFixRound(record.Reason)) Clear(folderPath);
            return record;
        }
    }

    /// <summary>
    /// Retires a review fix-round base once a run that started from it settled.
    /// A base of any other reason was already consumed by its claim, or belongs
    /// to a round this completion has just opened, and is left alone.
    /// </summary>
    public static void ClearAfterCompletion(string folderPath)
    {
        lock (Sync)
        {
            if (Read(folderPath) is { RetainUntilIntegrated: false } record
                && ReviewFixRoundBase.IsFixRound(record.Reason)) Clear(folderPath);
        }
    }

    internal static void ClearRecoveryOperation(string folderPath, string operation)
    {
        lock (Sync)
            if (Read(folderPath)?.RecoveryOperation == operation)
                File.Delete(Path.Combine(folderPath, FileName));
    }

    public static void Clear(string folderPath)
    {
        lock (Sync)
        try
        {
            var path = Path.Combine(folderPath, FileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A stale base is bounded by its own verification: the runner starts
            // from the integration branch when the ref no longer resolves.
            SilentCatch.Note(exception, $"continuation base could not be cleared in {folderPath}");
        }
    }

    /// <summary>Remove a base only if it is still the record selected for undo.</summary>
    public static bool TryClearWhen(string folderPath, ContinuationBaseRecord expected)
    {
        lock (Sync)
        try
        {
            if (Read(folderPath) != expected) return false;
            File.Delete(Path.Combine(folderPath, FileName));
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SilentCatch.Note(exception, $"continuation base could not be conditionally cleared in {folderPath}");
            return false;
        }
    }
}
