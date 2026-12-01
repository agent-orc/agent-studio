using System.Globalization;

namespace AgentStudio.TaskServer.Contracts;

public static class CgroupCpuCounter
{
    public static long? ParseMicroseconds(string? cpuStat)
    {
        if (cpuStat is null) return null;
        foreach (var line in cpuStat.AsSpan().EnumerateLines())
        {
            const string prefix = "usage_usec ";
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return long.TryParse(line[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var usage) && usage >= 0 ? usage : null;
        }
        return null;
    }
}
