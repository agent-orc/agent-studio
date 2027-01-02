using System.Globalization;

namespace AgentRunner;

/// <summary>
/// The CPU and task budget a single detached worker may consume on a shared
/// agent host.
///
/// <para>
/// AGT-2866: nothing used to bound one run's process tree. On 17.09.2026 three
/// Opus coding runs on <c>agent-runner-01</c> (12 cores, 2 coding + 2 review
/// slots) started 24, 49 and 104 CPU busy loops while reproducing a flaky test
/// "under contention" and drove the one-minute load average to 76, 35 and 41.
/// The runs themselves delivered; the collateral was a review suite that flaked
/// and a promotion gate that crawled. The role unit already carries an aggregate
/// <c>CPUQuota</c>/<c>CPUWeight</c> pair (see
/// docs/operations/haertung-verteilte-ausfuehrung/target-architecture/resource-governance.md),
/// but an aggregate cannot stop one slot from eating the whole role, and the
/// load-aware admission in <c>RUNNER_CLAIM_MAX_LOAD_PER_CORE</c> only delays the
/// <em>next</em> claim.
/// </para>
///
/// <para>
/// This record is the single derived budget. One number drives three consumers:
/// the per-worker cgroup written by <see cref="WorkerCgroup"/>, the claim
/// admission of the review daemon (<see cref="ReviewSlotAdmissionPolicy"/>), and
/// the usage line the runner reports at the end of a run. Pure on purpose, so
/// the matrix can be asserted directly.
/// </para>
/// </summary>
public sealed record WorkerResourceEnvelope(
    int HostCores,
    int TotalSlots,
    double CoresPerSlot,
    int CpuQuotaPercent,
    int CpuWeight,
    int TasksMax,
    long? MemoryMaxBytes = null,
    long? MemoryHighBytes = null)
{
    /// <summary>cgroup v2 <c>cpu.max</c> accounting period, in microseconds (the kernel default).</summary>
    public const int CpuPeriodMicroseconds = 100_000;

    /// <summary>
    /// How far above its fair share one worker may burst while its siblings are
    /// idle. The constraint on AGT-2866 was that an otherwise idle host keeps its
    /// current behaviour, and a hard fair-share ceiling would visibly slow a
    /// normal build. Two fair shares covers every measured build, test and lint
    /// tree on this fleet while still being two orders of magnitude below the
    /// 24 to 104 busy loops the envelope exists to stop.
    /// </summary>
    public const double DefaultCpuBurst = 2.0;

    public const double MinimumCpuBurst = 1.0;
    public const double MaximumCpuBurst = 8.0;

    /// <summary>A worker always gets at least one whole core, however small the host is.</summary>
    public const int MinimumCpuQuotaPercent = 100;

    /// <summary>
    /// Every worker of a role carries the same weight, so no worker can starve a
    /// sibling under contention. Cross-role priority stays where it was decided:
    /// the role unit's own <c>CPUWeight</c>.
    /// </summary>
    public const int WorkerCpuWeight = 100;

    /// <summary>
    /// The daemon leaf outranks its own workers by an order of magnitude. Lease
    /// renewal, heartbeat and log shipping are cheap and must never lose the run
    /// they are keeping alive to the CPU the run is burning.
    /// </summary>
    public const int SupervisorCpuWeight = 1000;

    /// <summary>
    /// Tasks granted per core of fair share. <c>pids.max</c> counts threads, not
    /// only processes, and a worker is a claude CLI plus a .NET test host plus
    /// MSBuild nodes plus node: the first day of the envelope (18.09.2026, 128
    /// per core, 307 per worker on a 12-core, 5-slot host) saw peaks of 243,
    /// 269 and twice the ceiling itself, with 72 and 125 refused thread starts;
    /// the second time the .NET runtime in the worker aborted with
    /// <c>PAL_SEHException</c> and the run was lost. The task ceiling is a fork
    /// bomb fuse, not a throttle: <c>cpu.max</c> is what contains busy loops.
    /// 512 per core puts a 12-core, 4-slot host at 1536 per worker, several
    /// times the observed legitimate peak and still far below what a runaway
    /// fork loop reaches.
    /// </summary>
    public const int TasksPerCore = 512;

    /// <summary>Never below what one build-and-test tree legitimately needs.</summary>
    public const int MinimumTasksMax = 1024;
    public const int MaximumTasksMax = 4096;

    /// <summary>
    /// Smallest fair share a slot may be admitted with. A host whose declared
    /// slot count leaves less than one core per slot is oversubscribed by
    /// configuration, and no cgroup can fix that.
    /// </summary>
    public const double MinimumCoresPerSlot = 1.0;

    /// <summary>
    /// AGT-4234: memory the host keeps outside every worker envelope, for the
    /// daemons, the Studio API and the page cache: this share of the host's
    /// memory, and never less than <see cref="MinimumHostMemoryReserveBytes"/>.
    /// On 27.11.2026 two test hosts reached 15 and 18 GB on a 62 GB host and
    /// pushed everything else into swap; the reserve is what the rest of the
    /// host is promised.
    /// </summary>
    public const double HostMemoryReserveFraction = 0.10;

    public const long MinimumHostMemoryReserveBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Smallest <c>memory.max</c> a worker gets, however many slots share the
    /// host: a build plus one focused test run of this repository fits in it.
    /// Many slots on a small host therefore overcommit memory on purpose; the
    /// claim admission on available memory (<see cref="HostMemoryAdmission"/>)
    /// is what keeps the sum from tipping the host.
    /// </summary>
    public const long MinimumMemoryMaxBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// <c>memory.high</c> as a share of <c>memory.max</c>: above it the kernel
    /// reclaims and throttles the worker before it has to kill anything.
    /// </summary>
    public const double MemoryHighFraction = 0.9;

    /// <summary>
    /// <c>memory.swap.max</c> of every worker. A worker that outgrows its memory
    /// is stopped inside its own envelope instead of swapping the whole host.
    /// </summary>
    public const long MemorySwapMaxBytes = 0;

    /// <summary>cgroup v2 bounds of <c>cpu.weight</c>; a boost outside them is refused, never clamped.</summary>
    public const int MinimumCpuWeight = 1;
    public const int MaximumCpuWeight = 10_000;

    /// <summary>
    /// CPU ceiling in percent of one core encoded by a cgroup v2 <c>cpu.max</c>
    /// value, or <c>null</c> for <c>max</c> (unlimited) and unparseable text.
    /// </summary>
    public static int? ParseCpuMaxPercent(string? cpuMax)
    {
        var parts = cpuMax?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: 2 }
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var quota)
            || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var period)
            || quota <= 0 || period <= 0)
            return null;
        return (int)Math.Min(int.MaxValue, quota * 100 / period);
    }

    /// <summary><c>cpu.max</c> text for a percentage ceiling at the kernel default period.</summary>
    public static string FormatCpuMax(int cpuPercent) => string.Create(
        CultureInfo.InvariantCulture,
        $"{(long)cpuPercent * CpuPeriodMicroseconds / 100} {CpuPeriodMicroseconds}");

    /// <summary>cgroup v2 <c>cpu.max</c> value, for example <c>600000 100000</c> for 600%.</summary>
    public string CpuMax => string.Create(
        CultureInfo.InvariantCulture,
        $"{(long)CpuQuotaPercent * CpuPeriodMicroseconds / 100} {CpuPeriodMicroseconds}");

    /// <summary>systemd spelling of the same ceiling, for operator-facing output.</summary>
    public string CpuQuota => string.Create(CultureInfo.InvariantCulture, $"{CpuQuotaPercent}%");

    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"cores={HostCores} slots={TotalSlots} coresPerSlot={CoresPerSlot:0.00} " +
        $"cpuQuota={CpuQuotaPercent}% cpuWeight={CpuWeight} tasksMax={TasksMax} {DescribeMemory()}");

    private string DescribeMemory() => MemoryMaxBytes is { } max
        ? $"memoryMax={FormatBytes(max)} memoryHigh={FormatBytes(MemoryHighBytes ?? max)} memorySwapMax={MemorySwapMaxBytes}"
        : "memoryMax=none";

    /// <summary>Operator-facing size, for example <c>11.2GiB</c>.</summary>
    public static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024 * 1024):0.0}GiB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024):0}MiB");

    /// <summary>
    /// <c>memory.max</c> of one worker: the host's memory minus the reserve,
    /// shared by every declared slot of both roles, at least
    /// <see cref="MinimumMemoryMaxBytes"/> and never more than the host can give
    /// without its reserve. Null when the host's memory is unknown, which leaves
    /// the worker without a memory limit, as before AGT-4234.
    /// </summary>
    public static long? MemoryMaxFor(long? hostMemoryBytes, int totalSlots)
    {
        if (hostMemoryBytes is not > 0) return null;
        var total = hostMemoryBytes.Value;
        var reserve = HostReserve(total);
        var usable = total - reserve;
        if (usable <= 0) return null;
        var share = usable / Math.Max(1, totalSlots);
        return Math.Min(Math.Max(share, MinimumMemoryMaxBytes), usable);
    }

    internal static long HostReserve(long total)
        => Math.Max(MinimumHostMemoryReserveBytes, (long)(total * HostMemoryReserveFraction));

    internal const long FullSuiteFallbackBytes = 16L * 1024 * 1024 * 1024;

    // A full suite can use a whole test host even when many coding slots are declared.
    internal static long FullRunMemoryMax(long total, long available, long? peak)
    {
        var budget = Math.Max(0, Math.Min(total, available) - HostReserve(total));
        var target = peak is > 0 ? Math.Max(MinimumMemoryMaxBytes, peak.Value * 1.5) : FullSuiteFallbackBytes;
        return Math.Min(budget, (long)Math.Min(target, long.MaxValue / 2));
    }

    /// <summary>
    /// Derive one worker's envelope from the host's core count and the slot
    /// counts the two roles declare. Both roles read the same two slot numbers,
    /// so a coding worker and a review worker on the same host agree on what one
    /// slot is worth.
    /// </summary>
    public static WorkerResourceEnvelope Compute(
        int hostCores,
        int codingSlots,
        int reviewSlots,
        double cpuBurst = DefaultCpuBurst,
        long? hostMemoryBytes = null)
    {
        var cores = Math.Max(1, hostCores);
        var slots = Math.Max(1, Math.Max(0, codingSlots) + Math.Max(0, reviewSlots));
        var burst = Math.Clamp(cpuBurst, MinimumCpuBurst, MaximumCpuBurst);
        var coresPerSlot = cores / (double)slots;

        var quota = (int)Math.Round(coresPerSlot * burst * 100, MidpointRounding.AwayFromZero);
        quota = Math.Clamp(quota, MinimumCpuQuotaPercent, cores * 100);

        var tasks = (int)Math.Round(coresPerSlot * TasksPerCore, MidpointRounding.AwayFromZero);
        tasks = Math.Clamp(tasks, MinimumTasksMax, MaximumTasksMax);

        var memoryMax = MemoryMaxFor(hostMemoryBytes, slots);
        return new WorkerResourceEnvelope(
            cores,
            slots,
            coresPerSlot,
            quota,
            WorkerCpuWeight,
            tasks,
            memoryMax,
            memoryMax is { } max ? (long)(max * MemoryHighFraction) : null);
    }

    /// <summary>
    /// The envelope this host's configuration implies. <see cref="Environment.ProcessorCount"/>
    /// is the same core count the host telemetry sampler reports, so admission and
    /// enforcement never disagree about how big the machine is. The memory is
    /// <c>MemTotal</c> of <c>/proc/meminfo</c>, the total the sampler reports.
    /// </summary>
    public static WorkerResourceEnvelope FromOptions(RunnerOptions options)
        => Compute(
            Environment.ProcessorCount,
            options.HostCodingSlots,
            options.HostReviewSlots,
            options.WorkerCpuBurst,
            ReadHostMemoryBytes());

    /// <summary><c>MemTotal</c> in bytes, or null off Linux or when <c>/proc/meminfo</c> is unreadable.</summary>
    internal static long? ReadHostMemoryBytes(string meminfo = "/proc/meminfo")
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var line in File.ReadLines(meminfo))
            {
                if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
                var value = line["MemTotal:".Length..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return value.Length > 0 && long.TryParse(value[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)
                    && kb > 0 ? kb * 1024 : null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Highest slot ceiling this host can still hand a full envelope to. The
    /// review daemon's adaptive ceiling is clamped by this, so a centrally raised
    /// recommendation can never admit more slots than there are cores to give
    /// them (AGT-2866 deliverable 3).
    /// </summary>
    public static int SlotCeilingForCores(int hostCores)
        => Math.Max(1, (int)(Math.Max(1, hostCores) / MinimumCoresPerSlot));
}
