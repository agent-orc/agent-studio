using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.Integration;

/// <summary>Durable custody state for a merge and its rollback obligation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationGatePhase>))]
public enum IntegrationGatePhase
{
    GateRunning,
    RollbackRequired,
    RollbackCompleted,
}

/// <summary>
/// One durable record of unsettled integration branch custody (AGT-2849, AGT-4114).
///
/// <para>
/// The pre-develop build gate is the only step that publishes a commit before it
/// is verified: the merge is created first, and only the gate decides whether it
/// stays or is rolled back. A process that dies inside that window leaves an
/// un-gated merge on the integration branch with nobody left to judge it. This
/// entry is what the next process reads to find that merge again.
/// </para>
/// </summary>
public sealed record IntegrationGateJournalEntry
{
    public string Project { get; init; } = string.Empty;
    public string JobId { get; init; } = string.Empty;

    /// <summary>The registered project checkout, never the integration worktree: the worktree slot is recreated per integration.</summary>
    public string RepoRoot { get; init; } = string.Empty;

    public string IntegrationBranch { get; init; } = "develop";

    /// <summary>
    /// The exact rollback anchor observed before the merge ran. The local branch
    /// tip when it existed, otherwise the <c>origin/&lt;branch&gt;</c> tip the
    /// merge recreated the branch from.
    /// </summary>
    public string? PreMergeTip { get; init; }

    /// <summary>The merge result under gate, or null while the merge itself had not returned yet.</summary>
    public string? GatedSha { get; init; }
    public string? DeliverySha { get; init; }
    public string? BackendGuardTree { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>A red verdict retains custody until reset and its completion record succeed.</summary>
    public IntegrationGatePhase Phase { get; init; }

    /// <summary>
    /// Identifies the invocation that opened this entry. A folder that changed
    /// lanes while the gate ran can hold a newer attempt's entry; only the owner
    /// clears its own record.
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>Gate-evidence prefix the verdict for <see cref="GatedSha"/> is written under.</summary>
    public IntegrationGateHandoff? Handoff { get; init; }

    public string Step { get; init; } = IntegrationGateJournal.PreDevelopBuildGateStep;
}

/// <summary>
/// Reads and writes the in-flight gate record of one job folder
/// (<c>post-steps/integration-gate.inflight.json</c>).
///
/// <para>
/// It lives next to the numbered gate-evidence logs because it answers the same
/// question in the other direction: the logs say which subject reached a
/// verdict, this file says which subject was promised one. An entry that is
/// still present when a process starts is by definition an interrupted run -
/// a green verdict clears it, while rollback retains it until reset is recorded.
/// </para>
/// </summary>
public static class IntegrationGateJournal
{
    public const string PreDevelopBuildGateStep = "pre-develop-build-gate";
    private const string FileName = "integration-gate.inflight.json";
    private static readonly Lock Gate = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string PathFor(string jobFolderPath)
        => Path.Combine(jobFolderPath, "post-steps", FileName);

    /// <summary>
    /// Records that a gate is about to take responsibility for the integration
    /// branch. A failed durable write refuses the merge before it can move a ref.
    /// </summary>
    public static void Open(string jobFolderPath, IntegrationGateJournalEntry entry)
    {
        lock (Gate) Write(jobFolderPath, entry with
        {
            DeliverySha = entry.DeliverySha ?? ReviewSubjectStore.Read(jobFolderPath)?.ResultSha,
        });
    }

    /// <summary>
    /// Completes the entry with the merge result the gate will judge. No-op when
    /// no entry is open, so a caller never resurrects a cleared journal.
    /// </summary>
    public static void RecordMergeResult(string jobFolderPath, string? gatedSha, string? preMergeTip,
        string? backendGuardTree = null)
    {
        lock (Gate)
        {
            if (Read(jobFolderPath) is not { } entry) return;
            Write(jobFolderPath, entry with
            {
                GatedSha = string.IsNullOrWhiteSpace(gatedSha) ? entry.GatedSha : gatedSha,
                PreMergeTip = string.IsNullOrWhiteSpace(preMergeTip) ? entry.PreMergeTip : preMergeTip,
                BackendGuardTree = backendGuardTree ?? entry.BackendGuardTree,
            });
        }
    }

    internal static void RecordHandoff(string jobFolderPath, string owner, IntegrationGateHandoff handoff)
    {
        lock (Gate)
        {
            if (Read(jobFolderPath) is not { } entry || entry.Owner != owner)
                throw new IOException("Integration gate journal ownership changed before handoff.");
            Write(jobFolderPath, entry with { Handoff = handoff });
        }
    }

    public static IntegrationGateJournalEntry? Read(string jobFolderPath)
    {
        lock (Gate)
        try
        {
            var path = PathFor(jobFolderPath);
            if (!File.Exists(path)) return null;
            var entry = JsonSerializer.Deserialize<IntegrationGateJournalEntry>(
                File.ReadAllText(path),
                Json);
            return string.IsNullOrWhiteSpace(entry?.RepoRoot) ? null : entry;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "IntegrationGateJournal: a corrupt in-flight record is ignored");
            return null;
        }
    }

    public static void RequireRollbackOwned(string jobFolderPath, string? owner)
        => RecordPhaseOwned(jobFolderPath, owner, IntegrationGatePhase.RollbackRequired);

    public static void CompleteRollbackOwned(string jobFolderPath, string? owner)
        => RecordPhaseOwned(jobFolderPath, owner, IntegrationGatePhase.RollbackCompleted);

    private static void RecordPhaseOwned(string jobFolderPath, string? owner, IntegrationGatePhase phase)
    {
        lock (Gate)
        {
            if (Read(jobFolderPath) is not { } entry || entry.Owner != owner) return;
            Write(jobFolderPath, entry with { Phase = phase });
        }
    }

    /// <summary>Clears settled custody, or an invocation that never created a merge.</summary>
    public static void Clear(string jobFolderPath)
    {
        lock (Gate)
        try
        {
            if (Read(jobFolderPath)?.Phase == IntegrationGatePhase.RollbackRequired) return;
            var path = PathFor(jobFolderPath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "IntegrationGateJournal: clearing the in-flight record is best-effort");
        }
    }

    /// <summary>
    /// Clears the entry only while it still belongs to <paramref name="owner"/>.
    /// An entry another invocation opened since then is its in-flight record.
    /// </summary>
    public static void ClearOwned(string jobFolderPath, string? owner)
        => ClearOwned(jobFolderPath, owner, null);

    internal static void ClearOwned(string jobFolderPath, string? owner, Action? afterOwnerRead)
    {
        lock (Gate)
            if (Read(jobFolderPath)?.Owner == owner)
            {
                afterOwnerRead?.Invoke();
                Clear(jobFolderPath);
            }
    }

    private static void Write(string jobFolderPath, IntegrationGateJournalEntry entry)
    {
        var path = PathFor(jobFolderPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Publish a complete, flushed replacement. A failed write leaves
            // the previous custody record intact and propagates to the caller.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, Json));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
