using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

/// <summary>Cached installation routing authority. Claim transactions never await network I/O.</summary>
public sealed class HttpModelRouteAdmission(IHttpClientFactory clients, IOptions<TaskServerOptions> options,
    TimeProvider? timeProvider = null) : IModelRouteAdmission
{
    private const string CredentialError =
        "Model routing authority rejected the configured credential. Set TaskServer:ModelSelectionBearerToken to a Studio runner credential scoped to 'runner.events'.";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _refreshGate = new(1);
    private readonly Dictionary<string, (DateTimeOffset At, SelectionResult Result)> _cache = [];
    private readonly Dictionary<string, Task> _pending = [];
    private readonly HashSet<ConfiguredModelRouteDto> _knownModels = [];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    public IReadOnlyList<ConfiguredModelRouteDto> ConfiguredRoutes
    {
        get { lock (_sync) return _knownModels.ToArray(); }
    }
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);

    public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            var cachedAccountExpired = false;
            if (_cache.TryGetValue(key, out var cached) && cached.Result.ShouldLaunch
                && cached.Result.AccountQuota is { ValidUntil: { } deadline })
                cachedAccountExpired = deadline <= now.UtcDateTime;
            if (cached.Result is not null && now - cached.At < Freshness && !cachedAccountExpired)
                return Task.FromResult(cached.Result);
            if (!_pending.ContainsKey(key) && _pending.Count < 32)
            {
                var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending[key] = complete.Task;
                _ = Task.Run(async () =>
                {
                    await _refreshGate.WaitAsync();
                    try
                    {
                        var result = await ReadAuthorityAsync(request);
                        lock (_sync)
                        {
                            if (_cache.Count >= 256)
                                _cache.Remove(_cache.MinBy(entry => entry.Value.At).Key);
                            _cache[key] = (_time.GetUtcNow(), result);
                            foreach (var route in result.EquivalentRoutes)
                                if (_knownModels.Count < 256 && !string.IsNullOrWhiteSpace(route.Model))
                                    _knownModels.Add(new(route.CliType, route.Model));
                        }
                    }
                    finally
                    {
                        _refreshGate.Release();
                        lock (_sync) _pending.Remove(key);
                        complete.TrySetResult();
                    }
                });
            }
            if (cachedAccountExpired)
                return Task.FromResult(Wait(request, "Waiting for a fresh quota reading for the bound account.",
                    SelectionRules.AccountQuota, cached.Result!.Primary));
        }
        return Task.FromResult(Wait(request, "Model routing read pending; claim waits for fresh installation routing."));
    }

    public Task RefreshesIdle()
    {
        lock (_sync) return Task.WhenAll(_pending.Values.ToArray());
    }

    internal async Task<bool> VerifyCredentialAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient(nameof(HttpModelRouteAdmission));
        using var request = CreateRequest(HttpMethod.Get, "/api/auth/runner");
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException(CredentialError);
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)response.StatusCode >= 500)
                return false;
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"Model routing credential verification returned HTTP {(int)response.StatusCode}. Check TaskServer:QuotaAdmissionBaseUrl for the Studio backend that issued the credential.");

            var identity = await response.Content.ReadFromJsonAsync<RunnerIdentity>(Json, ct);
            if (identity?.Scopes?.Contains("runner.events", StringComparer.Ordinal) != true)
                throw new InvalidOperationException(CredentialError);
            return true;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "Model routing credential verification returned an invalid runner identity. Check TaskServer:QuotaAdmissionBaseUrl for the Studio backend that issued the credential.");
        }
    }

    private async Task<SelectionResult> ReadAuthorityAsync(ModelRouteAdmissionRequest request)
    {
        try
        {
            using var client = clients.CreateClient(nameof(HttpModelRouteAdmission));
            using var message = CreateRequest(HttpMethod.Post, "/api/model-selection/plan");
            message.Content = JsonContent.Create(request);
            using var response = await client.SendAsync(message);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Wait(request, CredentialError);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<SelectionResult>(Json)
                ?? throw new InvalidDataException("Model routing authority returned an empty result.");
            if (result.ShouldLaunch && request.Request.AccountBindings is { } bindings
                && HostQuotaCoordinator.SupportsProvider(result.Route.CliType)
                && (result.AccountQuota is not { Binding: { } binding, ObservedAt: { } observedAt, ValidUntil: { } validUntil }
                    || binding.Provider != result.Route.CliType || !bindings.Contains(binding)
                    || validUntil <= observedAt
                    || !HostQuotaCoordinator.IsFreshForAdmission(observedAt, null, _time.GetUtcNow().UtcDateTime, validUntil - observedAt)))
                return Wait(request, "Waiting for a fresh quota receipt for the bound account.",
                    SelectionRules.AccountQuota, result.Primary);
            return result;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
            or InvalidDataException or JsonException or ObjectDisposedException or ArgumentException)
        {
            return Wait(request, "Model routing authority unavailable; claim waits for a successful routing read.");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
        => new(method, options.Value.QuotaAdmissionBaseUrl!.Trim().TrimEnd('/') + path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ModelSelectionBearerToken) },
        };

    private sealed record RunnerIdentity(string[]? Scopes);

    private static SelectionResult Wait(ModelRouteAdmissionRequest request, string reason,
        string rule = SelectionRules.Capacity, SelectionRoute? primary = null)
    {
        var pins = request.Request.Pins;
        var route = primary ?? new SelectionRoute(pins.CliType ?? "claude", pins.Model, pins.ThinkingLevel);
        return new() { Outcome = SelectionOutcome.Wait, Primary = route, Route = route,
            Rule = rule, Reason = reason };
    }
}
