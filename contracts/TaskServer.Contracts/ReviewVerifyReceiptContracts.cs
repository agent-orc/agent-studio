using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Identity of one deterministic review verification result (AGT-4753). Two
/// results with the same key ran the same check definition on the same Git
/// tree with the same toolchain on the same host class, so a green one can
/// stand in for the other. Every member is computed by the review executor;
/// the Task Server only compares them.
/// </summary>
/// <param name="RepositoryId">The review subject's repository id.</param>
/// <param name="TreeHash">The Git tree of the checked code state, not the commit.</param>
/// <param name="StepId">The planned step id.</param>
/// <param name="CommandDigest">
/// Digest of the exact command (file, arguments, working directory), the
/// preparation it depends on, the library step digest, the declared test
/// environment, and the check-plan version (build profile, library version,
/// suite selection).
/// </param>
/// <param name="ToolchainDigest">
/// Digest of the executables the command and its preparation resolve, the
/// .NET SDK and Node versions, and the runner runtime. Paths are left out so
/// identical binaries on different hosts match.
/// </param>
/// <param name="HostClass">Operating system family and process architecture, for example <c>linux-x64</c>.</param>
public sealed record ReviewVerifyReceiptKeyDto(
    string RepositoryId,
    string TreeHash,
    string StepId,
    string CommandDigest,
    string ToolchainDigest,
    string HostClass)
{
    /// <summary>Stable digest of every key member; the store's lookup identity.</summary>
    public string Digest()
        => ReviewVerifyReceiptPolicy.Hash(string.Join('\0',
            "receipt-key-v1", RepositoryId, TreeHash.ToLowerInvariant(), StepId, CommandDigest, ToolchainDigest,
            HostClass));
}

/// <summary>
/// A red run of a key that already had a green receipt. The green receipt
/// stays; the red run is kept beside it as a flakiness signal.
/// </summary>
public sealed record ReviewVerifyReceiptConflictDto(
    string AttemptId,
    string ExecutorId,
    int ExitCode,
    DateTime ObservedAt);

/// <summary>
/// One stored green verification result. Only review executors write these,
/// under a fenced review lease, and only with exit code 0.
/// </summary>
public sealed record ReviewVerifyReceiptDto(
    ReviewVerifyReceiptKeyDto Key,
    int ExitCode,
    long DurationMs,
    DateTime StartedAt,
    DateTime FinishedAt,
    string StdoutSha256,
    string StderrSha256,
    string ResultSha,
    string AttemptId,
    string ExecutorId,
    string HostId,
    DateTime RecordedAt,
    DateTime ExpiresAt,
    IReadOnlyList<ReviewVerifyReceiptConflictDto>? Conflicts = null);

/// <summary>Asks for the stored receipts of the given keys. Carries the caller's review lease.</summary>
public sealed record ReviewVerifyReceiptLookupRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    long AuthorityEpoch,
    IReadOnlyList<ReviewVerifyReceiptKeyDto> Keys);

/// <summary>The unexpired receipts among the requested keys; a key without one is absent.</summary>
public sealed record ReviewVerifyReceiptLookupResponse(IReadOnlyList<ReviewVerifyReceiptDto> Receipts);

/// <summary>
/// One executed verification result offered to the store. A green result
/// becomes a receipt; a red one is recorded only as a conflict on an existing
/// green receipt of the same key.
/// </summary>
public sealed record ReviewVerifyResultDto(
    ReviewVerifyReceiptKeyDto Key,
    int ExitCode,
    DateTime StartedAt,
    DateTime FinishedAt,
    long DurationMs,
    string StdoutSha256,
    string StderrSha256);

/// <summary>Publishes the attempt's executed results. Carries the caller's review lease.</summary>
public sealed record ReviewVerifyReceiptPublishRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    long AuthorityEpoch,
    IReadOnlyList<ReviewVerifyResultDto> Results);

/// <param name="Stored">Green results now held as receipts (new or refreshed).</param>
/// <param name="Conflicts">Red results recorded against an existing green receipt.</param>
public sealed record ReviewVerifyReceiptPublishResponse(int Stored, int Conflicts);

/// <summary>
/// Receipt facts on one command's evidence. On an executed command it names
/// the key the result was published under; on a reused command it also names
/// where the green result came from and how long it originally took.
/// </summary>
/// <param name="ContradictsAttemptId">
/// Set on an executed red run when a green receipt of the same key was known
/// before the run: the attempt that recorded that green result.
/// </param>
public sealed record ReviewCommandVerifyReceiptDto(
    ReviewVerifyReceiptKeyDto Key,
    string? ReusedFromAttemptId = null,
    string? ReusedFromExecutorId = null,
    string? ReusedFromHostId = null,
    long OriginalDurationMs = 0,
    int RecordedRedRuns = 0,
    string? ContradictsAttemptId = null);

/// <summary>One command a review took from a receipt instead of running it.</summary>
public sealed record ReviewReusedCommandDto(
    string StepId,
    string SourceAttemptId,
    string? SourceExecutorId,
    string? SourceHostId,
    long OriginalDurationMs,
    int RecordedRedRuns);

/// <summary>A red run in this review of a key that has a green receipt from <paramref name="GreenAttemptId"/>.</summary>
public sealed record ReviewVerifyReceiptConflictNoteDto(string StepId, string GreenAttemptId, int ExitCode);

/// <summary>
/// Report-level reuse facts (AGT-4753), stored with the settlement. Run-time
/// reports read <see cref="SavedSeconds"/> as the build and test time this
/// review did not spend, and <see cref="Reused"/> for the source of each
/// reused command.
/// </summary>
public sealed record ReviewVerifyReuseSummaryDto(
    IReadOnlyList<ReviewReusedCommandDto> Reused,
    long SavedSeconds,
    IReadOnlyList<ReviewVerifyReceiptConflictNoteDto> Conflicts);

/// <summary>
/// Pure rules of the review verification receipt (AGT-4753): which receipts a
/// review may reuse, which executed results it publishes, and the report
/// summary. The review executor and the Task Server both read these.
/// </summary>
public static class ReviewVerifyReceiptPolicy
{
    /// <summary>Default lifetime of a receipt; the Task Server may configure another.</summary>
    public static readonly TimeSpan DefaultMaximumAge = TimeSpan.FromDays(14);

    /// <summary>Upper bound of red runs kept per receipt; the newest are kept.</summary>
    public const int MaximumConflicts = 10;

    /// <summary>Upper bound of keys or results in one request.</summary>
    public const int MaximumBatch = 256;

    public static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Operating system family and architecture, the host part of a key.</summary>
    public static string HostClass(string operatingSystem, string architecture)
        => $"{operatingSystem}-{architecture}".ToLowerInvariant();

    public static bool IsValidKey(ReviewVerifyReceiptKeyDto? key)
        => key is not null
           && !string.IsNullOrWhiteSpace(key.RepositoryId)
           && key.TreeHash is { Length: 40 or 64 } tree && tree.All(Uri.IsHexDigit)
           && !string.IsNullOrWhiteSpace(key.StepId)
           && !string.IsNullOrWhiteSpace(key.CommandDigest)
           && !string.IsNullOrWhiteSpace(key.ToolchainDigest)
           && !string.IsNullOrWhiteSpace(key.HostClass);

    /// <summary>
    /// A receipt stands in for a run only when it is green, unexpired, and its
    /// key equals the key this executor computed for the command now.
    /// </summary>
    public static bool IsReusable(ReviewVerifyReceiptDto receipt, ReviewVerifyReceiptKeyDto key, DateTime utcNow)
        => receipt.ExitCode == 0
           && IsValidKey(receipt.Key)
           && string.Equals(receipt.Key.Digest(), key.Digest(), StringComparison.Ordinal)
           && utcNow <= receipt.ExpiresAt;

    /// <summary>
    /// The executed results of an attempt the store should see: candidate
    /// verification commands with a receipt key that ran to an exit code of
    /// their own. Kills, timeouts and missing tools (exit 124 and above, or a
    /// signal) say nothing about the checked code and are left out. So is a
    /// pass that needed a rerun or quarantined a failure: it is not an
    /// entirely green run (AGT-4099).
    /// </summary>
    public static IReadOnlyList<ReviewVerifyResultDto> PublishableResults(IReadOnlyList<ReviewCommandEvidenceDto> commands)
        => commands
            .Where(command => command.VerifyReceipt is { ReusedFromAttemptId: null } receipt && IsValidKey(receipt.Key)
                && command.Phase == "verification" && command.WorkspaceRole == "candidate"
                && !ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && command.Signal is null && command.ExitCode is >= 0 and < 124
                && (command.ExitCode != 0 || CleanPass(command)))
            .GroupBy(command => command.StepId, StringComparer.Ordinal)
            .Select(group => group.Last())
            .Select(command => new ReviewVerifyResultDto(
                command.VerifyReceipt!.Key,
                command.ExitCode!.Value,
                command.StartedAt,
                command.FinishedAt,
                OwnDurationMs(command),
                command.StdoutSha256,
                command.StderrSha256))
            .ToArray();

    /// <summary>
    /// What the review reused and what it saved, or null when it neither reused
    /// a command nor contradicted a receipt.
    /// </summary>
    public static ReviewVerifyReuseSummaryDto? Summarize(IReadOnlyList<ReviewCommandEvidenceDto> commands)
    {
        var reused = commands
            .Where(command => command.VerifyReceipt?.ReusedFromAttemptId is not null)
            .GroupBy(command => command.StepId, StringComparer.Ordinal)
            .Select(group => group.First().VerifyReceipt!)
            .Select(receipt => new ReviewReusedCommandDto(
                receipt.Key.StepId,
                receipt.ReusedFromAttemptId!,
                receipt.ReusedFromExecutorId,
                receipt.ReusedFromHostId,
                Math.Max(0, receipt.OriginalDurationMs),
                receipt.RecordedRedRuns))
            .ToArray();
        var conflicts = commands
            .Where(command => command.VerifyReceipt?.ContradictsAttemptId is not null
                && command.Signal is null && command.ExitCode is > 0 and < 124)
            .Select(command => new ReviewVerifyReceiptConflictNoteDto(
                command.StepId, command.VerifyReceipt!.ContradictsAttemptId!, command.ExitCode!.Value))
            .Distinct()
            .ToArray();
        if (reused.Length == 0 && conflicts.Length == 0) return null;
        return new(reused, reused.Sum(command => command.OriginalDurationMs) / 1000, conflicts);
    }

    /// <summary>
    /// One sentence for the reused command's stdout artefact and log line, so
    /// a reader of the attempt's files sees where the result came from.
    /// </summary>
    public static string ReuseNote(ReviewVerifyReceiptDto receipt)
        => $"Result reused from verification receipt {receipt.Key.Digest()[..16]}: step {receipt.Key.StepId} " +
           $"exited 0 on tree {receipt.Key.TreeHash} in review attempt {receipt.AttemptId} " +
           $"(executor {receipt.ExecutorId}, host {receipt.HostId}) at {receipt.FinishedAt:O} " +
           $"after {receipt.DurationMs / 1000}s." +
           (receipt.Conflicts is { Count: > 0 } conflicts
               ? $" The same key also ran red {conflicts.Count} time(s) since; see the report's reuse conflicts."
               : "");

    private static bool CleanPass(ReviewCommandEvidenceDto command)
        => !command.RetryPerformed
           && command.FlakyQuarantinedFailures is not { Count: > 0 }
           && command.QuarantinedFailures.Count == 0
           && command.NewFailures is not { Count: > 0 }
           && command.PreExistingFailures is not { Count: > 0 };

    /// <summary>
    /// The command's own wall time. A step covered by one combined test run
    /// (AGT-4654) shares that run's time with the other steps it covered.
    /// </summary>
    private static long OwnDurationMs(ReviewCommandEvidenceDto command)
    {
        var total = Math.Max(0, (long)(command.FinishedAt - command.StartedAt).TotalMilliseconds);
        var share = command.MergedTestRun?.StepIds.Count ?? 1;
        return total / Math.Max(1, share);
    }
}
