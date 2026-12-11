using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

public sealed record ModelWatchRelease(string Provider, string Source, string? Version, DateTime? PublishedAtUtc,
    DateTime ObservedAtUtc, string Status);

public sealed record ModelWatchPrice(string Provider, string Model, DateTime ObservedAtUtc,
    TokenPriceBasis? Price, string Status);

public sealed record ModelWatchHost(string Host, string Instance, string Provider, DateTime LastSeenAtUtc,
    DateTime? AdvertisedAtUtc, string? Version, string State, IReadOnlyList<string> AdvertisedModels,
    IReadOnlyList<ModelWatchAcceptance> Acceptance);

public sealed record ModelWatchAcceptance(string Model, string State, DateTime FreshUntilUtc);

public sealed partial class ModelWatchSources(
    IConfiguration configuration, IHttpClientFactory clients, V1ReviewExecutorRegistry registry,
    ITokenPricing pricing, TimeProvider clock)
{
    internal const string HttpClientName = "installation-model-watch";
    private const int FeedLimitBytes = 512 * 1024;
    private static readonly IReadOnlyDictionary<string, string> ReleaseFeeds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CliTypes.Codex] = "https://api.github.com/repos/openai/codex/releases/latest",
        [CliTypes.Claude] = "https://api.github.com/repos/anthropics/claude-code/releases/latest",
    };

    [GeneratedRegex(@"\A(?:rust-)?v?[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTag();

    internal async Task<(bool Read, ModelWatchHost[] Hosts)> HostsAsync(IReadOnlyList<string> providers, CancellationToken ct)
    {
        var snapshots = await CodexExecutionModelCatalogue.ReadHostsAsync(configuration, clients, registry, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return (snapshots is not null,
            snapshots?.OrderBy(host => host.RunnerId, StringComparer.Ordinal)
                .SelectMany(host => providers.Select(provider => Host(host, provider, now))).ToArray() ?? []);
    }

    internal static ModelWatchHost Host(RunnerCapabilitySnapshotDto host, string provider, DateTime now)
    {
        var cli = host.Capabilities.FirstOrDefault(fact => fact.Key == CapabilityProtocol.CliExecution(provider));
        var prefix = CapabilityProtocol.ModelAcceptance(provider, "_")[..^1];
        var state = host.Status != "active" || host.LastSeenAt <= now.AddMinutes(-3) ? "stale"
            : cli is null ? "missing" : Status(cli, now);
        return new(host.RunnerId, host.InstanceId, provider, host.LastSeenAt, cli?.AdvertisedAt, cli?.Version, state,
            cli?.SupportedModels?.Select(ModelMetadataRegistry.NormalizeId).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray() ?? [],
            host.Capabilities.Where(row => row.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => new ModelWatchAcceptance(
                    ModelMetadataRegistry.NormalizeId(row.Key[prefix.Length..]), state == "ready" ? Status(row, now) : state,
                    row.FreshUntil)).ToArray());
    }

    private static string Status(CapabilityHealthDto row, DateTime now)
        => row.FreshUntil <= now ? "stale"
            : row.AdvertisedStatus == "ready" && row.HealthState is not ("draining" or "blocked" or "held")
                ? "ready" : "unavailable";

    internal ModelWatchPrice Price(string provider, string model, DateTime now)
    {
        var estimate = pricing.Estimate(model, 0, 0, 0, 0, now);
        return new(provider, estimate.ModelId, now, estimate.PriceBasis,
            !estimate.ModelKnown ? "unknown" : estimate.PriceBasis is { Unconfirmed: false } ? "catalogue" : "unconfirmed");
    }

    internal async Task<ModelWatchRelease> ReleaseAsync(string provider, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!ReleaseFeeds.TryGetValue(provider, out var source))
            return new(provider, "release-feed", null, null, now, "unconfigured");
        using var client = clients.CreateClient(HttpClientName);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[FeedLimitBytes + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token);
            if (count > FeedLimitBytes) return new(provider, source, null, null, now, "invalid-feed");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
                && tag.GetString() is { } version && ReleaseTag().IsMatch(version)
                && root.TryGetProperty("published_at", out var published) && published.ValueKind == JsonValueKind.String
                && published.TryGetDateTimeOffset(out var at) && at.UtcDateTime <= now)
                return new(provider, source, version, at.UtcDateTime, now, "observed");
            return new(provider, source, null, null, now, "invalid-feed");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            return new(provider, source, null, null, now, "unavailable");
        }
    }
}
