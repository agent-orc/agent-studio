using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// Why one queued delivery waits for the integration lane (AGT-5393). The
/// coordinator stores a <c>wait-reason</c> lane event each time this changes;
/// the cycle-time report reads those events instead of guessing later.
/// </summary>
public sealed record IntegrationLaneWait(string Reason, string? BlockingJobId = null,
    string? QuarantineTest = null, string? RepairCardId = null, string? Detail = null)
{
    /// <summary>Two waits are the same stored fact when everything except the free text matches.</summary>
    public bool SameFact(IntegrationLaneWait? other) => other is not null && Reason == other.Reason
        && BlockingJobId == other.BlockingJobId && QuarantineTest == other.QuarantineTest
        && RepairCardId == other.RepairCardId;
}

/// <summary>Facts of one waiting delivery at one queue observation.</summary>
public sealed record IntegrationLaneWaitFacts(
    string? QuarantineHold = null,
    string? CatalogWait = null,
    string? ConflictHolder = null,
    bool RetryBackoff = false,
    string? LastHeldOutcome = null,
    string? LastHeldReason = null,
    bool Eligible = false,
    string? AheadJobId = null);

public static class IntegrationLaneWaitReasons
{
    public const string EventKind = "wait-reason";
    public const string OtherDelivery = "otherDelivery";
    public const string Quarantine = "quarantine";
    public const string GateHostUnavailable = "gateHostUnavailable";
    public const string EnvironmentRetry = "environmentRetry";
    public const string OtherHold = "otherHold";
    public const string NotRecorded = "notRecorded";

    /// <summary>Stored reason changes per delivery sequence; the last slot records that the limit was reached.</summary>
    public const int MaxChangesPerDelivery = 32;
    public const string LimitReachedDetail = "wait reason history limit reached";

    public static readonly IReadOnlyList<string> All =
        [OtherDelivery, Quarantine, GateHostUnavailable, EnvironmentRetry, OtherHold, NotRecorded];

    public static string Label(string reason) => reason switch
    {
        OtherDelivery => "Another delivery is checked",
        Quarantine => "Quarantine",
        GateHostUnavailable => "Gate host not available",
        EnvironmentRetry => "Retry after an environment failure",
        OtherHold => "Other lane hold",
        _ => "Reason not recorded",
    };

    private static readonly Regex QuarantineBlock = new(
        @"Quarantine [^:]+: (?<test>.+?) holds .*?; repair (?<repair>[^\s.;,]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex QuarantineUnavailable = new(
        @"Waiting for (?<test>.+?) repair (?<repair>[^\s.;,]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Classifies one waiting delivery. Returns null when nothing holds it: the
    /// head of the lane with no delivery in front is about to be dequeued.
    /// </summary>
    public static IntegrationLaneWait? Classify(IntegrationLaneWaitFacts facts)
    {
        if (facts.QuarantineHold is { } hold) return FromQuarantine(hold);
        if (facts.CatalogWait is { } catalog) return new(OtherHold, Detail: Trim(catalog));
        if (facts.ConflictHolder is { } holder) return new(OtherDelivery, BlockingJobId: holder,
            Detail: "held by a conflict recovery");
        if (facts.RetryBackoff)
            return string.Equals(facts.LastHeldOutcome, "BlockedFailingArea", StringComparison.OrdinalIgnoreCase)
                ? FromQuarantine(facts.LastHeldReason ?? "")
                : new(EnvironmentRetry, Detail: Trim(facts.LastHeldReason));
        if (facts.Eligible)
            return facts.AheadJobId is { } ahead ? new(OtherDelivery, BlockingJobId: ahead) : null;
        return new(OtherHold, Detail: "not admitted to the lane");
    }

    /// <summary>Parses the test and repair card out of a quarantine hold sentence.</summary>
    public static IntegrationLaneWait FromQuarantine(string text)
    {
        var match = QuarantineBlock.Match(text);
        if (!match.Success) match = QuarantineUnavailable.Match(text);
        return new(Quarantine,
            QuarantineTest: match.Success ? match.Groups["test"].Value : null,
            RepairCardId: match.Success ? match.Groups["repair"].Value : null,
            Detail: Trim(text));
    }

    /// <summary>
    /// Whether a published wait reason names this hold: by its id, or in the list of holds that
    /// block a delivery whose changed paths are unavailable.
    /// </summary>
    public static bool NamesHold(string waitReason, ProjectTestQuarantine hold)
    {
        if (waitReason.StartsWith($"Quarantine {hold.Id}:", StringComparison.Ordinal)) return true;
        var named = $" {hold.Test} repair {hold.Card}";
        return waitReason.StartsWith("Active quarantine hold:", StringComparison.Ordinal)
            && (waitReason.Contains(named + ",", StringComparison.Ordinal) || waitReason.Contains(named + ".", StringComparison.Ordinal));
    }

    /// <summary>
    /// The wait to store for a delivery whose last stored wait was
    /// <paramref name="previous"/> after <paramref name="stored"/> changes,
    /// or null when nothing is to be stored. Bounded per delivery.
    /// </summary>
    public static IntegrationLaneWait? NextToStore(IntegrationLaneWait? current, IntegrationLaneWait? previous, int stored)
    {
        if (current is null || current.SameFact(previous) || stored >= MaxChangesPerDelivery) return null;
        return stored == MaxChangesPerDelivery - 1 ? new(NotRecorded, Detail: LimitReachedDetail) : current;
    }

    private static string? Trim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var line = value.ReplaceLineEndings(" ").Trim();
        return line.Length <= 240 ? line : line[..237] + "...";
    }
}
