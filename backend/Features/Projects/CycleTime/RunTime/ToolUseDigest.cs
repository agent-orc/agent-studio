using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

/// <summary>
/// Tool classes of the tool-use digest (AGT-5769, Dossier <c>docs/tool-use-inspection/</c>,
/// table "Digest contents" G1). Separate from <see cref="RunTimeCategories"/>,
/// which classifies shell commands by check kind; this classifies every tool
/// call, shell or not, by the kind of tool.
/// </summary>
public static class ToolUseClasses
{
    public const string Shell = "shell";
    public const string Read = "read";
    public const string Search = "search";
    public const string Edit = "edit";
    public const string Write = "write";
    public const string Web = "web";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Shell, Read, Search, Edit, Write, Web, Other];
}

/// <summary>G1: calls of one tool class, and how many of them failed.</summary>
public sealed record ToolUseCallCount(string Class, int Count, int Failed);

/// <summary>G1: failed calls grouped by their redacted fingerprint.</summary>
public sealed record ToolUseFailure(string Fingerprint, string Class, int Count);

/// <summary>G2: a fingerprint called again within 10 calls after one of its calls failed.</summary>
public sealed record ToolUseRetry(string Fingerprint, int Count);

/// <summary>G3: a path read three or more times in a row with no write to it between.</summary>
public sealed record ToolUseRepeatedRead(string Path, int Count);

/// <summary>
/// G4: status, tail, sleep and empty Codex <c>write_stdin</c> calls while a
/// check of <see cref="CheckFamily"/> was still open (the process being
/// waited on); <c>none</c> when no check was open.
/// </summary>
public sealed record ToolUsePolling(string CheckFamily, int StatusCalls, int TailCalls, int SleepCalls, int EmptyWriteStdinCalls)
{
    public const string NoOpenCheck = "none";
}

/// <summary>G5: a timed-out check of <see cref="CheckFamily"/>, and how many of its timeouts were followed by another call of the same family.</summary>
public sealed record ToolUseTimeoutRerun(string CheckFamily, int Timeouts, int Reruns);

/// <summary>G6: a fingerprint whose result exceeded <see cref="ToolUseDigestBuilder.LargeOutputBytes"/>, byte size only.</summary>
public sealed record ToolUseLargeOutput(string Fingerprint, int Count, long TotalBytes);

/// <summary>
/// A fingerprint's calls the builder judges wasted: a failed call, the retry
/// that followed it, or a timed-out check; duration only, never its result.
/// Feeds the weekly fold's top-wasted ranking (AGT-5769, Do item 5).
/// </summary>
public sealed record ToolUseWaste(string Fingerprint, string Class, int WastedCalls, double WastedSeconds);

public sealed record ToolUseCallDetail(string Fingerprint, string ToolClass, int? ExitCode, double? DurationMs, long? OutputBytes);

/// <summary>G8: what the builder could and could not read from the attempt's log.</summary>
public sealed record ToolUseCoverage(string? Cli, int ParserVersion, int FramesSkipped, int RedactionsApplied);

/// <summary>
/// The per-attempt tool-use digest (AGT-5769, slice <c>tool-use-digest</c>):
/// counts, fingerprints and durations only, never output text. Computed once
/// per coding attempt, beside <see cref="RunTimeBreakdown"/>, from the same
/// CLI log lines.
/// </summary>
public sealed record ToolUseDigest
{
    public required string AttemptId { get; init; }
    public required string TaskKey { get; init; }
    public required string WatchPath { get; init; }
    public DateTime StartedAt { get; init; }
    public IReadOnlyList<ToolUseCallCount> Calls { get; init; } = [];
    public IReadOnlyList<ToolUseFailure> FailedCalls { get; init; } = [];
    public IReadOnlyList<ToolUseRetry> Retries { get; init; } = [];
    public IReadOnlyList<ToolUseRepeatedRead> RepeatedReads { get; init; } = [];
    public IReadOnlyList<ToolUsePolling> Polling { get; init; } = [];
    public StatusCommandSummary? StatusCommands { get; init; }
    public IReadOnlyList<ToolUseTimeoutRerun> TimeoutReruns { get; init; } = [];
    public IReadOnlyList<ToolUseLargeOutput> LargeOutputs { get; init; } = [];
    public IReadOnlyDictionary<string, double> WallSecondsByClass { get; init; } = new Dictionary<string, double>();
    public IReadOnlyList<ToolUseWaste> Waste { get; init; } = [];
    /// <summary>Median result size over every call with a measured output; null when none had one. One number, never the bytes themselves.</summary>
    public double? MedianOutputBytes { get; init; }
    /// <summary>Shell calls classified as a build, test, lint or end-to-end check (see <see cref="RunTimeCategories.Checks"/>).</summary>
    public int CheckCalls { get; init; }
    /// <summary>Summed duration of those check calls; the D5 check wall-time share is this over the sum of <see cref="WallSecondsByClass"/>.</summary>
    public double CheckWallSeconds { get; init; }
    // A successful check leaves no timeout or waste group. Keep its denominator for D7.
    public IReadOnlyDictionary<string, int> FailedChecksByFamily { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, double> CheckSecondsByFamily { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, int> ChecksByFamily { get; init; } = new Dictionary<string, int>();
    public ToolUseCoverage Coverage { get; init; } = new(null, ToolUseDigestBuilder.Version, 0, 0);
    public int BuilderVersion { get; init; } = ToolUseDigestBuilder.Version;
    public DateTime ComputedAt { get; init; }
}
