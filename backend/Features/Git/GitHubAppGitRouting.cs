using System.Diagnostics;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Git;

/// <summary>
/// Includes the App's generated Git config into a backend Git process. Off until
/// the config exists; then applied to every spawn by
/// <see cref="HostGitProcessHardening"/>, the one place all of them pass.
/// </summary>
internal static class GitHubAppGitRouting
{
    private static volatile string? _configPath;
    private static volatile string? _integrationConfigPath;
    private static readonly AsyncLocal<bool> Integration = new();

    internal static void Enable(string configPath, string? integrationConfigPath = null)
    {
        _configPath = configPath;
        _integrationConfigPath = integrationConfigPath;
    }

    internal static void Disable()
    {
        _configPath = null;
        _integrationConfigPath = null;
    }

    internal static IDisposable ForIntegration()
    {
        var previous = Integration.Value;
        Integration.Value = true;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Integration.Value = previous;
    }

    internal static void Apply(ProcessStartInfo startInfo)
    {
        if (_configPath is { } path) RepositoryGitCredentialFiles.Include(startInfo.Environment, path);
        if (Integration.Value && _integrationConfigPath is { } integration)
            RepositoryGitCredentialFiles.Include(startInfo.Environment, integration);
    }
}
