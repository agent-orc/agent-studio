using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Security;

/// <summary>
/// Last good copies of <c>access-state.json</c> and the start with one of them
/// when the file is damaged (AGT-5348). On 2026-12-22 a power loss left the file
/// with 0 bytes and the API crashed at every start until it was restored by hand
/// from a backup two days old.
///
/// <para>A copy <c>access-state.good-&lt;UTC&gt;.json</c> is written next to the file
/// with the same owner-only mode, at most once per hour and for a bounded number
/// of copies. When the file is empty or not readable, it is kept as
/// <c>access-state.json.damaged-&lt;UTC&gt;</c>, the newest readable copy is loaded,
/// every session and approval of the copy that is older than the damaged file is
/// ended, the restore is audited, and <c>recovery-notice.access-state.json</c>
/// raises a Needs you item (<see cref="AccessStateRecoveryFactSource"/>). Without a
/// readable copy nothing is written and the load fails with
/// <see cref="AccessStateUnrecoverableException"/>.</para>
/// </summary>
public sealed partial class AccessSecurityStore
{
    internal const string StateCopyPrefix = "access-state.good-";
    internal const string DamagedStateMarker = ".damaged-";
    internal const string RecoveryNoticeFileName = "recovery-notice.access-state.json";
    internal const string StateRestoredReason = "access state restored from a copy";
    private const string CopyStampFormat = "yyyyMMdd'T'HHmmssfff'Z'";
    private const int DefaultStateCopies = 24;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Test seam: a failure thrown before every write of the live state file.</summary>
    internal Func<Exception?>? StateWriteFailureForTests { get; set; }

    private int StateCopiesKept => Math.Clamp(_configuration.GetValue("Security:StateCopies:Keep", DefaultStateCopies), 1, 168);

    /// <summary>
    /// Checks the state file before the host accepts requests and starts with the
    /// newest good copy when it is damaged. Throws
    /// <see cref="AccessStateUnrecoverableException"/> when no good copy exists.
    /// A missing file is a new installation and is left alone.
    /// </summary>
    public void RecoverDamagedStateAtStart()
    {
        lock (_gate)
        {
            if (_state is null && File.Exists(StatePath)) StateLocked();
        }
    }

    /// <summary>The last restore from a copy, until the next one replaces it.</summary>
    public AccessStateRecoveryNotice? LastStateRecovery
    {
        get
        {
            var path = Path.Combine(SecurityFolder, RecoveryNoticeFileName);
            try { return File.Exists(path) ? JsonSerializer.Deserialize<AccessStateRecoveryNotice>(File.ReadAllBytes(path), Json) : null; }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "access-state-recovery-notice-unreadable {Path}", path);
                return null;
            }
        }
    }

    private void WriteStateFile(string path, byte[] content)
    {
        if (StateWriteFailureForTests?.Invoke() is { } failure) throw failure;
        WriteOwnerOnly(path, content);
    }

    /// <summary>A durable owner-only file in the security folder: a copy, a migration snapshot, a notice.</summary>
    private static void WriteOwnerOnly(string path, byte[] content) => DurableFile.WriteAllBytes(path, content, OwnerOnlyFile);

    /// <summary>The copies next to the state file, newest first.</summary>
    internal static IReadOnlyList<(string Path, DateTime TakenAt)> StateCopies(string securityFolder)
    {
        if (!Directory.Exists(securityFolder)) return [];
        return Directory.EnumerateFiles(securityFolder, StateCopyPrefix + "*.json")
            .Select(path => (Path: path, Stamp: System.IO.Path.GetFileNameWithoutExtension(path)[StateCopyPrefix.Length..]))
            .Select(copy => (copy.Path, Ok: DateTime.TryParseExact(copy.Stamp, CopyStampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var takenAt), TakenAt: takenAt))
            .Where(copy => copy.Ok)
            .OrderByDescending(copy => copy.TakenAt)
            .Select(copy => (copy.Path, copy.TakenAt))
            .ToList();
    }

    /// <summary>
    /// Writes <paramref name="persisted"/>, the bytes just saved as the live state,
    /// as a new copy when the newest copy is an hour old, and removes copies past
    /// the bound. A failure here leaves the saved state in place and is logged.
    /// </summary>
    private void KeepLastGoodCopyLocked(byte[] persisted)
    {
        try
        {
            var now = Now;
            var copies = StateCopies(SecurityFolder);
            if (!AccessStateRecoveryPolicy.CopyDue(copies.Count > 0 ? copies[0].TakenAt : null, now)) return;
            var path = Path.Combine(SecurityFolder, StateCopyPrefix + now.ToString(CopyStampFormat, CultureInfo.InvariantCulture) + ".json");
            WriteOwnerOnly(path, persisted);
            foreach (var stale in StateCopies(SecurityFolder).Skip(StateCopiesKept))
                File.Delete(stale.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "access-state-copy-failed {Folder}", SecurityFolder);
        }
    }

    /// <summary>
    /// Reads the live state file. When it is empty or not readable, returns the
    /// newest readable copy and the facts of the restore; the caller ends the
    /// rights of the copy and saves it with <see cref="CompleteStateRecoveryLocked"/>.
    /// </summary>
    private SecurityState ReadStateOrCopyLocked(out PendingStateRecovery? recovery)
    {
        recovery = null;
        var damage = TryReadState(StatePath, out var loaded);
        if (damage is null) return loaded!;
        var damagedAt = File.GetLastWriteTimeUtc(StatePath);
        if (damagedAt.Year < 2000 || damagedAt > Now) damagedAt = Now;
        foreach (var copy in StateCopies(SecurityFolder))
        {
            if (TryReadState(copy.Path, out var fromCopy) is { } copyDamage)
            {
                _logger.LogWarning("access-state-copy-unreadable {Copy} {Damage}", Path.GetFileName(copy.Path), copyDamage);
                continue;
            }
            recovery = new PendingStateRecovery(damage, damagedAt, copy.Path, copy.TakenAt);
            return fromCopy!;
        }
        throw new AccessStateUnrecoverableException(
            $"Studio cannot start: the access state '{StatePath}' is {damage} and no good copy "
            + $"({StateCopyPrefix}*.json) exists in '{SecurityFolder}'. Nothing was changed. "
            + "Restore access-state.json from a backup, then start Studio again.");
    }

    /// <summary>
    /// Keeps the damaged file under another name, ends the sessions and approvals of
    /// the copy that are older than the damaged file, saves the copy as the live state,
    /// raises the Needs you item and audits the restore.
    /// The damaged file stays in place until the save replaces it, so a crash at any
    /// step repeats the restore at the next start and never leaves an empty state.
    /// </summary>
    private void CompleteStateRecoveryLocked(SecurityState state, PendingStateRecovery recovery)
    {
        var now = Now;
        // Named by the damaged file's time: a restore that fails and is retried keeps one file, not one per try.
        var keptAs = StatePath + DamagedStateMarker + recovery.DamagedAt.ToString(CopyStampFormat, CultureInfo.InvariantCulture);
        WriteOwnerOnly(keptAs, File.ReadAllBytes(StatePath));

        var ended = AccessStateRecoveryPolicy.EndRightsOfCopy(state, recovery.DamagedAt, now);

        var notice = new AccessStateRecoveryNotice(Guid.NewGuid().ToString("N"), now, recovery.Damage,
            Path.GetFileName(keptAs), recovery.DamagedAt, Path.GetFileName(recovery.CopyPath), recovery.CopyTakenAt,
            ended.BrowserSessions.Count, ended.OperatorSessions.Count, ended.CancelledApprovals.Count);
        WriteOwnerOnly(Path.Combine(SecurityFolder, RecoveryNoticeFileName), JsonSerializer.SerializeToUtf8Bytes(notice, Json));
        SaveLocked(state);

        AppendIamAudit(null, "access-state.restore", "state", "access-state", new
        {
            notice.Occurrence, notice.Damage, notice.DamagedFile, notice.DamagedAt, notice.Copy, notice.CopyTakenAt,
            endedSessions = ended.BrowserSessions, endedOperatorSessions = ended.OperatorSessions.Count,
            cancelledApprovals = ended.CancelledApprovals.Count, expiredSignIns = ended.ExpiredSignIns,
            closedBreakGlassWindows = ended.ClosedBreakGlassWindows,
        });
        AuditEndedSignInSessions(null, ended.OperatorSessions, StateRestoredReason, ended.CancelledApprovals);
        _logger.LogError(
            "The access state was {Damage} and was restored from the copy {Copy} taken at {CopyTakenAt:O}; the damaged file is kept as {DamagedFile}. "
            + "{Sessions} sessions and {OperatorSessions} operator sessions were ended and {Approvals} approvals cancelled. "
            + "Changes made after the copy are lost; review them in Settings > Access.",
            recovery.Damage, notice.Copy, recovery.CopyTakenAt, notice.DamagedFile, notice.EndedSessions, notice.EndedOperatorSessions,
            notice.CancelledApprovals);
    }

    /// <summary>Null when the file holds a state; otherwise why it cannot be used (<see cref="AccessStateRecoveryPolicy.Classify"/>).</summary>
    private static string? TryReadState(string path, out SecurityState? state)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not damage of the content: a permission or disk problem is repaired on the host, not by a copy.
            throw new InvalidOperationException($"Security state at '{path}' cannot be read safely.", ex);
        }
        return AccessStateRecoveryPolicy.Classify(bytes, Json, out state);
    }

    private sealed record PendingStateRecovery(string Damage, DateTime DamagedAt, string CopyPath, DateTime CopyTakenAt);
}

/// <summary>What the last start with a copy did; the evidence of the Needs you item.</summary>
public sealed record AccessStateRecoveryNotice(
    string Occurrence,
    DateTime RestoredAt,
    string Damage,
    string DamagedFile,
    DateTime DamagedAt,
    string Copy,
    DateTime CopyTakenAt,
    int EndedSessions,
    int EndedOperatorSessions,
    int CancelledApprovals);

/// <summary>The access state is damaged and no good copy exists; Studio does not start.</summary>
public sealed class AccessStateUnrecoverableException(string message) : InvalidOperationException(message);
