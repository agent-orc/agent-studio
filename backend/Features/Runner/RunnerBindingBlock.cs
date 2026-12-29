using AgentStudio.Registry;

namespace AgentStudio.Runner;

/// <summary>
/// AGT-5675: the live runners assigned to a project when the credential of none
/// of them allows it. The claim passes over the cards of such a project without
/// a refusal, so the card, the ready queue and the starvation line name it.
/// </summary>
public sealed record RunnerBindingBlock(string ProjectName, IReadOnlyList<RunnerBindingBlock.BlockedRunner> Runners)
{
    public sealed record BlockedRunner(string Id, string Name);

    public string Reason => Runners.Count == 1
        ? $"{Runners[0].Name} is not allowed to work in {ProjectName}. The Owner can add the project on the runner's access page."
        : $"{string.Join(" and ", Runners.Select(runner => runner.Name))} are not allowed to work in {ProjectName}. The Owner can add the project on the access page of one of these runners.";
}

/// <summary>Pure rule behind <see cref="RunnerBindingBlock"/>; the claim uses the same <see cref="RunnerProjectBinding"/>.</summary>
public static class RunnerBindingPolicy
{
    /// <param name="liveRunners">Enrolled runners whose daemon polls right now.</param>
    /// <param name="offersClass">Whether a runner advertises a host class; asked only for a class placement.</param>
    public static RunnerBindingBlock? Evaluate(
        string projectName,
        ProjectSettings settings,
        IEnumerable<RunnerServiceIdentity> liveRunners,
        ProjectRegistry? registry,
        Func<string, string, bool> offersClass)
    {
        if (!ProjectExecutionPolicy.AllowsAutomaticPickup(settings)) return null;
        var hostClass = ExecutionLocations.RequiredClassCapability(ProjectExecutionPolicy.ResolveExecutionLocation(settings));
        var assigned = liveRunners
            .Where(runner => ProjectExecutionPolicy.IsAssignedRemote(settings, runner.Id, runner.Name)
                && (hostClass is null || offersClass(runner.Id, hostClass)))
            .OrderBy(runner => runner.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(runner => runner.Id, StringComparer.Ordinal)
            .ToArray();
        if (assigned.Length == 0 || assigned.Any(runner => RunnerProjectBinding.Allows(runner, projectName, registry)))
            return null;
        return new(projectName, assigned.Select(runner => new RunnerBindingBlock.BlockedRunner(runner.Id, runner.Name)).ToArray());
    }
}

/// <summary>
/// Reads the facts of <see cref="RunnerBindingPolicy"/> from memory on every
/// call, so a saved project ends the hold with the next board read. Only the
/// networked profile binds claims to a runner credential.
/// </summary>
public sealed class RunnerBindingReader(
    AccessSecurityStore security,
    AgentStudio.Clients.ClientIdentityStore clients,
    ProjectSettingsService settings,
    ProjectRegistry projects,
    V1ReviewExecutorRegistry executors,
    IConfiguration configuration,
    TimeProvider? clock = null)
{
    public RunnerBindingBlock? Read(string projectName)
    {
        if (string.IsNullOrEmpty(projectName) || !SecurityProfiles.IsNetworked(configuration)) return null;
        var project = settings.Get(projectName);
        if (ProjectExecutionPolicy.IsLocalExecution(project)) return null;
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var live = clients.ListPublished().Where(client => RemoteRunnerLiveness.IsLive(client, now))
            .Select(client => client.Id).ToHashSet(StringComparer.Ordinal);
        if (live.Count == 0) return null;
        return RunnerBindingPolicy.Evaluate(projectName, project,
            security.ListRunners().Where(runner => runner is { RevokedAt: null, RetiredAt: null } && live.Contains(runner.Id)),
            projects,
            (runnerId, hostClass) => executors.ListCapabilitySnapshots().Any(snapshot => snapshot.RunnerId == runnerId
                && snapshot.Capabilities.Any(capability => capability.Key == hostClass)));
    }
}

/// <summary>A runner counts as live while its daemon runs and it contacted the server in the last two minutes.</summary>
public static class RemoteRunnerLiveness
{
    public static bool IsLive(ClientIdentity runner, DateTime now)
        => string.Equals(runner.RunnerDaemonState, "running", StringComparison.OrdinalIgnoreCase)
            && runner.Kind != ClientIdentityKind.Retired
            && runner.LastSeenAt is { } lastSeen
            && now - lastSeen.ToUniversalTime() <= TimeSpan.FromMinutes(2);
}
