using AgentStudio.Security;
using AgentStudio.Runner;

namespace AgentStudio.Cli;

/// <summary>Local dispatch knows its CLIs. Networked dispatch also needs fleet model acceptance.</summary>
public sealed class OneShotHostAvailability(IConfiguration configuration, IHttpClientFactory clients,
    V1ReviewExecutorRegistry registry, TimeProvider time)
{
    internal async Task<Func<string, string?, bool>?> ReadAsync(CancellationToken ct)
    {
        if (SecurityProfiles.IsLocal(configuration)) return null;
        var hosts = await CodexExecutionModelCatalogue.ReadHostsAsync(configuration, clients, registry, ct);
        return CodexExecutionModelCatalogue.OneShotAcceptance(hosts, time.GetUtcNow().UtcDateTime);
    }
}
