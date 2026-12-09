using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// The memory half of host claim admission (AGT-4234). <see cref="Reason"/> is
/// one of <see cref="ClaimGateReasons"/> when the decision closes claims and
/// null otherwise; <see cref="MissingFacts"/> names memory facts the sample did
/// not carry, which are reported but never close claims on their own.
/// </summary>
public sealed record HostMemoryAdmissionDecision(
    string? Reason,
    string Detail,
    long? AvailableBytes,
    long? MinimumAvailableBytes,
    double? PressureAvg10,
    IReadOnlyList<string> MissingFacts)
{
    public bool Closed => Reason is not null;
}

/// <summary>
/// Reads memory next to load before a host accepts new work. On 27.11.2026 the
/// load gate had closed claims while the host had 8 of 62 GB available, its
/// swap full and every process stalled on memory, and nothing reacted to
/// memory. Pure, so the matrix of enough, low, pressured and missing facts is
/// asserted directly; the daemon feeds it the same fresh sample its load check
/// reads.
/// </summary>
public static class HostMemoryAdmission
{
    /// <summary>
    /// Claims close while <c>MemAvailable</c> is below this share of the host's
    /// memory. The observed host was at 12.9 percent with its swap exhausted.
    /// </summary>
    public const double MinimumAvailableFraction = 0.15;

    /// <summary>
    /// Claims close while <c>/proc/pressure/memory</c> <c>some avg10</c> is at or
    /// above this percentage: at least one task waited on memory a tenth of the
    /// last ten seconds, which on a build host means reclaim or swap.
    /// </summary>
    public const double MaximumPressureSomeAvg10 = 10.0;

    public const string AvailableFact = "available";
    public const string PressureFact = "pressure";

    public static HostMemoryAdmissionDecision Decide(HostTelemetrySample? sample)
    {
        var total = sample?.MemoryTotalBytes is > 0 ? sample.MemoryTotalBytes : null;
        var available = sample?.MemoryAvailableBytes
            ?? (total is { } known && sample?.MemoryUsedBytes is >= 0 and var used && used <= known
                ? known - used : null);
        if (available is < 0 || total is null) available = null;
        var minimum = total is { } host ? (long)(host * MinimumAvailableFraction) : (long?)null;
        var pressure = sample?.MemoryPressureAvg10 is { } value && double.IsFinite(value) && value >= 0 ? value : (double?)null;
        var missing = new List<string>(2);
        if (available is null) missing.Add(AvailableFact);
        if (pressure is null) missing.Add(PressureFact);

        if (available is { } free && minimum is { } floor && free < floor)
            return new(ClaimGateReasons.MemoryAvailable, string.Create(CultureInfo.InvariantCulture,
                    $"{ClaimGateReasons.MemoryAvailable}: {WorkerResourceEnvelope.FormatBytes(free)} available is below " +
                    $"{WorkerResourceEnvelope.FormatBytes(floor)} ({MinimumAvailableFraction * 100:0}% of the host's memory)"),
                available, minimum, pressure, missing);
        if (pressure is { } stalled && stalled >= MaximumPressureSomeAvg10)
            return new(ClaimGateReasons.MemoryPressure, string.Create(CultureInfo.InvariantCulture,
                    $"{ClaimGateReasons.MemoryPressure}: memory pressure {stalled:0.0}% (some avg10) is at or above " +
                    $"{MaximumPressureSomeAvg10:0}%"),
                available, minimum, pressure, missing);
        var detail = missing.Count == 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"memory {WorkerResourceEnvelope.FormatBytes(available!.Value)} available, pressure {pressure:0.0}%")
            : $"memory facts missing ({string.Join(", ", missing)}), not closing claims on memory";
        return new(null, detail, available, minimum, pressure, missing);
    }
}
