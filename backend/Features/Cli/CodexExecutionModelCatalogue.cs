using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>Projects Codex model availability from the fleet that executes runs and reviews.</summary>
internal static class CodexExecutionModelCatalogue
{
    public static async Task<CliModelCatalog> GetAsync(
        IConfiguration configuration, IHttpClientFactory clients,
        V1ReviewExecutorRegistry registry, CancellationToken ct)
        => Build(await ReadHostsAsync(configuration, clients, registry, ct) ?? [], DateTime.UtcNow);

    public static async Task<CliModelCatalog> GetClaudeAsync(
        IConfiguration configuration, IHttpClientFactory clients,
        V1ReviewExecutorRegistry registry, CancellationToken ct)
        => BuildClaude(await ReadHostsAsync(configuration, clients, registry, ct) ?? [], DateTime.UtcNow);

    internal static async Task<IReadOnlyList<RunnerCapabilitySnapshotDto>?> ReadHostsAsync(
        IConfiguration configuration, IHttpClientFactory clients, V1ReviewExecutorRegistry registry,
        CancellationToken ct)
    {
        if (!TaskServerPlaneProxy.IsConfigured(configuration))
            return registry.ListCapabilitySnapshots();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var hosts = await clients.CreateClient(TaskServerPlaneProxy.ClientName)
                .GetFromJsonAsync<RunnerCapabilitySnapshotDto[]>("/api/v1/management/remote-hosts", deadline.Token);
            return hosts;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    internal static CliModelCatalog Build(IReadOnlyList<RunnerCapabilitySnapshotDto> hosts, DateTime now)
    {
        var cliKey = CapabilityProtocol.CliExecution(CliTypes.Codex);
        var acceptancePrefix = CapabilityProtocol.ModelAcceptance(CliTypes.Codex, "_")[..^1];
        var advertised = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts.Where(host => host.Status == "active" && host.LastSeenAt > now.AddMinutes(-3)))
        {
            var cli = host.Capabilities.FirstOrDefault(capability => capability.Key == cliKey && Ready(capability, now));
            if (cli is null) continue;

            var acceptance = host.Capabilities
                .Where(capability => capability.Key.StartsWith(acceptancePrefix, StringComparison.Ordinal)
                    && capability.FreshUntil > now)
                .ToDictionary(capability => capability.Key[acceptancePrefix.Length..],
                    capability => Ready(capability, now), StringComparer.OrdinalIgnoreCase);
            advertised.UnionWith(acceptance.Where(entry => entry.Value).Select(entry => entry.Key));
            advertised.UnionWith((cli.SupportedModels ?? [])
                .Select(ModelMetadataRegistry.NormalizeId)
                .Where(model => !acceptance.ContainsKey(model)));
        }

        var models = ModelMetadataRegistry.ForVendor("openai")
            .Select(model => ModelMetadataRegistry.ToCliModelInfo(model, CliTypes.Codex))
            .ToDictionary(model => model.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var id in advertised.Where(id => id != CodexCliRelease.Gpt61Terra))
            models.TryAdd(id, ModelMetadataRegistry.UnknownCliModel(id, null, "openai", CliTypes.Codex));

        return new CliModelCatalog
        {
            Source = "execution-hosts",
            FetchedAt = now,
            Models = models.Values.Select(model =>
            {
                var available = advertised.Contains(model.Id) && !model.Deprecated;
                // GPT-6.3 Astra is newer than the routed GPT-6.2 pair, not superseded by it.
                var superseded = !CodexRoutingPolicy.IsGpt62(model.Id)
                    && !string.Equals(model.Id, CodexCliRelease.Gpt63Astra, StringComparison.OrdinalIgnoreCase)
                    && (ModelMetadataRegistry.Find(model.Id) is not null || model.Id == ModelIds.Gpt56Sol);
                return model with
                {
                    Available = available,
                    AvailabilityNote = (available, superseded) switch
                    {
                        (true, true) => "Superseded for automatic routing. Available as an explicit pin.",
                        (true, false) => null,
                        (false, true) => "Superseded for automatic routing. No active execution host advertises this model.",
                        _ => "No active execution host advertises this model.",
                    },
                };
            }).OrderByDescending(model => model.IsDefault).ToList()
        };
    }

    internal static CliModelCatalog BuildClaude(IReadOnlyList<RunnerCapabilitySnapshotDto> hosts, DateTime now)
    {
        var cliKey = CapabilityProtocol.CliExecution(CliTypes.Claude);
        var activeHosts = hosts.Where(host => host.Status == "active" && host.LastSeenAt > now.AddMinutes(-3))
            .Select(host => (Host: host, Cli: host.Capabilities.FirstOrDefault(capability =>
                capability.Key == cliKey && Ready(capability, now))))
            .Where(item => item.Cli is not null).ToArray();
        var accepted = ModelMetadataRegistry.ForVendor("anthropic")
            .Where(model => activeHosts.Any(item => AcceptsClaudeModel(item.Host, model.Id, now)))
            .Select(model => ModelMetadataRegistry.ToCliModelInfo(model, CliTypes.Claude))
            .ToArray();
        var models = ClaudeModelDiscovery.Reconcile(accepted);
        return new CliModelCatalog
        {
            Source = "execution-hosts",
            FetchedAt = now,
            Models = models.Select(model => model.Available ? model : model with
            {
                AvailabilityNote = ClaudeCliRelease.MinimumVersionForModel(model.Id) is { } minimum
                    && activeHosts.Length > 0
                    && activeHosts.All(item => InstalledCliVersionPolicy.IsBelow(item.Cli!.Version, minimum))
                    ? $"Needs Claude Code {minimum} or newer on an execution host."
                    : "No active execution host advertises acceptance for this model.",
            }).ToList(),
        };
    }

    internal static bool AcceptsClaudeModel(RunnerCapabilitySnapshotDto host, string model, DateTime now)
        => AcceptsModel(host, CliTypes.Claude, model, now);

    internal static bool AcceptsTeamMemberModel(RunnerCapabilitySnapshotDto host, string cli, string? model,
        DateTime now, bool providerAware = true)
        => model is not null && host.HostAdmission.AdmissionState == "open"
            && TeamMemberLeaseProtocol.Supports(cli, providerAware
                && host.Capabilities.Any(item => item.Key == TeamMemberLeaseProtocol.RoutedExecutor && Ready(item, now)))
            && !(host.ProviderAuthorizationVetoes?.Contains(cli, StringComparer.OrdinalIgnoreCase) ?? false)
            && AcceptsModel(host, cli, model, now);

    internal static bool SupportsCardPlanning(RunnerCapabilitySnapshotDto host, DateTime now) =>
        host.Capabilities.Any(item => item.Key == TeamMemberLeaseProtocol.CardPlanningExecutor && Ready(item, now));

    internal static Func<string, string?, bool>? OneShotAcceptance(
        IReadOnlyList<RunnerCapabilitySnapshotDto>? hosts, DateTime now)
    {
        if (hosts is null) return null;
        return (cli, model) => model is not null && hosts.Any(host =>
            host.HostAdmission.AdmissionState == "open"
            && !(host.ProviderAuthorizationVetoes?.Contains(cli, StringComparer.OrdinalIgnoreCase) ?? false)
            && AcceptsModel(host, cli, model, now));
    }

    private static bool AcceptsModel(RunnerCapabilitySnapshotDto host, string cli, string model, DateTime now)
    {
        if (host.Status != "active" || host.LastSeenAt <= now.AddMinutes(-3))
            return false;
        var cliKey = CapabilityProtocol.CliExecution(cli);
        var modelKey = CapabilityProtocol.ModelAcceptance(cli, model);
        return host.Capabilities.Any(item => item.Key == cliKey && Ready(item, now)
                && (cli != CliTypes.Claude || ClaudeCliRelease.Offers(model, item.Version)))
            && host.Capabilities.Any(item => item.Key == modelKey && item.AdvertisedStatus == "ready"
                && Ready(item, now));
    }

    private static bool Ready(CapabilityHealthDto capability, DateTime now)
        => capability.FreshUntil > now && capability.AdvertisedStatus is "ready" or "degraded"
            && capability.HealthState is not ("draining" or "blocked" or "held");
}
