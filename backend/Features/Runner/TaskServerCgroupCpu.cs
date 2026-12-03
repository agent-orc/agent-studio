using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal static class TaskServerCgroupCpu
{
    internal static (string Scope, CgroupReading Reading)? Read()
        => OperatingSystem.IsLinux()
            ? Read(ReadFile, Environment.ProcessId == 1 && File.Exists("/.dockerenv"))
            : null;

    internal static (string Scope, CgroupReading Reading)? Read(Func<string, string?> readFile, bool isDockerInit)
    {
        var membership = readFile("/proc/self/cgroup")?.Split('\n')
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))?[3..];
        if (membership is null || membership.Split('/').Any(segment => segment is "." or "..")) return null;

        var directory = "/sys/fs/cgroup" + membership.TrimEnd('/');
        if (Path.GetFileName(membership) != "agent-studio-api.service"
            && !(isDockerInit && IsDockerScope(membership, directory, readFile))) return null;

        var usage = CgroupCpuCounter.ParseMicroseconds(readFile(directory + "/cpu.stat"));
        return usage is null ? null : (membership, new CgroupReading(usage, null));
    }

    private static bool IsDockerScope(string membership, string directory, Func<string, string?> readFile)
    {
        // In a private cgroup namespace Docker exposes the container as /.
        // The host hierarchy root has no cgroup.type.
        if (membership == "/") return readFile(directory + "/cgroup.type") is not null;

        var leaf = Path.GetFileName(membership);
        var id = leaf.StartsWith("docker-", StringComparison.Ordinal) && leaf.EndsWith(".scope", StringComparison.Ordinal)
            ? leaf[7..^6]
            : membership.StartsWith("/docker/", StringComparison.Ordinal) ? membership[8..] : "";
        return id.Length == 64 && id.All(char.IsAsciiHexDigit);
    }

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
