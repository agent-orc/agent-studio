using System.Reflection;

namespace AgentStudio.TaskServer.Contracts;

public static class RepositoryReaderWarning
{
    private static readonly string Version = typeof(RepositoryReaderWarning).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static string Describe(string path, string detail) => $"{path} (reader version {Version}): {detail}";
}
