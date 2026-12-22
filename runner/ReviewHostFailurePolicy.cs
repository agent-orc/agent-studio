using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-5335: the host-failure checks every execution of a review command
/// passes before its result may count: the first run, the missing-report
/// retry, the clean repeat and the merge-base baseline. A result that carries
/// one of these marks measured the host, not the delivery, so it never grades
/// a delivery and never enters the baseline store.
/// </summary>
internal static class ReviewHostFailurePolicy
{
    internal const string ToolUnavailableClassification = "ToolUnavailable";

    /// <summary>
    /// The infrastructure classification for a host failure, or <c>null</c>
    /// when the command's own result owns the verdict.
    /// </summary>
    internal static string? Classify(ReviewCommandDto command, ProcessResult process, bool hasUsage = false)
        => ReviewCliRefusalPolicy.Classify(command, process, hasUsage)
           ?? Classify(process);

    /// <summary>The command-independent part of <see cref="Classify(ReviewCommandDto, ProcessResult, bool)"/>.</summary>
    internal static string? Classify(ProcessResult process)
        => MissingToolchain(process) ? ToolUnavailableClassification
            : TmpMountTornDown(process) ? ReviewInfraAttributionPolicy.TmpMountTornDownClassification
            : null;

    internal static bool MissingToolchain(ProcessResult process)
        => process.ExitCode == 127
           || (process.ExitCode != 0
               && (process.StdOut + "\n" + process.StdErr).Contains(
                   "node_modules/@angular/cli/bin/ng.js",
                   StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// AGT-2750: a <c>PrivateTmp=true</c> unit restart deletes the detached
    /// worker's <c>/tmp</c> mount while it keeps running under
    /// <c>KillMode=process</c>. The decision reads process-level evidence only
    /// (AGT-2857) and lives in <see cref="ReviewInfraAttributionPolicy"/>.
    /// </summary>
    internal static bool TmpMountTornDown(ProcessResult process)
        => ReviewInfraAttributionPolicy.Attribute(process) == ReviewInfraAttribution.TmpMountTornDown;
}
