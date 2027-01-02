using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>
/// AGT-4746: "prefer <see cref="Provider"/> for new and waiting cards until
/// <see cref="Until"/> or until the provider's most used quota window reaches
/// <see cref="UntilUsedPercent"/>", whichever comes first. A card in
/// <see cref="Keep"/> keeps its route. It is part of the central model
/// selection policy and replaces the night-watch script that re-routed Ready
/// cards of one provider to the other.
/// </summary>
public sealed record ProviderPreference(
    string Provider,
    DateTimeOffset? Until = null,
    int? UntilUsedPercent = null,
    IReadOnlyList<string>? Keep = null,
    DateTimeOffset? SetAt = null,
    string? SetBy = null);

/// <summary>
/// When a provider preference moves one selection. It applies only to a
/// coding selection of a card's fresh run: never to a same-session
/// continuation (a running card's next round), a hard pin, a kept card, or a
/// card already on the preferred provider. The planner then switches the card
/// to its published equivalent on the preferred provider exactly as the
/// operator switch does; the caller keeps the normal decision when the
/// planner finds no usable equivalent, so such a card is left alone.
/// </summary>
public static class ProviderPreferencePolicy
{
    public static readonly IReadOnlyList<string> Providers = [CliTypes.Claude, CliTypes.Codex];
    public const int MaxKeep = 500;

    /// <summary>Why the preference no longer applies, or null while it applies.</summary>
    public static string? EndReason(ProviderPreference preference, DateTimeOffset now, QuotaSnapshot? preferredQuota)
    {
        if (preference.Until is { } until && now >= until) return $"time {until:yyyy-MM-ddTHH:mm}Z reached";
        if (preference.UntilUsedPercent is { } limit && MostUsedPercent(preferredQuota) is { } used && used >= limit)
            return $"{preference.Provider} quota at {used:0} percent (limit {limit})";
        return null;
    }

    /// <summary>The most used window of a quota reading; null without a usable reading.</summary>
    public static double? MostUsedPercent(QuotaSnapshot? snapshot)
    {
        var used = snapshot?.Windows.Where(window => window.UsedPct is not null).Select(window => window.UsedPct!.Value).ToArray() ?? [];
        return used.Length == 0 ? null : used.Max();
    }

    /// <summary>
    /// The worst (most used) window across every account <see cref="QuotaRoutingEvidence"/>
    /// actually observed. Two or more concurrently fresh sign-ins of one CLI leave
    /// <see cref="QuotaRoutingEvidence.Snapshot"/> null because no single account can be
    /// named, but a "stop once usage reaches X%" cap must still see the worst known
    /// reading rather than silently never apply while more than one account is active.
    /// </summary>
    public static double? MostUsedPercent(QuotaRoutingEvidence evidence)
    {
        if (evidence.Accounts.Count == 0) return MostUsedPercent(evidence.Snapshot);
        var used = evidence.Accounts.Select(MostUsedPercent).Where(pct => pct is not null)
            .Select(pct => pct!.Value).ToArray();
        return used.Length == 0 ? null : used.Max();
    }

    /// <summary>
    /// The per-selection operator switch for <paramref name="request"/>, or
    /// null when the preference does not move it.
    /// </summary>
    public static CliFallbackPreference? SwitchFor(ProviderPreference? preference, SelectionRequest request,
        DateTimeOffset now, Func<string, QuotaSnapshot?> quotaFor)
    {
        if (preference is null || request.Consumer != SelectionConsumers.Coding || request.Continuation is not null
            || request.Pins.Mode == SelectionPinMode.Hard) return null;
        var cli = request.Pins.CliType ?? CliTypes.Claude;
        if (string.Equals(cli, preference.Provider, StringComparison.OrdinalIgnoreCase)) return null;
        if (request.TaskKey is { } key && preference.Keep?.Contains(key, StringComparer.OrdinalIgnoreCase) == true) return null;
        if (EndReason(preference, now, quotaFor(preference.Provider)) is not null) return null;
        return new CliFallbackPreference(cli, true, preference.SetAt?.UtcDateTime, preference.Until?.UtcDateTime);
    }

    /// <summary>The normalized setting, or the reason it is refused.</summary>
    public static (ProviderPreference? Value, string? Error) Validate(string? provider, DateTimeOffset? until,
        int? untilUsedPercent, IReadOnlyList<string>? keep, DateTimeOffset now, string actor)
    {
        var normalized = provider?.Trim().ToLowerInvariant();
        if (normalized is null || !Providers.Contains(normalized))
            return (null, $"provider must be {string.Join(" or ", Providers)}.");
        if (until is null && untilUsedPercent is null)
            return (null, "Name when the preference ends: until (a UTC time) or untilUsedPercent.");
        if (until is { } end && end <= now) return (null, "until must lie in the future.");
        if (untilUsedPercent is < 1 or > 100) return (null, "untilUsedPercent must be from 1 to 100.");
        var keys = (keep ?? []).Select(item => item?.Trim()).Where(item => !string.IsNullOrEmpty(item))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keys.Length > MaxKeep) return (null, $"The keep list holds at most {MaxKeep} cards.");
        if (keys.Any(item => item!.Length > 100)) return (null, "A keep list entry is a card key.");
        return (new ProviderPreference(normalized, until?.ToUniversalTime(), untilUsedPercent, keys!, now, actor), null);
    }
}
