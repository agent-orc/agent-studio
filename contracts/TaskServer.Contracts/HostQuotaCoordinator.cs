using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Single active probe and one cached reading for each provider account.</summary>
public sealed class HostQuotaCoordinator
{
    public const int DefaultTtlSeconds = 600;
    /// <summary>How long a reading with much quota left counts for admission.</summary>
    public const int RelaxedTtlSeconds = 2700;
    /// <summary>Every window must be below this percentage for <see cref="RelaxedTtlSeconds"/>.</summary>
    public const double RelaxedBelowPercent = 70;
    // Allow time for the 90-second lease, one 30-second sync pull, and scheduling slack.
    private static readonly TimeSpan RefreshLead = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan ProbeLease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan FailedHostCooldown = TimeSpan.FromMinutes(5);
    private static readonly Regex Digest = new(@"\A[a-f0-9]{64}\z", RegexOptions.Compiled);
    private static readonly Regex SafeLabel = new("^[A-Za-z0-9 ()-]{1,80}$", RegexOptions.Compiled);
    private static readonly Regex SafeReset = new("^[A-Za-z0-9_ /:(),+.-]{1,120}$", RegexOptions.Compiled);
    private static readonly Regex SafeVersion = new("^[A-Za-z0-9 .+-]{1,80}$", RegexOptions.Compiled);
    private readonly object _gate = new();
    private readonly Dictionary<string, State> _subscriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, State> _activeProbes = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _refreshAfter;

    public HostQuotaCoordinator(int ttlSeconds = DefaultTtlSeconds)
    {
        _ttl = TimeSpan.FromSeconds(ttlSeconds);
        _refreshAfter = _ttl - RefreshLead;
    }

    public static bool SupportsProvider(string provider) => provider is "claude" or "codex";

    public static bool Valid(string provider, string? subscriptionKey)
        => SupportsProvider(provider) && subscriptionKey is not null && Digest.IsMatch(subscriptionKey);

    public HostQuotaClaimResponse Claim(string runnerId, HostQuotaClaimRequest request,
        DateTime nowUtc, bool hasHealthyCapability, IReadOnlySet<string> healthyRunnerIds,
        string? canonicalKey = null)
    {
        if (!Valid(request.Provider, request.SubscriptionKey))
            return new(false, null, null, "Invalid provider or subscription digest.");
        if (!hasHealthyCapability)
            return new(false, null, null, $"No healthy host holds a {request.Provider} sign-in.");
        lock (_gate)
        {
            var key = canonicalKey ?? request.SubscriptionKey;
            var state = Get(request.Provider, key);
            if (state.Reading is { } reading && IsFreshForAdmission(reading.ObservedAt, reading.Error, nowUtc,
                    AdmissionTtl(reading.Windows.Select(window => window.UsedPct), _ttl))
                && nowUtc - reading.ObservedAt < _refreshAfter)
                return new(false, null, reading.ObservedAt + _refreshAfter, "Subscription reading is fresh.", reading, key);
            if (state.FailedHosts.TryGetValue(runnerId, out var failedUntil) && failedUntil > nowUtc)
                return new(false, null, failedUntil, "This host's last probe failed; another healthy host may take over.", SubscriptionKey: key);
            if (state.Lease is { } lease && lease.ExpiresAt > nowUtc
                && healthyRunnerIds.Contains(lease.RunnerId))
                return new(false, null, lease.ExpiresAt, "Another host is probing this subscription.", SubscriptionKey: key);
            var probeId = Guid.NewGuid().ToString("N");
            if (state.Lease is { } expired) _activeProbes.Remove(expired.ProbeId);
            state.Lease = new Lease(runnerId, request.InstanceId, probeId, nowUtc + ProbeLease,
                request.Provider, request.SubscriptionKey, key);
            _activeProbes.Add(probeId, state);
            return new(true, probeId, null, null, SubscriptionKey: key);
        }
    }

    public bool Report(string runnerId, HostQuotaReportRequest report, DateTime nowUtc, bool hasHealthyCapability,
        string? currentAccountKey = null)
    {
        if (!Valid(report.Provider, report.SubscriptionKey)
            || report.Windows.Count > 12 || report.Windows.Any(w => !SafeLabel.IsMatch(w.Label)
                || w.ResetLabel is { } reset && !SafeReset.IsMatch(reset)
                || w.UsedPct is < 0 or > 1000)
            || report.HostTimeZone is { } zone && !SafeReset.IsMatch(zone)
            || report.Plan is { } plan && !SafeVersion.IsMatch(plan)
            || report.CliVersion is { } version && !SafeVersion.IsMatch(version)
            || report.Error is { Length: > 120 }
            || report.ObservedAt > nowUtc.AddMinutes(1)
            || report.ObservedAt < nowUtc.AddMinutes(-2)) return false;
        lock (_gate)
        {
            if (!hasHealthyCapability || string.IsNullOrEmpty(report.ProbeId)
                || !_activeProbes.TryGetValue(report.ProbeId, out var state)
                || state.Lease is not { } active || active.RunnerId != runnerId
                || active.InstanceId != report.InstanceId || active.ExpiresAt <= nowUtc
                || active.Provider != report.Provider || active.RequestKey != report.SubscriptionKey) return false;
            _activeProbes.Remove(report.ProbeId);
            state.Lease = null;
            if (currentAccountKey is not null && active.CanonicalKey != currentAccountKey
                && active.CanonicalKey != ProviderAccountDigest.Create(active.Provider, null)) return false;
            if (report.Error is { Length: > 0 })
            {
                state.FailedHosts[runnerId] = nowUtc + FailedHostCooldown;
                var error = SafeError(report.Provider, report.Error);
                // A failed try never invalidates a good reading. Without one, the error stays the reading.
                state.Reading = (state.Reading ?? new(report.Provider, active.CanonicalKey, runnerId,
                    report.ObservedAt, null, null, [], error, HostTimeZone: report.HostTimeZone)) with
                {
                    ProbeFailedAt = report.ObservedAt, ProbeError = error, ProbeFailedHostId = runnerId
                };
                if (state.Reading.Error is not null) state.Reading = state.Reading with { Error = error };
            }
            else
            {
                state.FailedHosts.Remove(runnerId);
                state.Reading = new(report.Provider, active.CanonicalKey, runnerId, report.ObservedAt,
                    report.CliVersion, report.Plan, report.Windows, null, HostTimeZone: report.HostTimeZone);
            }
            return true;
        }
    }

    /// <summary>
    /// How long a reading counts for admission: <see cref="RelaxedTtlSeconds"/> while every window
    /// reports less than <see cref="RelaxedBelowPercent"/> percent, otherwise <paramref name="ttl"/>
    /// (<c>Quota:TtlSeconds</c>). An unconfirmed reading never gets the longer time.
    /// </summary>
    public static TimeSpan AdmissionTtl(IEnumerable<double?> usedPercents, TimeSpan ttl, bool suspicious = false)
    {
        if (suspicious) return ttl;
        var any = false;
        foreach (var used in usedPercents)
        {
            if (used is not < RelaxedBelowPercent) return ttl;
            any = true;
        }
        var relaxed = TimeSpan.FromSeconds(RelaxedTtlSeconds);
        return any && relaxed > ttl ? relaxed : ttl;
    }

    /// <summary>
    /// Admission authority expires at the reading's <see cref="AdmissionTtl"/>. A claim, sync or
    /// failed retry cannot extend it. Historical readings remain observable.
    /// </summary>
    public static bool IsFreshForAdmission(DateTime observedAt, string? error, DateTime nowUtc, TimeSpan ttl)
        => error is null && observedAt <= nowUtc.AddMinutes(1) && nowUtc - observedAt < ttl;

    /// <summary>Retained observations for display and history, including abandoned subscriptions.</summary>
    public IReadOnlyList<HostQuotaReadingDto> Readings()
    {
        lock (_gate) return _subscriptions.Values.Where(s => s.Reading is not null)
            .Select(s => s.Reading!).ToArray();
    }

    private State Get(string provider, string key)
    {
        var index = provider + ":" + key;
        if (!_subscriptions.TryGetValue(index, out var state))
            _subscriptions[index] = state = new State();
        return state;
    }

    private static string SafeError(string provider, string error)
        => error.Contains("sign", StringComparison.OrdinalIgnoreCase)
            || error.Contains("auth", StringComparison.OrdinalIgnoreCase)
            ? $"No healthy host holds a {provider} sign-in."
            : error.Contains("CLI", StringComparison.OrdinalIgnoreCase)
                ? $"No healthy reporting host has a {provider} CLI installed."
            : $"A {provider} host quota probe failed.";

    private sealed class State
    {
        public HostQuotaReadingDto? Reading;
        public Lease? Lease;
        public Dictionary<string, DateTime> FailedHosts { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Lease(string RunnerId, string InstanceId, string ProbeId, DateTime ExpiresAt,
        string Provider, string RequestKey, string CanonicalKey);
}
