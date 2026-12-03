namespace AgentStudio.TaskServer.Contracts;

public sealed record HostModelProbeDto(string Model, string Status, string? Detail, bool Advertised = true);

public sealed record HostModelAcceptanceDto(
    string RunnerId, string HostId, string Name, IReadOnlyList<HostModelProbeDto> Models);

public sealed record ReviewCapabilityBlockerDto(
    string AttemptId, string TaskKey, DateTime BlockedSince, IReadOnlyList<string> MissingCapabilities, string Reason, string? TaskType = null);

public sealed record ReplanBlockedReviewRequest(ReviewPlanDto? Plan = null);

public static class HostModelAcceptance
{
    private const string Prefix = "model-acceptance:";

    public static bool Eligible(RunnerCapabilitySnapshotDto host, string executor, DateTime now,
        string? projectId = null, bool requireProjectPolicy = false, bool visual = false,
        IReadOnlySet<string>? registered = null)
    {
        return host.Status == "active"
           && host.LastSeenAt > now.AddMinutes(-2)
           && host.HostAdmission.AdmissionState == "open"
           && (host.ProjectPolicy is { } policy
               ? projectId is null || policy.AllowAllProjects || policy.AllowedProjectIds.Contains(projectId)
               : !requireProjectPolicy)
           && Has(executor)
           && (executor != CapabilityProtocol.ReviewExecutor
               || !Has(CapabilityProtocol.CodingExecutor))
           && (!visual || Has(CapabilityProtocol.Vision));

        bool Has(string key)
        {
            if (registered is null) return host.Capabilities.Any(capability => capability.Key == key);
            var registrationKey = key switch
            {
                CapabilityProtocol.ReviewExecutor => ReviewCapabilities.ReviewExecutor,
                CapabilityProtocol.CodingExecutor => ReviewCapabilities.CodingExecutor,
                _ => key,
            };
            return registered.Contains(registrationKey);
        }
    }

    public static HostModelAcceptanceDto Project(RunnerCapabilitySnapshotDto host, string provider,
        string? model, DateTime now)
    {
        var providerPrefix = $"{Prefix}{provider.Trim().ToLowerInvariant()}:";
        var models = host.Capabilities.Where(capability => capability.Key.StartsWith(providerPrefix, StringComparison.Ordinal))
            .Select(capability => new HostModelProbeDto(capability.Key[providerPrefix.Length..],
                capability.IsFresh && capability.FreshUntil > now
                    && capability.AdvertisedStatus is "ready" or "unavailable"
                    ? capability.AdvertisedStatus : "unknown",
                capability.IsFresh && capability.FreshUntil > now ? capability.Detail : null))
            .ToList();
        if (model is not null && !models.Any(probe => probe.Model.Equals(model, StringComparison.OrdinalIgnoreCase)))
            models.Add(new(model, "unknown", null, Advertised: false));
        return new(host.RunnerId, host.HostId, host.Name, models.OrderBy(probe => probe.Model, StringComparer.Ordinal).ToArray());
    }

    public static (string? Error, string? Warning) Check(
        IReadOnlyList<HostModelAcceptanceDto> hosts, string provider, string model)
    {
        if (hosts.Count == 0)
            return ($"No eligible execution hosts are available to run this step with {provider}/{model}.", null);

        string Status(HostModelAcceptanceDto host)
        {
            var probe = host.Models.FirstOrDefault(item => item.Model.Equals(model, StringComparison.OrdinalIgnoreCase));
            if (probe?.Advertised == true) return probe.Status;
            return host.Models.Any(item => item.Status is "ready" or "unavailable") ? "unavailable" : "unknown";
        }
        var unknown = hosts.Where(host => Status(host) == "unknown").ToArray();
        var warning = unknown.Length == 0 ? null
            : $"Model acceptance for {provider}/{model} is unknown on {Describe(unknown)}.";
        if (hosts.Any(host => Status(host) == "ready")) return (null, null);
        if (unknown.Length > 0) return (null, warning);
        return ($"No eligible host accepts {provider}/{model}. {Describe(hosts)}.", null);

        static string Describe(IEnumerable<HostModelAcceptanceDto> entries) => string.Join("; ", entries.Select(host =>
        {
            var accepted = host.Models.Where(probe => probe.Status == "ready").Select(probe => probe.Model).ToArray();
            return $"{host.Name} ({host.HostId}, {host.RunnerId}) accepts {(accepted.Length == 0 ? "no advertised models" : string.Join(", ", accepted))}";
        }));
    }

    public static IReadOnlyList<string> ModelKeys(ReviewPlanDto plan) =>
        plan.Commands.Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && !string.IsNullOrWhiteSpace(command.Model))
            .Select(command => CapabilityProtocol.ModelAcceptance(command.CliType ?? command.FileName, command.Model!))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
