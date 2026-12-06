using System.Text.Json;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Pipeline;

/// <summary>
/// A publication held for runtime compatibility (AGT-4735): the status and detail line of the
/// last refusal, the attempt count, when the next replay is due, and the evidence stamp it
/// was refused against. Written next to <c>task.json</c> by the integration push and cleared
/// by the next push that is not held, so it survives restarts and lane moves like the other
/// job-folder markers.
/// </summary>
public sealed record RuntimeCompatibilityHoldRecord
{
    public string Status { get; init; } = "";
    public string? Detail { get; init; }
    public DateTime HeldSince { get; init; }
    public DateTime LastAttemptAt { get; init; }
    public int Attempts { get; init; }
    public DateTime NextAttemptAt { get; init; }
    public string? Evidence { get; init; }

    /// <summary>The held candidate, so a publication by another path can end the hold.</summary>
    public string? Sha { get; init; }
    public string? RepositoryRoot { get; init; }
    public string? Branch { get; init; }
}

public static class RuntimeCompatibilityHold
{
    public const string FileName = "runtime-compatibility-hold.json";
    public const string StatusPrefix = "runtime-compatibility-";

    /// <summary>Blocker type the board, card detail and <c>studio-op card</c> show for a hold.</summary>
    public const string BlockerType = "runtime-compatibility";

    /// <summary>
    /// The hold is evaluated by the integration replay, not by the parked-card recall sweep,
    /// so this kind never appears in a <c>parked-blocker.json</c> marker.
    /// </summary>
    public const string ConditionKind = "runtime-compatibility-evidence";

    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public static bool IsHeld(string? status)
        => status?.StartsWith(StatusPrefix, StringComparison.Ordinal) == true;

    /// <summary>Delay after the given number of held attempts: 30 s, doubling up to 10 minutes.</summary>
    public static TimeSpan Backoff(int attempts)
    {
        var doublings = Math.Clamp(attempts - 1, 0, 16);
        var delay = TimeSpan.FromTicks(FirstRetry.Ticks << doublings);
        return delay > MaxRetry ? MaxRetry : delay;
    }

    /// <summary>
    /// A replay is due when its backoff elapsed or the evidence changed since the refusal:
    /// a deploy or a catalog write must not wait for the backoff.
    /// </summary>
    public static bool IsDue(RuntimeCompatibilityHoldRecord? hold, string? evidence, DateTime nowUtc)
        => hold is null || nowUtc >= hold.NextAttemptAt
           || evidence is not null && !string.Equals(evidence, hold.Evidence, StringComparison.Ordinal);

    /// <summary>Records one held attempt and schedules the next.</summary>
    public static RuntimeCompatibilityHoldRecord Record(string jobFolder, string status, string? detail,
        string? evidence, DateTime nowUtc, ILogger? logger = null,
        string? sha = null, string? repositoryRoot = null, string? branch = null)
    {
        var prior = TryRead(jobFolder, logger);
        // New evidence restarts the backoff, so a fix is tried promptly before backing off again.
        var attempts = prior is null || !string.Equals(prior.Evidence, evidence, StringComparison.Ordinal)
            ? 1 : prior.Attempts + 1;
        var record = new RuntimeCompatibilityHoldRecord
        {
            Status = status,
            Detail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
            HeldSince = prior?.HeldSince is { } since && since != default ? since : nowUtc,
            LastAttemptAt = nowUtc,
            Attempts = attempts,
            NextAttemptAt = nowUtc + Backoff(attempts),
            Evidence = evidence,
            Sha = string.IsNullOrWhiteSpace(sha) ? null : sha,
            RepositoryRoot = repositoryRoot,
            Branch = branch,
        };
        // The push result is already decided; a marker that cannot be written must not fail it.
        if (string.IsNullOrWhiteSpace(jobFolder)) return record;
        try
        {
            Directory.CreateDirectory(jobFolder);
            var path = Path.Combine(jobFolder, FileName);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            logger?.LogWarning(ex, "Failed to persist the runtime compatibility hold in {Folder}", jobFolder);
        }
        return record;
    }

    public static RuntimeCompatibilityHoldRecord? TryRead(string? jobFolder, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(jobFolder)) return null;
        try
        {
            var path = Path.Combine(jobFolder, FileName);
            if (!TaskIndexWork.Exists(path)) return null;
            return JsonSerializer.Deserialize<RuntimeCompatibilityHoldRecord>(TaskIndexWork.ReadText(path), Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning(ex, "Failed to read the runtime compatibility hold in {Folder}", jobFolder);
            return null;
        }
    }

    /// <summary>
    /// True once the held candidate is on the published branch, for example after a batch
    /// publication or an operator push. The hold no longer describes the card then.
    /// </summary>
    public static bool IsPublished(RuntimeCompatibilityHoldRecord hold, Func<string, string, string, bool> isAncestor)
        => hold is { Sha: { } sha, RepositoryRoot: { } root, Branch: { } branch }
           && Directory.Exists(root)
           && isAncestor(root, sha, $"refs/remotes/origin/{branch}");

    public static void Clear(string? jobFolder, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(jobFolder)) return;
        try
        {
            var path = Path.Combine(jobFolder, FileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Failed to clear the runtime compatibility hold in {Folder}", jobFolder);
        }
    }

    /// <summary>
    /// The card's blocker for a held publication, in whatever lane the card is: the reason
    /// carries the status and the detail line, and the recall fields say when the next replay
    /// runs. The lane is the card's own, so card detail renders it.
    /// </summary>
    public static ParkedBlockerStatus? ToParkedBlocker(RuntimeCompatibilityHoldRecord? hold, string lane, DateTime nowUtc)
    {
        if (hold is null || !IsHeld(hold.Status)) return null;
        var since = hold.HeldSince == default ? nowUtc : hold.HeldSince.ToUniversalTime();
        var next = hold.NextAttemptAt.ToUniversalTime();
        var detail = $"Held {hold.Attempts} time{(hold.Attempts == 1 ? "" : "s")}; the next publication attempt "
            + $"runs at {next:yyyy-MM-dd HH:mm:ss} UTC, or at once when the runtime compatibility evidence changes.";
        return new ParkedBlockerStatus(
            BlockerType,
            ConditionKind,
            "Publication resumes once every deployed reader resolves in the runtime compatibility artifact "
                + "catalog and accepts the delivery.",
            since,
            (long)Math.Max(0, (nowUtc - since).TotalSeconds),
            string.IsNullOrWhiteSpace(hold.Detail) ? hold.Status : $"{hold.Status}: {OneLine(hold.Detail)}",
            ParkedBlockerStatuses.Blocked,
            hold.LastAttemptAt == default ? null : hold.LastAttemptAt.ToUniversalTime(),
            detail)
        {
            Lane = lane,
            Cause = "integration-publication-held",
            CauseDetail = hold.Status,
            EvaluationAgeSeconds = hold.LastAttemptAt == default ? null
                : (long)Math.Max(0, (nowUtc - hold.LastAttemptAt.ToUniversalTime()).TotalSeconds),
        };
    }

    private static string OneLine(string value)
        => string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
