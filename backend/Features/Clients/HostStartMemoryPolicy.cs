using System.Globalization;

namespace AgentStudio.Clients;

/// <summary>
/// AGT-5431: paces run starts on one machine by memory. A run needs its memory
/// only minutes after it was handed out, when its first build starts, so the
/// measured free memory alone admits too many runs at once. On 27 December 2026
/// kori-docker received 14 runs in two minutes, each against a reading that
/// showed enough memory, and had none left ten minutes later.
///
/// <para>
/// Every coding run and review the machine received within the settle time
/// reserves a fixed amount. After that time the reading itself shows what the
/// run uses. An idle machine is always admitted, and a missing or stale reading
/// never holds work back.
/// </para>
/// </summary>
public static class HostStartMemoryPolicy
{
    /// <summary>Share of the total memory that must stay free after the next start.</summary>
    public const decimal MinimumFreeShare = 0.15m;

    /// <summary>A reading older than this says nothing about the machine now.</summary>
    public static readonly TimeSpan ReadingFreshFor = TimeSpan.FromMinutes(3);

    private const decimal BytesPerGiB = 1024m * 1024 * 1024;

    public static HostAdmissionVerdict Decide(HostStartMemorySettings settings, HostStartMemoryFacts facts)
    {
        if (settings.ReservedMemoryMiB <= 0)
            return Admitted("host start memory reservation is off");
        if (facts.Reading is not { TotalBytes: > 0 } reading || facts.Now - reading.ObservedAt > ReadingFreshFor)
            return Admitted("no fresh memory reading");
        if (facts.ActiveRuns <= 0)
            return Admitted("no active run on this machine");

        var reservation = settings.ReservedMemoryMiB / 1024m;
        var total = reading.TotalBytes / BytesPerGiB;
        var reserved = reservation * facts.RecentStarts;
        var remaining = reading.AvailableBytes / BytesPerGiB - reserved;
        var floor = MinimumFreeShare * total;
        if (remaining - reservation >= floor)
            return Admitted($"{GiB(remaining)} of {GiB(total)} GiB remain for the next run");

        var nextCheck = facts.OldestRecentStartAt is { } oldest
            ? (oldest + settings.SettleTime).ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : "the next memory reading";
        return new HostAdmissionVerdict(false, HostAdmissionReasons.HostStartMemory,
            $"{facts.Host}: {facts.RecentStarts} {(facts.RecentStarts == 1 ? "run" : "runs")} started in the last "
            + $"{settings.SettleMinutes} minutes reserve {GiB(reserved)} GiB; {GiB(remaining)} of {GiB(total)} GiB remain, "
            + $"the next run needs {GiB(reservation)} GiB and {GiB(floor)} GiB must stay free; next check at {nextCheck}");
    }

    private static HostAdmissionVerdict Admitted(string detail) => new(true, HostAdmissionReasons.Admitted, detail);

    private static string GiB(decimal value)
        => Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);
}

/// <summary>How much memory a started run reserves and for how long. Zero memory switches the rule off.</summary>
public sealed record HostStartMemorySettings(long ReservedMemoryMiB = 6144, int SettleMinutes = 10)
{
    public TimeSpan SettleTime => TimeSpan.FromMinutes(SettleMinutes);
}

/// <summary>One memory reading of a machine.</summary>
public sealed record HostMemoryReading(long TotalBytes, long AvailableBytes, DateTime ObservedAt);

/// <summary>Facts of one machine across all its runner identities, coding and review together.</summary>
public sealed record HostStartMemoryFacts(
    string Host,
    HostMemoryReading? Reading,
    int ActiveRuns,
    int RecentStarts,
    DateTime? OldestRecentStartAt,
    DateTime Now);
