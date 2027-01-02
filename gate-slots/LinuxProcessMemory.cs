using System.Globalization;

namespace AgentStudio.Pipeline;

internal static class LinuxProcessMemory
{
    // Kernels without rollup support and hosts with restricted proc access
    // leave the caller to choose its working-set fallback.
    internal static long? ReadPssBytes(string procRoot, int pid)
    {
        var path = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "smaps_rollup");
        foreach (var line in File.ReadLines(path))
        {
            if (!line.StartsWith("Pss:", StringComparison.Ordinal)) continue;
            var fields = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && fields[1] == "kB"
                && long.TryParse(fields[0], CultureInfo.InvariantCulture, out var kib)
                && kib >= 0 && kib <= long.MaxValue / 1024)
                return kib * 1024;
            break;
        }
        return null;
    }
}
