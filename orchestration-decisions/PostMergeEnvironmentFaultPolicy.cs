using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// AGT-4760: a post-merge measurement that did not run in the project's reference envelope is
/// environment evidence, never a regression. A host that cannot build the envelope does not
/// execute a window, a red receipt without the envelope is recorded as inconclusive, and the owner
/// can lift a develop stop that an environment fault caused.
/// </summary>
public static class PostMergeEnvironmentFaultPolicy
{
    /// <summary>The cgroup kind a Linux host without a delegated subtree records (RT-6).</summary>
    public const string UnavailableEnvelope = "unavailable";

    /// <summary>The detail prefix of the <c>coding:post-merge</c> capability that names the measured envelope.</summary>
    public const string CapabilityDetailPrefix = "test-envelope=";

    /// <summary>AGT-4738: separates the measured envelope from the host's latest post-merge refusal reason.</summary>
    public const string CapabilityDetailSeparator = "; ";

    public const string HostWithoutEnvelopeReason =
        "This host cannot provide the reference test envelope (no delegated worker or eligible dedicated container).";

    public static bool ProvidesReferenceEnvelope(string? cgroupKind)
        => !string.Equals(cgroupKind, UnavailableEnvelope, StringComparison.Ordinal);

    /// <summary>
    /// A host may execute a post-merge window when its capability measured a usable envelope. A
    /// runner that does not report the measurement is judged by its latest receipt in the project.
    /// Observation and gate placement stay open to every host.
    /// </summary>
    public static bool HostMayExecute(string? advertisedEnvelope, string? lastReceiptEnvelope)
        => ProvidesReferenceEnvelope(advertisedEnvelope ?? lastReceiptEnvelope);

    public static bool Throttled(TestMemoryEvidence? memory)
        => memory is { HighEvents: > 0, FullStallMicroseconds: >= 10_000_000 };

    public static (TestMemoryEvidence Memory, string Reason)? FirstMemoryFailure(
        IReadOnlyList<PostMergeCommandMemory>? commands)
    {
        foreach (var command in commands ?? [])
            if (MemoryFailure(command.ExitCode, command.TimedOut, command.Memory) is { } reason)
                return (command.Memory, reason);
        return null;
    }

    public static string? MemoryFailure(int exitCode, bool timedOut, TestMemoryEvidence? memory)
    {
        if (memory is null) return null;
        if (memory.OomKills > 0 || memory.OomGroupKills > 0)
            return FormattableString.Invariant($"Test memory failure: kernel OOM kill, memory.max={Bytes(memory.MaxBytes)} bytes.");
        if (exitCode == 0 && !timedOut || !Throttled(memory)) return null;
        static string Bytes(long? count) => count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Test memory throttling: memory.high={Bytes(memory.HighBytes)} bytes, memory.max={Bytes(memory.MaxBytes)} bytes, " +
            $"peak={Bytes(memory.PeakBytes)} bytes, high events={memory.HighEvents}, full stall={memory.FullStallMicroseconds / 1_000_000d:0.000} s.");
    }

    /// <summary>A red measurement without the envelope, or with a failed canary, is inconclusive.</summary>
    public static string TerminalStatus(string status, bool envelopeUnavailable, bool canaryFailed)
        => status == "red" && (envelopeUnavailable || canaryFailed) ? "inconclusive" : status;

    public static string EnvironmentReason(bool envelopeUnavailable, bool canaryFailed)
        => envelopeUnavailable
            ? "Environment fault: the host could not provide the reference test envelope (cgroupKind unavailable); repeat on an eligible host."
            : "Environment fault: the test envelope canary failed; repeat in the reference envelope.";

    /// <summary>
    /// The refusal of an owner lift, or null when it may proceed. Only a stopped develop can be
    /// lifted, and only through the latest red receipt, so a newer stop is never lifted by an
    /// older run's evidence.
    /// </summary>
    public static string? LiftRefusal(bool developStopped, string? runStatus, bool newerRedReceipt)
        => !developStopped ? "develop-not-stopped"
            : runStatus is null ? "run-not-found"
            : runStatus != "red" ? "run-not-red"
            : newerRedReceipt ? "newer-red-receipt"
            : null;
}
