namespace AgentStudio.Gates;

/// <summary>AGT-5566: the gate run kind of the short check of a quick change.</summary>
public static class QuickCheckRuns
{
    public const string Kind = "quick-check";
    public const string Script = "scripts/quick-check.sh";
    public const string Command = "bash " + Script;
    public const string OutputVariable = "QUICK_OUTPUT_DIR";
    public const string SiteFile = "site.tar.gz";
    public const string ResultFile = "result.json";

    /// <summary>
    /// The invocation version that carries this kind. A worker that does not
    /// know it refuses the version instead of running the whole gate.
    /// </summary>
    internal const int InvocationVersion = 2;

    /// <summary>How long the script may run.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    /// <summary>How long a check waits for a gate host that takes it.</summary>
    internal static readonly TimeSpan HostWait = TimeSpan.FromMinutes(10);

    /// <summary>A host that does not answer for this long has stopped answering.</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromMinutes(2);

    /// <summary>Worker argument that prints the run kinds this worker knows, one per line.</summary>
    internal const string KindsProbe = "@run-kinds";
    internal const string KindLine = "GATE_RUN_KIND ";

    /// <summary>Whether an output file has a name Studio stores: the site, the report or a picture.</summary>
    internal static bool IsOutputName(string name)
        => name is SiteFile or ResultFile
            || name.Length <= 128 && System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\.png\z");
}

/// <summary>The gate host runs a worker that does not know the kind of this run.</summary>
internal sealed class GateHostTooOldException(string host)
    : InvalidOperationException($"The worker on {host} does not know the run kind {QuickCheckRuns.Kind}.");

/// <summary>A gate host that had started the run did not answer for <see cref="QuickCheckRuns.Silence"/>.</summary>
internal sealed class GateHostSilentException(string message, Exception inner) : Exception(message, inner);
