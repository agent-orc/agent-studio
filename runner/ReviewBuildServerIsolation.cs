namespace AgentRunner;

using AgentStudio.TaskServer.Contracts;

/// <summary>Disables host-shared build servers in review environments.
/// A command envelope enables its own named Roslyn server at launch.
/// </summary>
public static class ReviewBuildServerIsolation
{
    /// <summary>MSBuild worker nodes exit with the build instead of lingering for reuse.</summary>
    public const string DisableNodeReuse = "MSBUILDDISABLENODEREUSE";

    /// <summary>The dotnet CLI drives MSBuild in-process instead of through a long-lived server.</summary>
    public const string DisableMsBuildServer = "DOTNET_CLI_USE_MSBUILD_SERVER";

    /// <summary>
    /// Read by MSBuild as a global property. <c>false</c> makes CoreCompile invoke
    /// <c>csc</c> directly instead of dispatching to the shared VBCSCompiler socket.
    /// </summary>
    public const string DisableSharedCompilation = TestEnvelope.SharedCompilation;

    /// <summary>Attempt-local sink for MSBuild's debug and crash files.</summary>
    public const string MsBuildDebugPath = "MSBUILDDEBUGPATH";

    /// <summary>
    /// The variables that fence one attempt's .NET build off from every other
    /// attempt on the host. <paramref name="tempPath"/> is the attempt-local temp
    /// directory the caller already created; it is the only namespaced value,
    /// because the remaining three remove a shared server rather than rename it.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Variables(string tempPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DisableNodeReuse] = "1",
            [DisableMsBuildServer] = "0",
            [DisableSharedCompilation] = "false",
            [MsBuildDebugPath] = tempPath,
        };
    }

    /// <summary>
    /// Applies <see cref="Variables"/> onto an environment the caller is still
    /// building. The isolation always wins: a review plan is immutable evidence
    /// and must never be able to re-enable a host-shared build server.
    /// </summary>
    public static IDictionary<string, string?> ApplyTo(
        IDictionary<string, string?> environment,
        string tempPath)
    {
        environment.Remove(TestEnvelope.CompilationId);
        foreach (var (key, value) in Variables(tempPath)) environment[key] = value;
        return environment;
    }

    /// <summary>
    /// True when every isolation variable carries its required value. Used by the
    /// attempt's environment evidence so a report proves the fence held.
    /// </summary>
    public static bool IsIsolated(IReadOnlyDictionary<string, string?> environment)
        => environment.TryGetValue(DisableNodeReuse, out var reuse) && reuse == "1"
           && environment.TryGetValue(DisableMsBuildServer, out var server) && server == "0"
           && environment.TryGetValue(DisableSharedCompilation, out var shared)
           && (string.Equals(shared, "false", StringComparison.OrdinalIgnoreCase)
               || string.Equals(shared, "true", StringComparison.OrdinalIgnoreCase)
               && environment.TryGetValue(TestEnvelope.CompilationId, out var id)
               && Guid.TryParseExact(id, "N", out _));
}
