using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentStudio.Gates;

/// <summary>
/// AGT-5317: ends every process of one gate stage, including a descendant that
/// left the stage's process tree (setsid, double fork) and would otherwise keep
/// the stage's output pipe open past the run deadline. Each stage process
/// inherits a random mark in its environment; on Linux the sweep finds the
/// marked processes through <c>/proc/&lt;pid&gt;/environ</c>. Elsewhere it does nothing.
/// </summary>
internal static class GateStageProcessSweep
{
    internal const string Variable = "AGENTSTUDIO_GATE_STAGE_MARK";

    internal static string NewMark() => Guid.NewGuid().ToString("N");

    /// <summary>Ends the marked processes and returns their ids.</summary>
    internal static IReadOnlyList<int> Kill(string mark)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(mark)) return [];
        var killed = new List<int>();
        foreach (var pid in Find(mark))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                killed.Add(pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
                or NotSupportedException)
            {
                // The process ended between the scan and the kill.
                AgentStudio.Shared.SilentCatch.Note(ex, "GateStageProcessSweep: marked process already ended");
            }
        }
        return killed;
    }

    /// <summary>Ids of the live processes that carry <paramref name="mark"/>.</summary>
    internal static IReadOnlyList<int> Find(string mark)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(mark)) return [];
        var needle = Encoding.ASCII.GetBytes(Variable + "=" + mark);
        var self = Environment.ProcessId;
        var found = new List<int>();
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateDirectories("/proc"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        foreach (var entry in entries)
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == self) continue;
            byte[] environment;
            try { environment = File.ReadAllBytes(Path.Combine(entry, "environ")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (environment.AsSpan().IndexOf(needle) >= 0) found.Add(pid);
        }
        return found;
    }
}
