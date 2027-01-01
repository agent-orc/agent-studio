using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// What one finished worker consumed, from its cgroup or the detached worker sampler.
/// AGT-4234: the memory fields are the effective <c>memory.max</c> (unknown
/// when the worker ran without a memory limit), <c>memory.peak</c> and the
/// kernel's <c>oom_kill</c> count inside this worker.
/// </summary>
internal sealed record WorkerResourceUsage(
    double CpuSeconds,
    int PeakTasks,
    long MemoryMaxBytes = WorkerCgroupPressure.Unknown,
    long MemoryPeakBytes = WorkerCgroupPressure.Unknown,
    long OomKills = WorkerCgroupPressure.Unknown,
    string Method = "cgroup")
{
    /// <summary>Peak task count is unavailable on kernels without <c>pids.peak</c>.</summary>
    public const int UnknownTasks = -1;

    public bool MemoryLimitEnforced => MemoryMaxBytes > 0;

    public WorkerResourceMeasurement? Measurement => CpuSeconds > 0 || MemoryPeakBytes > 0
        ? new(CpuSeconds > 0 ? CpuSeconds : null, MemoryPeakBytes > 0 ? MemoryPeakBytes : null, Method)
        : null;

    public string Describe()
    {
        var seconds = CpuSeconds > 0 ? CpuSeconds.ToString("0.0#####", CultureInfo.InvariantCulture) : "unknown";
        return string.Create(CultureInfo.InvariantCulture,
            $"cpuSeconds={seconds} peakTasks={(PeakTasks == UnknownTasks ? "unknown" : PeakTasks.ToString(CultureInfo.InvariantCulture))} "
            + $"memoryMax={Bytes(MemoryMaxBytes)} memoryPeak={Bytes(MemoryPeakBytes > 0 ? MemoryPeakBytes : -1)} "
            + $"oomKills={(OomKills < 0 ? "unknown" : OomKills.ToString(CultureInfo.InvariantCulture))}");
    }

    private static string Bytes(long value) => value < 0 ? "unknown" : WorkerResourceEnvelope.FormatBytes(value);
}

/// <summary>The command line that starts a worker inside its resource envelope.</summary>
internal sealed record WorkerCpuPriority(int Weight, int CpuPercent);

internal sealed record WorkerLaunch(string FileName, IReadOnlyList<string> Arguments);

internal enum WorkerAttachment
{
    Unavailable,
    Unverified,
    Failed,
    Verified,
}

internal sealed record WorkerEnvelopeObservation(WorkerAttachment Attachment, WorkerResourceUsage? Usage)
{
    /// <summary>
    /// <c>applied</c> states CPU and task enforcement, <c>memoryLimit</c> states
    /// memory enforcement (AGT-4234): a host without cgroup v2 memory control
    /// runs the worker with its CPU ceiling but reports the memory limit as
    /// not enforced on the same line.
    /// </summary>
    internal string Describe() =>
        $"applied={(Attachment == WorkerAttachment.Verified ? "yes" : "no")} "
        + $"memoryLimit={(Usage?.MemoryLimitEnforced == true ? "enforced" : "not-enforced")} "
        + $"attachment={Attachment.ToString().ToLowerInvariant()} "
        + (Usage is null ? "accounting=unavailable" : $"accounting=measured method={Usage.Method} {Usage.Describe()}"
            + (Usage.MemoryPeakBytes > 0 ? FormattableString.Invariant($" memoryPeakBytes={Usage.MemoryPeakBytes}") : ""));
}

/// <summary>
/// Why a worker may have died, read from the counters of its own cgroup
/// (AGT-2870). <c>pids.events max</c> counts the forks the kernel refused, which
/// is the difference between "the agent stopped" and "the agent was stopped by
/// its own task ceiling"; <c>memory.events</c> carries the same evidence for
/// memory pressure on hosts that delegate the controller.
/// </summary>
public sealed record WorkerCgroupPressure(
    int TasksMax,
    int PeakTasks,
    long ForksRefused,
    long MemoryHigh,
    long MemoryMax,
    long OomKills)
{
    /// <summary>The counter is unavailable on this host or kernel.</summary>
    public const int Unknown = -1;

    /// <summary>True when the kernel refused at least one fork inside this worker.</summary>
    public bool HitTaskCeiling => ForksRefused > 0;

    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"pidsMax={Format(TasksMax)} pidsPeak={Format(PeakTasks)} pidsEventsMax={Format(ForksRefused)} " +
        $"memoryEventsHigh={Format(MemoryHigh)} memoryEventsMax={Format(MemoryMax)} memoryEventsOomKill={Format(OomKills)}");

    private static string Format(long value)
        => value == Unknown ? "unknown" : value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Per-worker cgroup v2 envelope (AGT-2866).
///
/// <para><b>Mechanism.</b> The cgroup v2 API directly, inside the role unit's own
/// delegated subtree, rather than a <c>systemd-run --scope</c> transient unit.
/// Both were on the table. Scopes lose on two counts: as a non-root service
/// account the daemon needs a polkit grant for
/// <c>org.freedesktop.systemd1.manage-units</c> before it may create one, and a
/// scope lives <em>outside</em> the role unit, so every worker would escape the
/// aggregate <c>CPUQuota</c>/<c>CPUWeight</c> the role already carries and the
/// review plane would silently lose the ceiling
/// docs/.../resource-governance.md decided for it. A delegated subtree needs no
/// privilege beyond the service account's own cgroup and nests the per-worker
/// ceiling <em>under</em> the role aggregate, which is what "the envelope only
/// caps peaks" requires.</para>
///
/// <para><b>Layout.</b> Below the unit cgroup: <c>daemon/</c> holds the daemon
/// itself, and one <c>worker-&lt;id&gt;/</c> per detached worker carries
/// <c>cpu.max</c>, <c>cpu.weight</c> and <c>pids.max</c>. cgroup v2 forbids a
/// cgroup from holding processes and distributing controllers at the same time,
/// so the daemon has to sit in a leaf. systemd puts it there through
/// <c>DelegateSubgroup=daemon</c>; the daemon never moves itself, because the
/// kernel then refuses to place the replacement daemon of a
/// <c>KillMode=process</c> restart back into the still-live unit cgroup.</para>
///
/// <para><b>Why this survives AGT-2750.</b> <c>KillMode=process</c> leaves
/// detached workers running across a daemon restart. Their cgroups are ordinary
/// directories in a subtree systemd promised not to touch (<c>Delegate=</c>), and
/// the unit cgroup cannot be removed while those processes live in it, so the
/// replacement daemon finds the same directories and reads the same
/// <c>cpu.stat</c>. Unlike <c>PrivateTmp=true</c>, a cgroup is not a mount: there
/// is nothing to unmount from under a surviving worker. The envelope is also
/// applied by the worker itself (<see cref="Wrap"/> writes its own pid into
/// <c>cgroup.procs</c> and then <c>exec</c>s), so the recorded pid stays the
/// worker's pid and every existing reattachment proof keeps working.</para>
///
/// <para>Every failure here is non-fatal and logged: a host without cgroup v2
/// delegation runs exactly as it did before, only without the envelope.</para>
/// </summary>
internal sealed class WorkerCgroup
{
    private static readonly AsyncLocal<TestCommandCgroupOwner?> ReviewCommandOwner = new();

    internal static async Task<T> RunReviewCommandsAsync<T>(string? parent, Func<Task<T>> execute)
    {
        var previous = ReviewCommandOwner.Value;
        ReviewCommandOwner.Value = new(parent);
        try { return await execute(); }
        finally { ReviewCommandOwner.Value = previous; }
    }

    internal static AgentStudio.TaskServer.Contracts.TestCommandEnvelope PrepareTestCommand(
        IReadOnlyDictionary<string, string> declared, Action<string> log, string? home = null, string? temp = null,
        AgentStudio.TaskServer.Contracts.TestEnvelopeDefinition? definition = null, string? reservedCgroup = null,
        int? processorCount = null, AgentStudio.TaskServer.Contracts.TestCommandMemoryLimit? memory = null,
        string? containerCgroup = null)
        => new(declared, log, home, temp, definition, reservedCgroup, processorCount, ReviewCommandOwner.Value, memory, containerCgroup: containerCgroup);

    internal static AgentStudio.TaskServer.Contracts.TestCommandMemoryLimit TestCommandMemory(
        WorkContainers.HostMemory host, long? peak)
        => CommandMemoryLimit(WorkerResourceEnvelope.FullRunMemoryMax(host.TotalBytes, host.AvailableBytes, peak));

    internal static AgentStudio.TaskServer.Contracts.TestCommandMemoryLimit CommandMemoryLimit(long max)
        => new(PageAlignedMemory(max), PageAlignedMemory((long)(max * WorkerResourceEnvelope.MemoryHighFraction)),
            WorkerResourceEnvelope.MemorySwapMaxBytes);

    internal const string DefaultMountRoot = "/sys/fs/cgroup";
    internal const string DaemonLeafName = "daemon";
    internal const string WorkerPrefix = "worker-";
    internal const string RequiredControllers = "+cpu +pids";

    /// <summary>Marker written next to <c>spec.json</c> so a replacement daemon finds the same cgroup.</summary>
    internal const string MarkerFileName = "cgroup.path";
    private const string ReviewCommandsMarker = "review-command-cgroup.path";
    private const string ReviewCommandsPrefix = "worker-review-commands-";
    private const string WorkerAttachmentFile = "worker-cgroup-attachment";

    /// <summary>
    /// Attaches the worker to its cgroup and then replaces itself with the real
    /// command, so the worker is inside its envelope from its first instruction
    /// and no child can be forked ahead of the cap. <c>$$</c> is the shell's own
    /// pid, which <c>exec</c> preserves.
    /// </summary>
    internal const string AttachScript =
        "printf '%s\\n' \"$$\" >\"$1\" 2>/dev/null || "
        + "printf '[runner] worker cgroup attach failed: %s\\n' \"$1\" >&2; "
        + "shift; exec \"$@\"";

    // Host-owned commands must never fall back into the daemon's leaf.
    internal const string RequiredAttachScript =
        "printf '%s\\n' \"$$\" >\"$1\" 2>/dev/null || { echo 'worker cgroup attach failed' >&2; exit 125; }; shift; exec \"$@\"";

    private const string DetachedAttachScript =
        "printf '%s\\n' \"$$\" >\"$1\" 2>/dev/null && : >\"$2\" || exit 125; shift 2; exec \"$@\"";

    // The kernel accepts the move of this shell's PID before exec preserves it.
    // Record the result before the worker can publish an identity or result.
    private const string WorkerAttachScript =
        "status=failed; "
        + "if { printf '%s\\n' \"$$\" >\"$1\"; } 2>/dev/null; then status=verified; "
        + "else printf '[runner] worker cgroup attach failed: %s\\n' \"$1\" >&2; fi; "
        + "if ! printf '%s %s\\n' \"$$\" \"$status\" >\"$2\"; then status=unverified; fi; "
        + "if [ \"$3\" = required ] && [ \"$status\" != verified ]; then exit 125; fi; "
        + "shift 3; exec \"$@\"";

    internal void WrapStart(System.Diagnostics.ProcessStartInfo start, string attachmentReceipt)
    {
        var launch = LaunchDetached(start.FileName, start.ArgumentList.ToArray(), this, attachmentReceipt);
        start.FileName = launch.FileName;
        start.ArgumentList.Clear();
        foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
    }

    private static readonly object ResolveGate = new();
    private static string? _delegationRoot;
    private static bool _delegationResolved;

    private WorkerCgroup(string directory, WorkerResourceEnvelope envelope, bool required)
    {
        CgroupDirectory = directory;
        Envelope = envelope;
        Required = required;
    }

    internal string CgroupDirectory { get; }
    internal WorkerResourceEnvelope Envelope { get; }
    private bool Required { get; }
    internal string ProcsPath => Path.Combine(CgroupDirectory, "cgroup.procs");

    // ---------------------------------------------------------------- boundary

    /// <summary>
    /// True when this host can carry per-worker envelopes at all. Linux with a
    /// unified hierarchy; everything else keeps the pre-AGT-2866 launch.
    /// </summary>
    internal static bool IsSupported
        => OperatingSystem.IsLinux() && File.Exists(Path.Combine(DefaultMountRoot, "cgroup.controllers"));

    // ------------------------------------------------------------ coordination

    /// <summary>
    /// State the per-worker resource envelope this daemon generation will
    /// apply, then clear worker cgroups from a previous generation whose
    /// processes are gone. A cgroup that still holds a surviving detached
    /// worker is not empty and is therefore never swept.
    ///
    /// <para>AGT-2868: the same startup pass empties the unit cgroup itself
    /// first. Processes that no worker owns any more otherwise prevent
    /// delegation for the rest of the host's life.</para>
    /// </summary>
    internal static bool AnnounceEnvelope(
        RunnerOptions options,
        IEnumerable<string> retainedWorkerDirectories,
        StraySweepContext strays,
        string uncappedWorkerDescription,
        Action<string> log)
    {
        if (!options.WorkerEnvelopeEnabled)
        {
            log("worker resource envelope disabled by RUNNER_WORKER_ENVELOPE=0; "
                + $"{uncappedWorkerDescription} run uncapped");
            return false;
        }

        var envelope = WorkerResourceEnvelope.FromOptions(options);
        log($"worker resource envelope {envelope.Describe()} "
            + $"(coding={options.HostCodingSlots} review={options.HostReviewSlots} "
            + $"burst={options.WorkerCpuBurst:0.0}x)");
        var root = EnsureDelegationRoot(log, strays);
        if (root is not null)
        {
            SweepAbandoned(root, retainedWorkerDirectories, log);
            log(DescribeMemoryControl(root, envelope));
        }
        return root is not null;
    }

    /// <summary>
    /// Prepare the whole envelope for one worker: resolve the delegated subtree
    /// once per process, create the worker cgroup, write the limits, and record
    /// the path in the worker directory. Returns null when the host cannot carry
    /// an envelope, after logging exactly why.
    /// </summary>
    internal static WorkerCgroup? TryPrepare(
        RunnerOptions options,
        string workerDirectory,
        Action<string> log,
        PhysicalHostGrant? grant = null,
        string? reviewParent = null)
    {
        if (grant is not null)
            return PreparePhysical(options, workerDirectory, grant, log, reviewParent);
        if (!options.WorkerEnvelopeEnabled) return null;
        if (reviewParent is null && !IsSupported)
        {
            log($"[runner] worker resource envelope unavailable: no cgroup v2 hierarchy at {DefaultMountRoot}");
            return null;
        }

        var root = reviewParent ?? EnsureDelegationRoot(log);
        if (root is null) return null;

        return TryCreate(
            root,
            workerDirectory,
            NameFor(workerDirectory),
            WorkerResourceEnvelope.FromOptions(options),
            log);
    }

    internal static WorkerCgroup PreparePhysical(RunnerOptions options, string workerDirectory,
        PhysicalHostGrant grant, Action<string> log, string? reviewParent = null)
    {
        var root = options.WorkerEnvelopeEnabled && IsSupported
            ? reviewParent ?? EnsureDelegationRoot(log) : null;
        if (root is null)
            throw new PhysicalLaunchException(grant, "The role has no delegated cgroup v2 subtree.");
        var localEnvelope = WorkerResourceEnvelope.FromOptions(options);
        var envelope = localEnvelope with
        {
            CpuQuotaPercent = grant.HalfCores * 50,
            TasksMax = grant.Limits?.TasksMax ?? localEnvelope.TasksMax,
        };
        return TryCreate(root, workerDirectory, NameFor(workerDirectory), envelope, log,
                   grant.Limits, required: true)
            ?? throw new PhysicalLaunchException(grant, "The delegated cgroup refused the launch limits.");
    }

    /// <summary>
    /// Stable cgroup name for a worker directory. The leaf alone is not unique
    /// (a same-session resume nests <c>resume-1</c> under its attempt), so the
    /// full path is folded in. Deterministic, so a replacement daemon that
    /// reattaches derives the same name.
    /// </summary>
    internal static string NameFor(string workerDirectory)
    {
        var full = Path.GetFullPath(workerDirectory);
        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(full));
        return $"{Sanitize(Path.GetFileName(Path.TrimEndingDirectorySeparator(full)))}-{Convert.ToHexString(digest)[..8].ToLowerInvariant()}";
    }

    /// <summary>
    /// Resolve (once) the cgroup directory this daemon may create children in,
    /// stepping into the <c>daemon/</c> leaf first when systemd has not already
    /// placed us in one.
    ///
    /// <para><paramref name="strays"/> is supplied by the daemon's startup
    /// announcement and by nobody else. Resolution is cached, so the sweep it
    /// carries runs exactly once per daemon generation, before the first worker
    /// asks for an envelope (AGT-2868).</para>
    /// </summary>
    internal static string? EnsureDelegationRoot(Action<string> log, StraySweepContext? strays = null)
    {
        lock (ResolveGate)
        {
            if (_delegationResolved) return _delegationRoot;
            _delegationResolved = true;
            var relative = ReadSelfCgroupRelativePath();
            if (relative is null)
            {
                log("[runner] worker resource envelope unavailable: /proc/self/cgroup has no unified entry");
                return _delegationRoot = null;
            }
            _delegationRoot = TryPrepareDelegationRoot(DefaultMountRoot, relative, log, strays);
            return _delegationRoot;
        }
    }

    /// <summary>
    /// Filesystem seam over <see cref="EnsureDelegationRoot"/>: everything below
    /// is plain directory and file work, so a test can point
    /// <paramref name="mountRoot"/> at a temporary directory and assert on the
    /// exact values written.
    /// </summary>
    internal static string? TryPrepareDelegationRoot(
        string mountRoot,
        string selfCgroupRelativePath,
        Action<string> log,
        StraySweepContext? strays = null)
    {
        var own = Path.GetFullPath(Path.Combine(
            mountRoot,
            selfCgroupRelativePath.TrimStart('/')));
        // The daemon must already be in its leaf, placed there by systemd's
        // DelegateSubgroup=. It deliberately never moves itself: once a unit
        // cgroup distributes controllers, the kernel refuses to put a process
        // back into it (EBUSY), and KillMode=process keeps that cgroup alive
        // across a restart. A daemon that stepped aside by hand would therefore
        // make its own replacement unstartable for as long as one worker
        // survived. systemd >= 254 is the floor for this directive.
        if (!string.Equals(Path.GetFileName(own), DaemonLeafName, StringComparison.Ordinal))
        {
            log(
                $"[runner] worker resource envelope unavailable: this daemon runs in '{own}', "
                + $"not in a '{DaemonLeafName}' subgroup. Add 'Delegate=cpu pids' and "
                + $"'DelegateSubgroup={DaemonLeafName}' to the agent-host unit (systemd 254 or "
                + "newer) and reload systemd; runs continue uncapped until then.");
            return null;
        }
        var root = Path.GetDirectoryName(own)!;
        // Only a systemd service cgroup is ours to delegate. A user session
        // scope or a container root would otherwise be reshaped by a process
        // that does not own it.
        if (!Path.GetFileName(root).EndsWith(".service", StringComparison.Ordinal))
        {
            log(
                $"[runner] worker resource envelope unavailable: '{root}' is not a systemd "
                + "service cgroup, so there is no delegated subtree to carve workers out of");
            return null;
        }

        try
        {
            if (!File.Exists(Path.Combine(root, "cgroup.subtree_control")))
                throw new IOException($"{root} is not a cgroup v2 directory");
            // AGT-2868: processes no worker owns any more sit directly in the
            // unit cgroup on every host that has run before, and cgroup v2
            // refuses the controller write below while any of them is there.
            // Emptying the cgroup first is what makes delegation succeed on a
            // used host instead of logging applied=no for the rest of its life.
            if (strays is not null) UnitCgroupStraySweep.Sweep(root, strays, log);
            EnableControllers(root);
            // The daemon leaf outranks its workers so lease renewal cannot be
            // starved by the run it is keeping alive.
            TryWrite(Path.Combine(own, "cpu.weight"), FormatId(WorkerResourceEnvelope.SupervisorCpuWeight));
            return root;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log(
                $"[runner] worker resource envelope unavailable: cannot delegate {root} "
                + $"({exception.Message}). Add 'Delegate=cpu pids' to the agent-host unit "
                + "and reload systemd; runs continue uncapped until then.");
            return null;
        }
    }

    /// <summary>Create and configure one worker cgroup below an already delegated root.</summary>
    internal static WorkerCgroup? TryCreate(
        string delegationRoot,
        string workerDirectory,
        string workerName,
        WorkerResourceEnvelope envelope,
        Action<string> log,
        PhysicalLaunchLimits? limits = null,
        bool required = false,
        Action<string>? createDirectory = null)
    {
        var directory = Path.Combine(delegationRoot, WorkerPrefix + Sanitize(workerName));
        var created = false;
        try
        {
            if (required && Directory.Exists(directory))
                throw new IOException("The previous worker cgroup still exists.");
            if (limits is not null) EnableControllers(delegationRoot, memory: true);
            if (createDirectory is null) Directory.CreateDirectory(directory);
            else createDirectory(directory);
            created = true;
            var cpuMax = Path.Combine(directory, "cpu.max");
            var pidsMax = Path.Combine(directory, "pids.max");
            if (!File.Exists(cpuMax) || !File.Exists(pidsMax))
                throw new IOException(
                    "the cpu and pids controllers are not delegated to this subtree");
            File.WriteAllText(cpuMax, envelope.CpuMax);
            File.WriteAllText(Path.Combine(directory, "cpu.weight"), FormatId(envelope.CpuWeight));
            File.WriteAllText(pidsMax, FormatId(envelope.TasksMax));
            if (limits is not null)
            {
                var memoryMax = Path.Combine(directory, "memory.max");
                if (!File.Exists(memoryMax))
                    throw new IOException("The memory controller is not delegated to this subtree.");
                File.WriteAllText(memoryMax, limits.MemoryBytes.ToString(CultureInfo.InvariantCulture));
                var swap = Path.Combine(directory, "memory.swap.max");
                if (File.Exists(swap)) File.WriteAllText(swap, "0");
                // Linux rounds down to the system page size.
                var expectedMemory = PageAlignedMemory(limits.MemoryBytes);
                if (expectedMemory == 0 || ReadCounter(memoryMax) != expectedMemory)
                    throw new IOException("The kernel did not apply the memory ceiling.");
            }
            else if (envelope.MemoryMaxBytes is not null)
                ApplyMemoryLimit(delegationRoot, directory, envelope, log);
            if (required && (File.ReadAllText(cpuMax).Trim() != envelope.CpuMax
                             || ReadCounter(pidsMax) != envelope.TasksMax))
                throw new IOException("The kernel did not apply the CPU or task ceiling.");
            if (required && !EffectiveCeilingsMatch(directory, envelope, limits))
                throw new IOException("The effective cgroup ceilings do not match the launch grant.");
            Directory.CreateDirectory(workerDirectory);
            File.WriteAllText(Path.Combine(workerDirectory, MarkerFileName), directory);
            return new WorkerCgroup(directory, envelope, required);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"[runner] worker resource envelope not applied at {directory}: {exception.Message}");
            if (created) TryRemove(directory);
            return null;
        }
    }

    /// <summary>
    /// AGT-4234: write the worker's memory ceiling: no swap, <c>memory.high</c>
    /// below <c>memory.max</c>, and <c>memory.max</c> itself, which the kernel
    /// enforces by killing a process inside this worker only. Best effort like
    /// the rest of the envelope: a host whose unit does not delegate the memory
    /// controller keeps the CPU and task ceiling, and the worker-envelope line
    /// reports <c>memoryLimit=not-enforced</c>.
    /// </summary>
    internal static bool ApplyMemoryLimit(
        string delegationRoot, string directory, WorkerResourceEnvelope envelope, Action<string> log)
    {
        if (envelope.MemoryMaxBytes is not { } max) return false;
        try
        {
            EnableMemoryController(delegationRoot);
            var memoryMax = Path.Combine(directory, "memory.max");
            if (!File.Exists(memoryMax))
                throw new IOException("the memory controller is not delegated to this subtree");
            var swap = Path.Combine(directory, "memory.swap.max");
            if (File.Exists(swap))
                File.WriteAllText(swap, WorkerResourceEnvelope.MemorySwapMaxBytes.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(Path.Combine(directory, "memory.high"),
                PageAlignedMemory(envelope.MemoryHighBytes ?? max).ToString(CultureInfo.InvariantCulture));
            var expected = PageAlignedMemory(max);
            File.WriteAllText(memoryMax, expected.ToString(CultureInfo.InvariantCulture));
            if (ReadCounter(memoryMax) != expected)
                throw new IOException("the kernel did not apply memory.max");
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"[runner] worker memory limit not enforced at {directory}: {exception.Message}");
            return false;
        }
    }

    /// <summary>Startup statement of memory enforcement, next to the CPU envelope announcement.</summary>
    internal static string DescribeMemoryControl(string delegationRoot, WorkerResourceEnvelope envelope)
    {
        if (envelope.MemoryMaxBytes is not { } max)
            return "[runner] worker memory limit not enforced: the host memory size is unknown";
        string controllers;
        try { controllers = File.ReadAllText(Path.Combine(delegationRoot, "cgroup.controllers")); }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            controllers = string.Empty;
        }
        return controllers.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("memory", StringComparer.Ordinal)
            ? $"[runner] worker memory limit enforced memoryMax={WorkerResourceEnvelope.FormatBytes(max)}"
            : $"[runner] worker memory limit not enforced: {delegationRoot} has no cgroup v2 memory controller. "
              + "Add 'Delegate=cpu pids memory' to the agent-host unit and reload systemd; "
              + "workers keep their CPU and task ceiling until then.";
    }

    private static void EnableMemoryController(string root)
    {
        var path = Path.Combine(root, "cgroup.subtree_control");
        if (!File.Exists(path)) return;
        if (File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("memory", StringComparer.Ordinal))
            return;
        File.WriteAllText(path, "+memory");
    }

    // ------------------------------------------------------------ pure decision

    /// <summary>
    /// Wrap a launch so the started process joins <paramref name="procsPath"/>
    /// and then becomes the requested command. The pid the caller observes is
    /// the worker's pid, because <c>exec</c> keeps it.
    /// </summary>
    internal static WorkerLaunch Launch(
        string fileName,
        IReadOnlyList<string> arguments,
        WorkerCgroup? cgroup)
        => cgroup is null
            ? new WorkerLaunch(fileName, arguments)
            : Wrap(cgroup.ProcsPath, fileName, arguments, cgroup.Required);

    internal static WorkerLaunch LaunchDetached(string fileName, IReadOnlyList<string> arguments,
        WorkerCgroup? cgroup, string? attachmentReceipt)
        => attachmentReceipt is null || cgroup is null
            ? Launch(fileName, arguments, cgroup)
            : new("/bin/sh", ["-c", DetachedAttachScript, "agent-host-worker", cgroup.ProcsPath,
                attachmentReceipt, fileName, .. arguments]);

    internal static WorkerLaunch LaunchWorker(string fileName, IReadOnlyList<string> arguments,
        WorkerCgroup? cgroup, string workerDirectory)
    {
        var receipt = Path.Combine(workerDirectory, WorkerAttachmentFile);
        File.Delete(receipt);
        if (cgroup is null) File.Delete(Path.Combine(workerDirectory, MarkerFileName));
        return cgroup is null
            ? new(fileName, arguments)
            : new("/bin/sh", ["-c", WorkerAttachScript, "agent-host-worker", cgroup.ProcsPath,
                receipt, cgroup.Required ? "required" : "optional", fileName, .. arguments]);
    }

    internal async Task<ProcessResult> RunPhysicalAsync(PhysicalHostGrant grant,
        string fileName, IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string?> environment, CancellationToken ct, Action<string>? onOutput = null,
        TimeSpan? outputDrainAfterExit = null, Action<Task>? onTerminationPending = null)
    {
        var receiptDirectory = Directory.CreateTempSubdirectory("agent-cgroup-attach-");
        try
        {
            var receipt = Path.Combine(receiptDirectory.FullName, "attached");
            var launch = LaunchDetached(fileName, arguments, this, receipt);
            VerifyEffective(grant);
            var result = await ProcessRunner.RunAsync(launch.FileName, launch.Arguments, workingDirectory,
                onStdOut: onOutput, onStdErr: onOutput, environment: environment, clearEnvironment: true,
                isolateProcessGroup: true, ct: ct, outputDrainAfterExit: outputDrainAfterExit,
                onTerminationPending: onTerminationPending);
            if (!File.Exists(receipt))
                throw new PhysicalLaunchException(grant, "Gate command did not confirm cgroup attachment.");
            return result;
        }
        finally { receiptDirectory.Delete(recursive: true); }
    }

    internal static void ConfirmWorkerAttachment(System.Diagnostics.Process process, PhysicalHostGrant? grant,
        string workerDirectory)
    {
        if (grant is null) return;
        SpinWait.SpinUntil(() => ReadWorkerAttachment(workerDirectory, process.Id) is
            WorkerAttachment.Verified or WorkerAttachment.Failed || process.HasExited, TimeSpan.FromSeconds(5));
        if (ReadWorkerAttachment(workerDirectory, process.Id) == WorkerAttachment.Verified) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        throw new PhysicalLaunchException(grant, "The detached worker did not confirm cgroup attachment.");
    }

    internal static WorkerLaunch Wrap(string procsPath, string fileName, IReadOnlyList<string> arguments, bool requireAttachment = false)
    {
        var wrapped = new List<string>(arguments.Count + 4)
        {
            "-c",
            requireAttachment ? RequiredAttachScript : AttachScript,
            "agent-host-worker",
            procsPath,
            fileName,
        };
        wrapped.AddRange(arguments);
        return new WorkerLaunch("/bin/sh", wrapped);
    }

    // ------------------------------------------------------- bounded side effects

    internal static string? PrepareReviewCommands(string workerDirectory, string? delegationRoot, Action<string> log)
    {
        var marker = Path.Combine(workerDirectory, ReviewCommandsMarker);
        if (Exists(marker))
            throw new IOException("The previous review command cgroup has not been released.");
        if (delegationRoot is null) return null;

        var parent = Path.Combine(delegationRoot, ReviewCommandNamePrefix(workerDirectory) + Guid.NewGuid().ToString("N"));
        // Publish the exact generation path before creating anything that can hold a process.
        var temporary = marker + ".tmp";
        File.WriteAllText(temporary, parent);
        File.Move(temporary, marker);
        try
        {
            Directory.CreateDirectory(parent);
            EnableControllers(parent);
            // Delegate memory through both levels before the worker or a command
            // can allocate. CPU and task limits still work on CPU-only units.
            try
            {
                if (File.Exists(Path.Combine(delegationRoot, "memory.current")))
                {
                    EnableMemoryController(delegationRoot);
                    EnableMemoryController(parent);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log($"Review memory controller unavailable: {exception.Message}");
            }
            return parent;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log($"Review command cgroup unavailable: {exception.Message}");
            return null;
        }
    }

    internal static bool TryReleaseReviewFor(string workerDirectory, PhysicalHostGrant? grant, Action<string> log,
        out int killed, string? delegationRoot = null, Action<string>? removeDirectory = null)
    {
        killed = 0;
        try
        {
            var root = delegationRoot ?? ReviewDelegationRoot();
            var marker = Path.Combine(workerDirectory, ReviewCommandsMarker);
            var parent = Exists(marker) ? File.ReadAllText(marker) : null;
            if (parent is not null && (!IsReviewCommandParent(workerDirectory, root, parent)
                || !ProcessSignalGuard.MayEmptyCgroup(parent, root, "review-command-cgroup-release", log)))
                throw new IOException("The review command cgroup is outside the expected attempt path.");

            var name = WorkerPrefix + Sanitize(NameFor(workerDirectory));
            var worker = root is null ? null : Path.Combine(root, name);
            var recordedWorker = ReadMarker(workerDirectory);
            // Older generations placed the worker directly under the unit.
            if (parent is not null && recordedWorker == Path.Combine(parent, name))
                worker = recordedWorker;
            if (recordedWorker is not null && recordedWorker != worker)
                throw new IOException("The review worker cgroup is outside the expected attempt path.");
            if (grant is not null && worker is null)
                throw new IOException("Cannot verify physical review cleanup without the delegated subtree.");

            var remove = removeDirectory ?? (path => Directory.Delete(path));
            // Stop the worker first so it cannot start another command during cleanup.
            if (worker is not null && Exists(worker))
                killed += DrainReviewCgroup(worker, log, remove);

            if (parent is null) return true;
            if (Exists(parent)) killed += DrainReviewCgroup(parent, log, remove);
            File.Delete(marker);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"review cgroup cleanup pending worker={NameFor(workerDirectory)}: {exception.Message}");
            return false;
        }
    }

    private static int DrainReviewCgroup(string directory, Action<string> log, Action<string> remove)
    {
        var killed = 0;
        try
        {
            foreach (var child in Directory.GetDirectories(directory))
                killed += DrainReviewCgroup(child, log, remove);
            killed += KillResidents(directory, log, verifyMembership: true);
            // The kernel refuses rmdir for populated cgroups or remaining children.
            remove(directory);
        }
        catch (DirectoryNotFoundException) { }
        return killed;
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static bool IsReviewCommandParent(string workerDirectory, string? root, string parent)
    {
        var prefix = ReviewCommandNamePrefix(workerDirectory);
        var name = Path.GetFileName(parent);
        return root is not null && name.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[prefix.Length..], "N", out _)
            && parent == Path.Combine(root, name);
    }

    private static string ReviewCommandNamePrefix(string workerDirectory)
        => ReviewCommandsPrefix + NameFor(workerDirectory) + "-";

    private static string? ReviewDelegationRoot()
    {
        if (!OperatingSystem.IsLinux() || ReadSelfCgroupRelativePath() is not { } relative) return null;
        var own = Path.GetFullPath(Path.Combine(DefaultMountRoot, relative.TrimStart('/')));
        var root = Path.GetDirectoryName(own);
        return Path.GetFileName(own) == DaemonLeafName && Path.GetFileName(root)?.EndsWith(".service", StringComparison.Ordinal) == true
            ? root : null;
    }

    internal static WorkerAttachment ReadWorkerAttachment(string workerDirectory, int? pid)
    {
        try
        {
            if (pid is > 0)
            {
                var receipt = File.ReadAllText(Path.Combine(workerDirectory, WorkerAttachmentFile));
                if (receipt == FormattableString.Invariant($"{pid} verified\n")) return WorkerAttachment.Verified;
                if (receipt == FormattableString.Invariant($"{pid} failed\n")) return WorkerAttachment.Failed;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return ReadMarker(workerDirectory) is null ? WorkerAttachment.Unavailable : WorkerAttachment.Unverified;
    }

    internal static WorkerEnvelopeObservation ObserveWorker(string workerDirectory, int? pid)
    {
        var attachment = ReadWorkerAttachment(workerDirectory, pid);
        var counters = attachment == WorkerAttachment.Failed ? null : ReadUsageFor(workerDirectory);
        if (counters is not null && attachment == WorkerAttachment.Verified)
            return new(attachment, counters);
        return WorkerProcessAccounting.Read(workerDirectory, pid) ?? new(attachment, counters);
    }

    /// <summary>
    /// What the worker in this directory consumed, or null when it ran without an
    /// envelope. Must be read before <see cref="ReleaseFor"/> removes the cgroup.
    /// </summary>
    internal static WorkerResourceUsage? ReadUsageFor(string workerDirectory)
    {
        var directory = ReadMarker(workerDirectory);
        if (directory is null || ReadUsage(directory) is not { } usage) return null;

        // The generation parent includes the worker and every command, even
        // after command removal. Keep limit and task evidence from the leaf.
        var owner = Path.GetDirectoryName(directory);
        if (owner is not null && IsReviewCommandParent(workerDirectory, Path.GetDirectoryName(owner), owner))
        {
            var total = ReadUsage(owner);
            return usage with
            {
                CpuSeconds = total?.CpuSeconds ?? WorkerCgroupPressure.Unknown,
                MemoryPeakBytes = total?.MemoryPeakBytes ?? WorkerCgroupPressure.Unknown,
            };
        }

        // Pre-upgrade siblings have additive CPU but no joint high-water mark.
        var marker = Path.Combine(workerDirectory, ReviewCommandsMarker);
        try
        {
            if (!File.Exists(marker)) return usage;
            var parent = File.ReadAllText(marker);
            if (IsReviewCommandParent(workerDirectory, owner, parent)
                && ReadUsage(parent) is { } commands)
                return usage with
                {
                    CpuSeconds = usage.CpuSeconds >= 0 && commands.CpuSeconds >= 0
                        ? usage.CpuSeconds + commands.CpuSeconds : WorkerCgroupPressure.Unknown,
                    MemoryPeakBytes = WorkerCgroupPressure.Unknown,
                };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return usage with { MemoryPeakBytes = WorkerCgroupPressure.Unknown };
    }

    /// <summary>
    /// The pressure counters of the worker in this directory, or null when it ran
    /// without an envelope. Like <see cref="ReadUsageFor"/> this has to be read
    /// before <see cref="ReleaseFor"/> removes the cgroup.
    /// </summary>
    internal static WorkerCgroupPressure? ReadPressureFor(string workerDirectory)
    {
        var directory = ReadMarker(workerDirectory);
        return directory is null ? null : ReadPressure(directory);
    }

    internal static WorkerCgroupPressure? ReadPressure(string cgroupDirectory)
    {
        try
        {
            if (!Directory.Exists(cgroupDirectory)) return null;
            var memory = ReadEventCounters(
                Path.Combine(cgroupDirectory, "memory.events"),
                ["high", "max", "oom_kill"]);
            return new WorkerCgroupPressure(
                (int)ReadCounter(Path.Combine(cgroupDirectory, "pids.max")),
                ReadTaskPeak(cgroupDirectory),
                ReadEventCounters(Path.Combine(cgroupDirectory, "pids.events"), ["max"])[0],
                memory[0],
                memory[1],
                memory[2]);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static WorkerResourceUsage? ReadUsage(string cgroupDirectory)
    {
        try
        {
            var microseconds = ReadEventCounters(Path.Combine(cgroupDirectory, "cpu.stat"), ["usage_usec"])[0];
            var peak = ReadCounter(Path.Combine(cgroupDirectory, "memory.peak"));
            return microseconds < 0 && peak <= 0 ? null : new WorkerResourceUsage(
                microseconds < 0 ? WorkerCgroupPressure.Unknown : microseconds / 1_000_000d,
                ReadTaskPeak(cgroupDirectory),
                ReadCounter(Path.Combine(cgroupDirectory, "memory.max")),
                peak,
                ReadEventCounters(Path.Combine(cgroupDirectory, "memory.events"), ["oom_kill"])[0]);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The cgroup of the worker in this directory, or null when it runs without an envelope.</summary>
    internal static string? DirectoryFor(string workerDirectory)
        => ReadMarker(workerDirectory) is { } directory
           && ProcessSignalPolicy.ForCgroup(directory, _delegationRoot).IsAllowed ? directory : null;

    /// <summary>The delegated unit cgroup this daemon resolved at start, or null without delegation.</summary>
    internal static string? DelegationRoot
    {
        get { lock (ResolveGate) return _delegationRoot; }
    }

    /// <summary>
    /// The memory limits, the <c>high</c> counter and the pressure of one cgroup
    /// (AGT-5623). Null when the cgroup is gone or the kernel publishes no
    /// pressure for it; a limit of <c>max</c> reads as unknown.
    /// </summary>
    internal static WorkerMemoryReading? ReadMemory(string cgroupDirectory)
    {
        try
        {
            var path = Path.Combine(cgroupDirectory, "memory.pressure");
            if (!File.Exists(path)) return null;
            var pressure = File.ReadAllLines(path);
            if (HostTelemetrySampler.ParsePressureSome(pressure, "avg10=") is not { } avg10
                || HostTelemetrySampler.ParsePressureSome(pressure, "avg60=") is not { } avg60)
                return null;
            return new WorkerMemoryReading(
                ReadCounter(Path.Combine(cgroupDirectory, "memory.max")),
                ReadCounter(Path.Combine(cgroupDirectory, "memory.high")),
                ReadEventCounters(Path.Combine(cgroupDirectory, "memory.events"), ["high"])[0],
                avg10,
                avg60);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Raises <c>memory.max</c> and then <c>memory.high</c> of one running worker
    /// (AGT-5623) and returns null, or the reason the kernel refused. The hard
    /// limit goes first, because a soft limit above it would let the worker run
    /// into a kill. A refused soft limit puts the hard limit back.
    /// </summary>
    internal static string? RaiseMemoryLimit(string cgroupDirectory, long previousMaxBytes, long maxBytes, long highBytes)
    {
        var memoryMax = Path.Combine(cgroupDirectory, "memory.max");
        var memoryHigh = Path.Combine(cgroupDirectory, "memory.high");
        try
        {
            File.WriteAllText(memoryMax, maxBytes.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(memoryHigh, highBytes.ToString(CultureInfo.InvariantCulture));
            if (ReadCounter(memoryMax) == maxBytes && ReadCounter(memoryHigh) == highBytes) return null;
            TryWrite(memoryMax, previousMaxBytes.ToString(CultureInfo.InvariantCulture));
            return "the kernel did not apply the raised limits";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryWrite(memoryMax, previousMaxBytes.ToString(CultureInfo.InvariantCulture));
            return exception.Message;
        }
    }

    internal static PhysicalCgroupObservation? ObservePhysicalFor(string workerDirectory)
        => ReadMarker(workerDirectory) is { } directory ? ObservePhysical(directory) : null;

    internal static void LogPhysical(string workerDirectory, PhysicalHostGrant? grant, Action<string> log)
    {
        if (grant is null || ReadMarker(workerDirectory) is not { } directory) return;
        var observed = ObservePhysical(directory);
        log($"physical-launch host={grant.HostId} version={grant.AllocationVersion} "
            + $"worker={NameFor(workerDirectory)} halfCores={grant.HalfCores} "
            + $"limits={System.Text.Json.JsonSerializer.Serialize(observed)}");
    }

    private static bool EffectiveCeilingsMatch(string directory, WorkerResourceEnvelope envelope,
        PhysicalLaunchLimits? limits)
        => ObservePhysical(directory) is { } actual
           && actual.CpuMax == envelope.CpuMax && actual.TasksMax == envelope.TasksMax
           && (limits is null || actual.MemoryMaxBytes == PageAlignedMemory(limits.MemoryBytes));

    /// <summary>
    /// Rechecks the effective ceilings, ancestors included, right before a launch
    /// into a cgroup prepared earlier, so an ancestor lowered in between cannot
    /// start the worker below the grant the authority charged.
    /// </summary>
    internal void VerifyEffective(PhysicalHostGrant grant)
    {
        if (!EffectiveCeilingsMatch(CgroupDirectory, Envelope, grant.Limits))
            throw new PhysicalLaunchException(grant,
                "The effective cgroup ceilings no longer match the launch grant.");
    }

    /// <summary>
    /// The CPU priority a worker cgroup currently carries (AGT-4302), read back
    /// from the kernel files. <c>null</c> when the directory is not a delegated
    /// cgroup v2 worker with the cpu controller, which callers must report as an
    /// unsupported system rather than guess.
    /// </summary>
    internal static WorkerCpuPriority? ReadCpuPriority(string cgroupDirectory)
    {
        try
        {
            var weightPath = Path.Combine(cgroupDirectory, "cpu.weight");
            var maxPath = Path.Combine(cgroupDirectory, "cpu.max");
            if (!File.Exists(weightPath) || !File.Exists(maxPath)) return null;
            var weight = ReadCounter(weightPath);
            var cpu = WorkerResourceEnvelope.ParseCpuMaxPercent(File.ReadAllText(maxPath));
            if (weight <= 0 || cpu is null) return null;
            return new WorkerCpuPriority((int)weight, cpu.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes weight and ceiling into one worker cgroup and returns what the
    /// kernel reports afterwards, so the caller records effective, not requested,
    /// values. Only <c>cpu.weight</c> and <c>cpu.max</c> are touched.
    /// </summary>
    internal static WorkerCpuPriority? WriteCpuPriority(string cgroupDirectory, WorkerCpuPriority priority)
    {
        try
        {
            File.WriteAllText(Path.Combine(cgroupDirectory, "cpu.max"),
                WorkerResourceEnvelope.FormatCpuMax(priority.CpuPercent));
            File.WriteAllText(Path.Combine(cgroupDirectory, "cpu.weight"), FormatId(priority.Weight));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return ReadCpuPriority(cgroupDirectory);
    }

    /// <summary><c>some avg10</c> of a cgroup's <c>cpu.pressure</c>, or <c>null</c> when unpublished.</summary>
    internal static double? ReadCpuPressureAvg10(string cgroupDirectory)
    {
        try
        {
            var path = Path.Combine(cgroupDirectory, "cpu.pressure");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadAllLines(path))
            {
                if (!line.StartsWith("some ", StringComparison.Ordinal)) continue;
                foreach (var field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (field.StartsWith("avg10=", StringComparison.Ordinal)
                        && double.TryParse(field["avg10=".Length..], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var value))
                        return value;
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static PhysicalCgroupObservation? ObservePhysical(string directory)
    {
        try
        {
            var throttle = ReadEventCounters(Path.Combine(directory, "cpu.stat"), ["nr_throttled", "throttled_usec"]);
            string? cpuMax = null;
            var memoryMax = -1L;
            var tasksMax = -1L;
            var cpuRatio = double.PositiveInfinity;
            for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
            {
                var cpu = PostMergeEnvelopeProbe.ReadCpuMax(parent.FullName);
                var parts = cpu?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts is { Length: 2 } && long.TryParse(parts[0], out var quota)
                    && long.TryParse(parts[1], out var period) && period > 0 && quota / (double)period < cpuRatio)
                {
                    cpuRatio = quota / (double)period;
                    cpuMax = cpu;
                }
                memoryMax = MinimumLimit(memoryMax, ReadCounter(Path.Combine(parent.FullName, "memory.max")));
                tasksMax = MinimumLimit(tasksMax, ReadCounter(Path.Combine(parent.FullName, "pids.max")));
                if (parent.FullName == DefaultMountRoot) break;
            }
            return new(cpuMax, memoryMax, tasksMax, throttle[0], throttle[1]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static long PageAlignedMemory(long bytes)
        => bytes / Environment.SystemPageSize * Environment.SystemPageSize;

    private static long MinimumLimit(long left, long right)
        => left < 0 ? right : right < 0 ? left : Math.Min(left, right);

    /// <summary>
    /// Tear down the worker cgroup of a finished run and return how many
    /// processes were still in it. Silent when there was none.
    ///
    /// <para>AGT-2868: a worker's process tree is its cgroup, so whatever is
    /// still in <c>worker-&lt;attempt&gt;/</c> after the worker wrote its
    /// terminal result is a leftover by definition, whether it is an MSBuild
    /// node, a <c>qs-dev-stack</c> fixture, a dev server, or a file watcher.
    /// Before this, such a process was reparented to init, kept the run's
    /// working directory alive, and survived every later daemon restart because
    /// <c>KillMode=process</c> deliberately does not touch it. The count is
    /// reported on the <c>worker-envelope</c> line so a fixture that leaks is
    /// visible in the journal instead of only in a cgroup listing days
    /// later.</para>
    /// </summary>
    internal static int ReleaseFor(string workerDirectory, Action<string>? log = null)
    {
        var directory = ReadMarker(workerDirectory);
        if (directory is null) return 0;
        // AGT-2870: the path comes from a file on disk, so it is input, not a
        // constant. Writing cgroup.kill one level up would take the daemon and
        // every sibling worker with it, so a marker that does not name a
        // worker-* directory below this daemon's delegated root is refused.
        if (!ProcessSignalGuard.MayEmptyCgroup(
                directory, _delegationRoot, $"worker-cgroup-release worker={NameFor(workerDirectory)}", log))
            return 0;
        var killed = KillResidents(directory, log);
        TryRemove(directory);
        return killed;
    }

    internal static int ReleasePhysical(string workerDirectory, PhysicalHostGrant grant, Action<string> log)
    {
        var root = EnsureDelegationRoot(log);
        if (root is null)
            throw new PhysicalLaunchException(grant, "Cannot verify cgroup cleanup without the delegated subtree.");
        var directory = Path.Combine(root, WorkerPrefix + NameFor(workerDirectory));
        // Derive the target independently of the marker. A crash can leave a
        // cgroup behind before its marker is written.
        var killed = Directory.Exists(directory) ? KillResidents(directory, log) : 0;
        if (!TryRemove(directory))
            throw new PhysicalLaunchException(grant, "The worker cgroup has not been removed.");
        return killed;
    }

    /// <summary>
    /// Kill everything left in one worker cgroup and return how many processes
    /// that was. <c>cgroup.kill</c> (kernel 5.14 and newer) kills the whole
    /// subtree atomically, which is the only variant a forking leftover cannot
    /// escape; older kernels fall back to a signal per pid.
    /// </summary>
    internal static int KillResidents(string cgroupDirectory, Action<string>? log = null, bool verifyMembership = false)
    {
        var procs = Path.Combine(cgroupDirectory, "cgroup.procs");
        var residents = ReadResidentPids(procs);
        if (residents.Count == 0 && !verifyMembership) return 0;

        var killSwitch = Path.Combine(cgroupDirectory, "cgroup.kill");
        if (!TryWriteValue(killSwitch, "1"))
            foreach (var pid in residents)
            {
                if (verifyMembership)
                    ProcessSignalGuard.TryKillLinuxProcess(pid, proc => IsCgroupMember(proc, cgroupDirectory),
                        $"review-cgroup-resident cgroup={Path.GetFileName(cgroupDirectory)}", log);
                else
                    TryKill(pid, cgroupDirectory, log);
            }

        // The kernel reaps asynchronously, and rmdir below refuses while the
        // cgroup is still populated. A short bounded wait keeps the directory
        // from being left behind for the next generation's sweep.
        for (var attempt = 0; attempt < 20 && ReadResidentPids(procs).Count > 0; attempt++)
            Thread.Sleep(50);
        return residents.Count;
    }

    private static bool IsCgroupMember(string procDirectory, string cgroupDirectory)
    {
        try
        {
            return File.ReadLines(Path.Combine(procDirectory, "cgroup"))
                .Any(line => line.StartsWith("0::/", StringComparison.Ordinal)
                    && Path.Combine(DefaultMountRoot, line[4..]) == cgroupDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Remove <c>worker-*</c> cgroups left behind by a previous daemon
    /// generation. Two things are protected: a cgroup that still holds a
    /// surviving detached worker is not empty, so the kernel refuses the
    /// removal, and a cgroup belonging to a slot this daemon is about to adopt
    /// is retained by name so its usage counters survive to be reported even if
    /// its worker finished while the daemon was down.
    /// </summary>
    internal static void SweepAbandoned(
        string delegationRoot,
        IEnumerable<string> retainedWorkerDirectories,
        Action<string> log)
    {
        var retained = retainedWorkerDirectories
            .Select(directory => WorkerPrefix + NameFor(directory))
            .ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(delegationRoot, WorkerPrefix + "*"))
            {
                var name = Path.GetFileName(directory);
                if (retained.Contains(name) || name.StartsWith(ReviewCommandsPrefix, StringComparison.Ordinal)) continue;
                if (!TryRemove(directory)) continue;
                log($"[runner] removed abandoned worker cgroup {Path.GetFileName(directory)}");
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A sweep is hygiene only; the next one gets another chance.
        }
    }

    // -------------------------------------------------------------------- local

    private static int ReadTaskPeak(string cgroupDirectory)
    {
        foreach (var candidate in new[] { "pids.peak", "pids.current" })
        {
            var path = Path.Combine(cgroupDirectory, candidate);
            if (!File.Exists(path)) continue;
            if (int.TryParse(
                    File.ReadAllText(path).Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var peak))
                return peak;
        }
        return WorkerResourceUsage.UnknownTasks;
    }

    /// <summary>
    /// One numeric cgroup knob. The literal <c>max</c> (no limit configured) and
    /// a missing file are both reported as unknown rather than as a number.
    /// </summary>
    private static long ReadCounter(string path)
    {
        if (!File.Exists(path)) return WorkerCgroupPressure.Unknown;
        return long.TryParse(
            File.ReadAllText(path).Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : WorkerCgroupPressure.Unknown;
    }

    /// <summary>
    /// Selected rows of a cgroup <c>*.events</c> file ("&lt;key&gt; &lt;count&gt;" per
    /// line), in the order the keys were requested. A key the kernel does not
    /// publish stays unknown, which is not the same as zero.
    /// </summary>
    private static long[] ReadEventCounters(string path, IReadOnlyList<string> keys)
    {
        var counters = new long[keys.Count];
        Array.Fill(counters, WorkerCgroupPressure.Unknown);
        if (!File.Exists(path)) return counters;
        foreach (var line in File.ReadAllLines(path))
        {
            var separator = line.IndexOf(' ');
            if (separator <= 0) continue;
            var key = line[..separator];
            var index = -1;
            for (var candidate = 0; candidate < keys.Count; candidate++)
                if (string.Equals(keys[candidate], key, StringComparison.Ordinal)) index = candidate;
            if (index < 0) continue;
            if (long.TryParse(
                    line[(separator + 1)..].Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var value))
                counters[index] = value;
        }
        return counters;
    }

    private static string? ReadMarker(string workerDirectory)
    {
        try
        {
            var marker = Path.Combine(workerDirectory, MarkerFileName);
            if (!File.Exists(marker)) return null;
            var path = File.ReadAllText(marker).Trim();
            return path.Length > 0 && Directory.Exists(path) ? path : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static void EnableControllers(string root, bool memory = false)
    {
        var path = Path.Combine(root, "cgroup.subtree_control");
        if (!File.Exists(path)) return;
        var enabled = File.ReadAllText(path);
        if (enabled.Contains("cpu", StringComparison.Ordinal)
            && enabled.Contains("pids", StringComparison.Ordinal)
            && (!memory || enabled.Contains("memory", StringComparison.Ordinal)))
            return;
        File.WriteAllText(path, memory ? RequiredControllers + " +memory" : RequiredControllers);
    }

    private static bool TryRemove(string directory)
    {
        try
        {
            // rmdir on a cgroup fails while it still holds processes, which is
            // exactly the protection a surviving detached worker needs.
            if (Directory.Exists(directory)) Directory.Delete(directory);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<int> ReadResidentPids(string procsPath)
    {
        try
        {
            if (!File.Exists(procsPath)) return [];
            return File.ReadAllLines(procsPath)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .Select(line => int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                    ? pid
                    : 0)
                .Where(pid => pid > 0)
                .Distinct()
                .ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static bool TryWriteValue(string path, string value)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.WriteAllText(path, value);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The fallback for kernels without <c>cgroup.kill</c>: one signal per listed
    /// member. Already gone, or not ours to kill, is not an error - the next
    /// generation's startup sweep sees whatever survives. AGT-2870 routes it
    /// through the shared guard so a truncated or malformed <c>cgroup.procs</c>
    /// line cannot become a broadcast pid.
    /// </summary>
    private static void TryKill(int pid, string cgroupDirectory, Action<string>? log)
        => ProcessSignalGuard.TryKillSingle(
            pid, $"worker-cgroup-resident cgroup={Path.GetFileName(cgroupDirectory)}", log: log);

    private static void TryWrite(string path, string value)
    {
        try { if (File.Exists(path)) File.WriteAllText(path, value); }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best effort: a missing knob is not worth failing a run over.
        }
    }

    internal static string? ReadSelfCgroupRelativePath()
    {
        try
        {
            foreach (var line in File.ReadAllLines("/proc/self/cgroup"))
            {
                if (!line.StartsWith("0::", StringComparison.Ordinal)) continue;
                var relative = line[3..].Trim();
                if (relative.Length > 0) return relative;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    private static string FormatId(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>cgroup directory names are filenames: keep them short and boring.</summary>
    internal static string Sanitize(string name)
    {
        var sanitized = new string(name
            .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-')
            .ToArray())
            .Trim('-');
        if (sanitized.Length == 0) sanitized = "unnamed";
        return sanitized.Length <= 96 ? sanitized : sanitized[..96];
    }
}
