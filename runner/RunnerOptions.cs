namespace AgentRunner;

using System.Globalization;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

/// <summary>
/// Resolved runner configuration for a single remote task run. Every value comes
/// from an environment variable (systemd-friendly) with a small set of required
/// command-line overrides for the per-task identifiers. See
/// docs/operations/setup/linux-runner-host.md for the operator-facing table.
/// </summary>
public sealed class RunnerOptions
{
    public const int ProtocolVersion = AgentStudio.TaskServer.Contracts.TaskServerProtocol.Current;

    internal IReadOnlySet<string> CodexImageTasks { get; private init; } = new HashSet<string>();
    internal IReadOnlySet<string> CodexWebTasks { get; private init; } = new HashSet<string>();

    /// <summary>Central Task Server base URL, e.g. http://127.0.0.1:5030 or the reverse-proxied central URL.</summary>
    public required string ServerUrl { get; init; }

    /// <summary>Studio API URL for red-develop containment facts when integration claims use a direct Task Server URL.</summary>
    public string? PostMergeStateUrl { get; init; }
    public bool PostMergeEnabled { get; init; } = true;

    /// <summary>AGT-5583: a post-merge check starts on this host up to this load per core.</summary>
    public double PostMergeMaxLoadPerCore { get; init; } = PostMergeClaimProtocol.MaxLoadPerCore;

    /// <summary>AGT-5583: this host is set aside for the post-merge check. Other hosts leave the windows to it.</summary>
    public bool PostMergeDedicated { get; init; }
    internal PostMergeContainer? CheckContainer { get; set; }

    /// <summary>Stable per-runner identity used as the lease owner (fencing is per task, not per pid).</summary>
    public required string RunnerId { get; init; }

    /// <summary>Human-facing runner name shown on the board (the project the board assigns, e.g. agent-runner-01).</summary>
    public required string RunnerName { get; init; }

    /// <summary>
    /// Optional pre-registered Task Server client identity. When set, startup
    /// verifies this exact identity instead of silently registering another id
    /// from <see cref="RunnerName"/>. This is the systemd-friendly onboarding
    /// path for hosts whose X-Client-Id was created before the runner install.
    /// </summary>
    public string? ClientId { get; init; }

    /// <summary>Reported hostname; defaults to the machine name.</summary>
    public required string Hostname { get; init; }

    /// <summary>Free-form label describing which backend/topology this runner serves.</summary>
    public required string BackendName { get; init; }

    /// <summary>
    /// Service role. Coding, review, gate, and integration use different registered identities,
    /// daemon loops, workspace roots, credentials, and server-side claims.
    /// </summary>
    public string Role { get; init; } = "coding";

    /// <summary>Role loop is owned by the supervised host agent after a completed drain.</summary>
    public bool HostAdapter { get; init; }

    /// <summary>Runner service credential sent as Authorization on every networked-profile request.</summary>
    public string? AuthToken { get; init; }
    public string? AuthTokenFile { get; init; }
    public string? HostCertificateFile { get; init; }
    internal bool HasServiceCredential => HostCertificateFile is not null || !string.IsNullOrWhiteSpace(AuthToken);

    // Set after protocol negotiation and carried into detached review workers.
    internal bool EnrolledRepositoryIdentity { get; set; }

    /// <summary>
    /// Explicit opt-in (<c>RUNNER_ALLOW_INSECURE_HTTP=1|true</c>) that allows a
    /// plain <c>http://</c> Task Server URL outside loopback. It exists for
    /// container networks where the Task Server is reachable only under its
    /// service name and never leaves the network (e.g.
    /// <c>http://orchestrator-api:5031</c> in docker compose). Off by default:
    /// without it every non-loopback URL must be HTTPS.
    /// </summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>
    /// Optional SHA-256 pin for a private or rehearsal Task Server certificate.
    /// Public deployments should normally rely on the operating-system trust
    /// store; the pin keeps CI and private-CA topologies explicit and fail closed.
    /// </summary>
    public string? TlsServerCertificateSha256 { get; init; }

    /// <summary>Fallback git remote for one-shot runs and the daemon startup capability probe.</summary>
    public string? GitRemote { get; init; }

    /// <summary>One task key selected for the fenced Git-read checkout canary.</summary>
    public string? WorkContainerGitReadTask { get; init; }

    /// <summary>
    /// Optional write-only URL for the daemon startup capability probe and legacy
    /// one-shot runs. Project-scoped clones always use their registry URL for both
    /// fetch and push and never inherit this fallback.
    /// </summary>
    public string? GitPushRemote { get; init; }

    /// <summary>Exact private workspace origin, checked separately from the product fallback.</summary>
    public string? WorkspaceGitRemote { get; init; }

    /// <summary>Whether workspace access must also prove a managed temporary-ref push.</summary>
    public bool WorkspaceGitRequiresPush { get; init; }

    /// <summary>Directory the runner checks the repo out into on the runner host.</summary>
    public required string WorkDir { get; init; }

    /// <summary>Host-wide ceiling for coding preparation copies, also limited by disk capacity.</summary>
    public long PreparationCopiesMaxBytes { get; init; } = RunnerPreparationCopies.DefaultMaxBytes;

    /// <summary>Combined inactive attempt budget for the review root and its stale sibling.</summary>
    public long ReviewRetentionBytes { get; init; } = ReviewWorkspaceRetention.MaximumRetainedBytes;

    /// <summary>Disposable workspace root used only by the Remote Review Executor.</summary>
    public string ReviewWorkDir { get; init; } = Path.Combine(Path.GetTempPath(), "agent-review-work");

    /// <summary>
    /// Test seam for the parent of the short attempt temp roots. Production
    /// leaves it null, so the daemon and its detached workers always agree on
    /// <see cref="ReviewAttemptTemp.DefaultBase"/> (AGT-3429).
    /// </summary>
    internal string? ReviewTempBase { get; init; }

    /// <summary>
    /// Comma-separated environment variable names admitted into review child
    /// processes. The review service account must provision them as read-only.
    /// </summary>
    public IReadOnlyList<string> ReviewCredentialEnvironment { get; init; } = [];

    /// <summary>
    /// AGT-3077: owner-only <c>git credential-store</c> file holding read-only,
    /// repository-scoped credentials for private repositories. Only the clone
    /// and fetch child processes of a review workspace receive one; review
    /// commands never do. Null keeps every clone credential-free.
    /// </summary>
    public string? ReviewGitCredentialsFile { get; init; }

    public const string RepositoryKeyFileVariable = "RUNNER_REPOSITORY_KEY_FILE";

    /// <summary>
    /// Owner-only file with this host's key for fetching GitHub App repository
    /// tokens in the local profile (scripts/github-app-host-key.sh). A networked
    /// host presents its service credential instead and needs no key.
    /// </summary>
    public string? RepositoryKeyFile { get; init; }

    /// <summary>
    /// Floor for how long a review verify command's process tree may run without
    /// clearing its CPU floor before the hang watchdog kills it and the attempt
    /// is classified <c>ReviewInfra/NoCpuProgress</c>
    /// (<c>RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS</c>). A deadlocked build blocks
    /// on a socket instead of exiting, so it would otherwise hold its review slot
    /// for the whole command budget. <c>0</c> disables the watchdog. Linux only:
    /// the tree's CPU time is read from <c>/proc</c>.
    /// <para>
    /// AGT-2851: this is a floor, not the effective window. A verify command's
    /// actual no-CPU-progress window is the larger of this value and 50% of that
    /// command's own budget (<c>RemoteReviewWorkspace.NoCpuProgressWindow</c>), so
    /// a legitimately quiet integration suite with a large budget is not killed
    /// mid-run for sitting near 0% CPU during a real test wait.
    /// </para>
    /// </summary>
    public int ReviewNoCpuProgressSeconds { get; init; } = 900;

    /// <summary>
    /// How many agent review aspects one Remote Review attempt runs at the same
    /// time (<c>RUNNER_REVIEW_ASPECT_PARALLELISM</c>, default 4). <c>1</c> keeps
    /// the serial aspect loop; values above 4 are capped at 4 (AGT-3400 PK7).
    /// The aspects share the attempt's one review slot, so this does not admit
    /// more attempts on the host.
    /// </summary>
    public int ReviewAspectParallelism { get; init; } = ReviewAspectFanOut.MaximumParallelism;

    /// <summary>
    /// How many tool steps (build, test, lint) one Remote Review attempt runs at
    /// the same time when its plan marks them independent
    /// (<c>RUNNER_REVIEW_TOOL_STEP_PARALLELISM</c>, default 3, AGT-4654). The
    /// steps share the attempt's test-envelope cores and its leased port range,
    /// so the effective number is also capped by the envelope's cores and by
    /// <see cref="ReviewToolStepLanes.MaximumLanes"/>. <c>1</c> restores the
    /// serial loop and runs every focused test filter on its own.
    /// </summary>
    public int ReviewToolStepParallelism { get; init; } = DefaultReviewToolStepParallelism;

    public const int DefaultReviewToolStepParallelism = 3;

    /// <summary>Clamps a configured value to 1 (serial) through <see cref="ReviewToolStepLanes.MaximumLanes"/>.</summary>
    public static int NormalizeToolStepParallelism(int configured)
        => Math.Clamp(configured, 1, ReviewToolStepLanes.MaximumLanes);

    /// <summary>Durable daemon slot records and detached-worker logs.</summary>
    public string StateDir { get; init; } = "";

    /// <summary>
    /// Host salvage directory owned by the coding daemon's retention sweep
    /// (AGT-2999). Only top-level worktree tarballs are retention candidates.
    /// Empty disables the sweep; the parsed service configuration defaults to
    /// <c>~/salvage</c>.
    /// </summary>
    public string SalvageDir { get; init; } = "";

    /// <summary><c>apply</c> deletes, <c>report</c> only logs what it would delete, <c>off</c> only measures.</summary>
    public string SalvageRetentionMode { get; init; } = SalvageRetentionSweeper.ModeApply;

    /// <summary>Days an entry survives after its card became completed or archived.</summary>
    public int SalvageRetentionDays { get; init; } = 14;

    /// <summary>Newest tarballs (and eligible refs) kept per card regardless of age.</summary>
    public int SalvageMaxPerCard { get; init; } = 3;

    /// <summary>Hours between retention sweeps; the first sweep runs five minutes after start.</summary>
    public int SalvageSweepHours { get; init; } = 6;

    /// <summary>
    /// AGT-3954: enclosing machines of this host as a slash-separated path,
    /// outermost first (<c>home-lab/linux-vm</c>). The structure view nests
    /// this host under them without a manifest. Empty leaves the host flat.
    /// </summary>
    public string ParentMachine { get; init; } = "";

    /// <summary>AGT-3954: name of the container this daemon runs in; empty when it runs on the machine itself.</summary>
    public string ContainerName { get; init; } = "";

    internal static string DefaultSalvageDir
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "salvage");

    /// <summary>
    /// Additional host capabilities required by every claim for this service
    /// identity, for example toolchain:dotnet, toolchain:node, or
    /// toolchain:playwright. The Task Server combines these with the role,
    /// provider, source, disk, and connectivity requirements.
    /// </summary>
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];

    /// <summary>Use the ordinary runner-host daemon with workstation-local admissions.</summary>
    public bool IsWorkstation { get; init; }

    /// <summary>Named local source roots. A local Git source must remain inside one of these roots.</summary>
    public IReadOnlyList<WorkstationRepositoryRoot> WorkstationRepositoryRoots { get; init; } = [];

    /// <summary>Executable names that must still be present when a workstation starts a claim.</summary>
    public IReadOnlyList<string> WorkstationRequiredTools { get; init; } = [];

    /// <summary>Optional declared preview origin and lifetime for result artifacts.</summary>
    public WorkstationPreview? WorkstationPreview { get; init; }

    /// <summary>Branch to check out for the run. When empty, the runner stays on <see cref="BaseBranch"/>.</summary>
    public string? Branch { get; init; }

    /// <summary>Fallback branch when the task branch is absent or unspecified.</summary>
    public required string BaseBranch { get; init; }

    /// <summary>Default provider used when a run spec does not select one.</summary>
    public string CliType { get; init; } = CliSelection.ClaudeCli;

    /// <summary>Codex binary used by the GPT-only project chat work path.</summary>
    public string CodexCliBin { get; init; } = "codex";

    /// <summary>Claude binary used when a Claude-pinned card runs on a host whose primary CLI is Codex.</summary>
    public string ClaudeCliBin { get; init; } = "claude";

    /// <summary>
    /// Lease TTL requested on acquire/renew; the server clamps to its own
    /// bounds. The 15-minute default leaves ten complete wall-clock minutes
    /// after the normal heartbeat safety margin without granting unbounded
    /// offline authority.
    /// </summary>
    public int TtlSeconds { get; init; }

    /// <summary>Heartbeat cadence; kept well under the TTL so a slow network still renews in time.</summary>
    public int HeartbeatSeconds { get; init; }

    /// <summary>
    /// TTL requested by the final renewal a review daemon sends before handing a
    /// detached worker to its replacement. It only has to outlive the restart
    /// window (systemd <c>TimeoutStopSec</c> plus start), and the Task Server
    /// clamps it to its own ceiling, so five minutes is deliberately generous.
    /// </summary>
    public int HandoffLeaseTtlSeconds { get; init; } = 300;

    /// <summary>
    /// How long <c>--drain</c> waits for busy review slots to finish before it
    /// gives up and reports the remaining attempts to the operator.
    /// </summary>
    public int DrainTimeoutSeconds { get; init; } = 3600;

    /// <summary>
    /// AGT-2863: <c>RUNNER_REVIEW_RELEASE_DRAIN</c> / <c>--review-release-drain</c>.
    /// A replacement review daemon adopts the detached workers of the previous
    /// release and, by default, claims new work beside them. With this opted in
    /// the daemon still finishes every adopted attempt but takes no new claim
    /// until the ones running a superseded build are done, so a worker-side
    /// hotfix reaches every attempt this daemon grades. Adopted workers are
    /// never killed for a release mismatch.
    /// </summary>
    public bool ReviewReleaseDrain { get; init; }

    /// <summary>
    /// AGT-3400 S4: <c>RUNNER_PACKAGE_REVIEW</c> / <c>--package-review</c>. When
    /// the per-card review claim is empty, the review daemon claims at most one
    /// shadow review package at a time. On by default; <c>0</c> turns it off.
    /// Packages form only for projects with <c>review.package: shadow</c>.
    /// </summary>
    public bool PackageReview { get; init; } = true;

    /// <summary>Hard cap on a single CLI run before the runner gives up and reports a blocked completion.</summary>
    public int RunTimeoutSeconds { get; init; }

    /// <summary>
    /// Project chat turns run in one open CLI session per conversation (E1,
    /// AGT-5167). <c>RUNNER_CHAT_SESSIONS=0</c> keeps one process per turn.
    /// </summary>
    public bool ChatSessions { get; init; } = true;

    /// <summary>Chat sessions this host keeps open at most (<c>RUNNER_CHAT_MAX_OPEN_SESSIONS</c>).</summary>
    public int ChatMaxOpenSessions { get; init; } = 8;
    public int ModelAcceptanceProbeTimeoutSeconds { get; init; } = RunnerModelAcceptanceProbe.DefaultTimeoutSeconds;

    /// <summary>
    /// Bootstrap/fallback host slot ceiling. A versioned Task Server persists
    /// the first reported value and returns the centrally managed live ceiling.
    /// </summary>
    public int HostMaxParallelism { get; init; }

    /// <summary>
    /// Coding worker slots this host offers, across roles
    /// (<c>RUNNER_HOST_CODING_SLOTS</c>). Together with
    /// <see cref="HostReviewSlots"/> it is the denominator of the per-worker
    /// resource envelope (AGT-2866): a 12-core host with 2 coding and 2 review
    /// slots offers 3 cores per slot. Both roles read both numbers, so a coding
    /// daemon and a review daemon on the same machine agree on what one slot is
    /// worth. Defaults to this service's own <see cref="HostMaxParallelism"/>,
    /// which matches the symmetric two-plus-two install. Onboarding therefore
    /// declares only the <em>other</em> role's count in each role environment
    /// file: this role's own count is <c>RUNNER_MAX_PARALLELISM</c>, so a
    /// sanctioned parallelism change moves the envelope with it instead of
    /// leaving a stale number behind. A single-role host sets the other role
    /// to 0.
    /// </summary>
    public int HostCodingSlots { get; init; }

    /// <summary>Review worker slots this host offers (<c>RUNNER_HOST_REVIEW_SLOTS</c>).</summary>
    public int HostReviewSlots { get; init; }

    /// <summary>
    /// How far above its fair share one worker may burst while the host is
    /// otherwise idle (<c>RUNNER_WORKER_CPU_BURST</c>, default 2.0). The envelope
    /// is meant to cap peaks, not to slow down a normal build on an empty host.
    /// </summary>
    public double WorkerCpuBurst { get; init; } = WorkerResourceEnvelope.DefaultCpuBurst;

    /// <summary>
    /// Escape hatch for a host whose cgroup delegation is broken
    /// (<c>RUNNER_WORKER_ENVELOPE=0</c>). Off means workers launch exactly as
    /// they did before AGT-2866, uncapped.
    /// </summary>
    public bool WorkerEnvelopeEnabled { get; init; } = true;

    /// <summary>
    /// Derived source data producer (AGT-3318): diff objects, path history and
    /// blame at result handoff and on demand. <c>RUNNER_SOURCE_FACTS_PRODUCER=0</c>
    /// turns it off on this host; the Task Server lease still admits one
    /// producer per repository across hosts.
    /// </summary>
    public bool SourceFactsProducerEnabled { get; init; } = true;

    /// <summary>Delay between empty daemon pickup polls.</summary>
    public int PollSeconds { get; init; }

    /// <summary>Hard deadline for one Task Server HTTP exchange.</summary>
    public int ServerRequestTimeoutSeconds { get; init; } = 60;

    /// <summary>
    /// Maximum time a slot-free daemon may go without starting a claim poll.
    /// The daemon exits after this deadline so the service manager can replace it.
    /// </summary>
    public int IdleWatchdogMinutes { get; init; } = 5;

    /// <summary>New claims stop when the one-minute load average divided by CPU cores exceeds this value.</summary>
    public double ClaimMaxLoadPerCore { get; init; } = 1.5;

    /// <summary>
    /// How long a review command may produce no output at all before the silence
    /// watchdog kills it (AGT-2820). Four concurrent reviews once sat on the same
    /// <c>dotnet test</c> at 0.0% CPU with nothing written for ten minutes and a
    /// host load average of 0.47; each would have held its slot for the full
    /// two-hour command budget, so one stuck batch cost eight review-hours. Set
    /// to 0 to disable the watchdog and fall back to the command budget alone.
    /// <para>
    /// AGT-2851: <c>ReviewPlanResourcePolicy</c> adds <c>--logger
    /// "console;verbosity=normal"</c> to every review <c>dotnet test</c>
    /// invocation, so a healthy run keeps printing per-test lines through a long
    /// <c>ParallelizeTestCollections=false</c> suite and this watchdog only fires
    /// on genuine silence, not on quiet default-logger output.
    /// </para>
    /// </summary>
    public int CommandSilenceWatchdogSeconds { get; init; } = 600;

    /// <summary>Continuous high-load duration required before claim admission closes.</summary>
    public int LoadGateSustainedSeconds { get; init; } = 120;

    /// <summary>
    /// AGT-3231: the zone policy state <c>agent-host zone-policy apply
    /// --execute</c> records on this host. The daemon reports it as the
    /// <c>zone-policy</c> capability; a missing file reports nothing. Only
    /// an explicit <c>RUNNER_ZONE_POLICY_STATE</c> sets it, so a host that
    /// never opted in reports no zone policy.
    /// </summary>
    public string ZonePolicyStatePath { get; init; } = "";

    /// <summary>
    /// AGT-2993: filesystem whose free space admits a compose scenario review
    /// step (the Docker data root, where its images and build cache land). When
    /// the path does not exist the review workspace's filesystem is measured.
    /// </summary>
    public string DockerDataRoot { get; init; } = "/var/lib/docker";

    /// <summary>
    /// AGT-2993: a compose scenario review step is refused as
    /// <c>ReviewInfra</c> / <c>ComposeScenarioDiskLow</c> below this percentage
    /// of free space on <see cref="DockerDataRoot"/>. <c>0</c> keeps the log
    /// line and disables the refusal.
    /// </summary>
    public int ComposeScenarioMinFreePercent { get; init; } = ComposeScenarioDiskAdmission.DefaultMinFreePercent;

    /// <summary>
    /// When set (<c>--health-check</c>), the runner only probes the Task Server's
    /// liveness and exits: 0 when the server is reachable, 4 when it is not. No task
    /// key is required. This is the readiness probe the reverse-tunnel service uses
    /// to confirm the connection before assigning work.
    /// </summary>
    public bool HealthCheckOnly { get; init; }

    /// <summary>
    /// When set (<c>--drain</c>), the process asks the running review daemon to
    /// stop claiming and waits for its slots to finish instead of starting a
    /// daemon of its own. A successful drain leaves the review role stopped;
    /// guarded replacement is a separate explicit action.
    /// </summary>
    public bool DrainOnly { get; init; }

    /// <summary>
    /// When set (<c>--restart-guard</c>), the process reports whether a plain
    /// restart would discard review gate work and exits. <c>agent-runner-deploy</c>
    /// calls it before it restarts the review unit.
    /// </summary>
    public bool RestartGuardOnly { get; init; }

    /// <summary>Overrides a refusal from <see cref="RestartGuardOnly"/> (<c>--force</c>).</summary>
    public bool Force { get; init; }

    /// <summary>
    /// Keeps the restart guard's acknowledged admission barrier in place until
    /// the replacement helper has stopped the old daemon. Operator diagnostics
    /// omit this flag and withdraw their temporary request before returning.
    /// </summary>
    public bool HoldAdmission { get; init; }

    /// <summary>
    /// The environment <see cref="Env"/> reads instead of the process
    /// environment while <see cref="Parse(string[], Func{string, string?})"/> runs.
    /// </summary>
    private static readonly AsyncLocal<Func<string, string?>?> InjectedEnvironment = new();

    private static string? Variable(string name)
        => InjectedEnvironment.Value is { } environment ? environment(name) : Environment.GetEnvironmentVariable(name);

    public static string Env(string name, string fallback = "")
    {
        if (Variable(name) is { Length: > 0 } value)
            return value;

        const string bootstrapPrefix = "RUNNER_";
        if (name.StartsWith(bootstrapPrefix, StringComparison.Ordinal)
            && Variable($"AGENT_HOST_{name[bootstrapPrefix.Length..]}") is { Length: > 0 } alias)
            return alias;

        return fallback;
    }

    public static int EnvInt(string name, int fallback)
        => int.TryParse(Env(name), out var v) && v > 0 ? v : fallback;

    /// <summary>
    /// Like <see cref="EnvInt"/> but admits <c>0</c>, so an operator can switch a
    /// guard off explicitly instead of silently getting the default back.
    /// </summary>
    public static int EnvIntAllowingZero(string name, int fallback)
        => int.TryParse(Env(name), out var v) && v >= 0 ? v : fallback;

    /// <summary>Boolean opt-in flag as operators write it in a unit file or compose env.</summary>
    private static bool OptIn(string value)
        => value.Trim() is { Length: > 0 } flag
           && (flag == "1" || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Mirror of <see cref="OptIn"/> for a guard that is on by default: only an
    /// explicit <c>0</c> / <c>false</c> switches it off, so a typo leaves the
    /// protection in place.
    /// </summary>
    private static bool OptOut(string value)
        => value.Trim() is not { Length: > 0 } flag
           || !(flag == "0" || string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase));

    private static double PostMergeLoadLimit(string value)
    {
        if (value.Trim().Length == 0) return PostMergeClaimProtocol.MaxLoadPerCore;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
            && PostMergeClaimProtocol.IsValidLoadLimit(limit)) return limit;
        throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
            $"RUNNER_POST_MERGE_MAX_LOAD_PER_CORE must be a number from {PostMergeClaimProtocol.LowestLoadLimit:0.0} to {PostMergeClaimProtocol.HighestLoadLimit:0.0}."));
    }

    public static double EnvDouble(string name, double fallback)
        => double.TryParse(
               Variable(name),
               NumberStyles.Float,
               CultureInfo.InvariantCulture,
               out var value)
           && value > 0
            ? value
            : fallback;

    /// <summary>
    /// <see cref="Parse(string[])"/> against <paramref name="environment"/>
    /// instead of the process environment, so a test sees no host variable.
    /// </summary>
    public static (RunnerOptions Options, string? TaskKey, bool Once, bool Help) Parse(
        string[] args, Func<string, string?> environment)
    {
        var previous = InjectedEnvironment.Value;
        InjectedEnvironment.Value = environment;
        try
        {
            return Parse(args);
        }
        finally
        {
            InjectedEnvironment.Value = previous;
        }
    }

    /// <summary>
    /// Build options from environment defaults, then apply <c>--key value</c> and
    /// <c>--flag</c> command-line overrides. The single positional argument (if any)
    /// is the task key. Returns the parsed task key alongside the options.
    /// </summary>
    public static (RunnerOptions Options, string? TaskKey, bool Once, bool Help) Parse(string[] args)
    {
        ProviderProcessAdmission.ParseCodexLimit(Variable(ProviderProcessAdmission.CodexLimitSetting));
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? positional = null;
        var once = true;
        var help = false;
        var healthCheck = false;
        var drain = false;
        var restartGuard = false;
        var force = false;
        var holdAdmission = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "-h" or "--help") { help = true; continue; }
            if (a == "--once") { once = true; continue; }
            if (a == "--poll") { once = false; continue; }
            if (a == "--health-check") { healthCheck = true; continue; }
            // Boolean modes must be listed here: the generic branch below treats
            // an unknown --flag as "--key value" and would swallow the next
            // argument.
            if (a == "--drain") { drain = true; continue; }
            if (a == "--restart-guard") { restartGuard = true; continue; }
            if (a == "--force") { force = true; continue; }
            if (a == "--hold-admission") { holdAdmission = true; continue; }
            // Also valid without a value, so it must not take the next option as one.
            if (a == "--post-merge-dedicated" && (i + 1 >= args.Length || args[i + 1] is not ("1" or "0" or "true" or "false")))
            {
                overrides["post-merge-dedicated"] = "1";
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var key = a[2..];
                var value = i + 1 < args.Length ? args[++i] : "";
                overrides[key] = value;
                continue;
            }
            positional ??= a;
        }

        string Val(string cliKey, string envName, string fallback = "")
            => overrides.TryGetValue(cliKey, out var v) && v.Length > 0 ? v : Env(envName, fallback);

        if (overrides.ContainsKey("auth-token"))
            throw new ArgumentException("Runner credentials are not accepted on the command line. Use RUNNER_AUTH_TOKEN_FILE or RUNNER_AUTH_TOKEN.");
        var authTokenFile = Val("auth-token-file", "RUNNER_AUTH_TOKEN_FILE").Trim();
        var directAuthToken = Env("RUNNER_AUTH_TOKEN").Trim();
        if (authTokenFile.Length > 0 && directAuthToken.Length > 0)
            throw new ArgumentException("Configure only one of RUNNER_AUTH_TOKEN_FILE or RUNNER_AUTH_TOKEN.");
        var hostCertificateFile = Val("host-certificate-file", "RUNNER_HOST_CERTIFICATE_FILE").Trim();
        if (hostCertificateFile.Length > 0 && !Path.IsPathFullyQualified(hostCertificateFile))
            throw new ArgumentException("RUNNER_HOST_CERTIFICATE_FILE must be an absolute path.");
        var hasCertificate = hostCertificateFile.Length > 0 && File.Exists(hostCertificateFile);
        var authToken = hasCertificate ? "" : authTokenFile.Length > 0 ? ReadAuthTokenFile(authTokenFile) : directAuthToken;
        if (hostCertificateFile.Length > 0 && !hasCertificate && authToken.Length == 0)
            throw new ArgumentException("Configure the host's current bearer credential for initial certificate issuance.");

        // The slot budget is derived before the object initializer because both
        // role slot counts default to this service's own ceiling.
        var hostMaxParallelism =
            overrides.TryGetValue("max-parallelism", out var maxParallelism)
            && int.TryParse(maxParallelism, out var maxParallelismValue)
            && maxParallelismValue > 0
                ? maxParallelismValue
                : EnvInt("RUNNER_MAX_PARALLELISM", 2);

        var stateDir = Val("state-dir", "RUNNER_STATE_DIR",
            Path.Combine(Val("workdir", "RUNNER_WORKDIR", Path.Combine(Path.GetTempPath(), "agent-runner-work")), ".runner-state")).Trim();
        RunnerStateRootGuard.Validate(stateDir, isImplicit: !overrides.ContainsKey("state-dir")
            && string.IsNullOrWhiteSpace(Env("RUNNER_STATE_DIR")),
            testRoot: InjectedEnvironment.Value is null ? null : Variable(RunnerStateRootGuard.TestRootVariable) ?? string.Empty);

        var options = new RunnerOptions
        {
            ServerUrl = Val("server", "RUNNER_SERVER_URL", "http://127.0.0.1:5030").TrimEnd('/'),
            PostMergeStateUrl = Val("post-merge-state-url", "RUNNER_POST_MERGE_STATE_URL").Trim() is { Length: > 0 } postMergeUrl
                ? postMergeUrl.TrimEnd('/') : null,
            RunnerId = Val("runner-id", "RUNNER_ID", $"agent-runner-{Environment.MachineName}".ToLowerInvariant()),
            RunnerName = Val("runner-name", "RUNNER_NAME", "agent-runner-01"),
            ClientId = Val("client-id", "RUNNER_CLIENT_ID").Trim() is { Length: > 0 } clientId ? clientId : null,
            Hostname = Val("hostname", "RUNNER_HOSTNAME", Environment.MachineName),
            BackendName = Val("backend-name", "RUNNER_BACKEND_NAME", "remote-runner"),
            Role = Val("role", "RUNNER_ROLE", "coding").Trim().ToLowerInvariant(),
            PostMergeEnabled = OptOut(Val("post-merge", "RUNNER_POST_MERGE_ENABLED")),
            PostMergeMaxLoadPerCore = PostMergeLoadLimit(Val("post-merge-max-load-per-core", "RUNNER_POST_MERGE_MAX_LOAD_PER_CORE")),
            PostMergeDedicated = OptIn(Val("post-merge-dedicated", "RUNNER_POST_MERGE_DEDICATED")),
            HostAdapter = OptIn(Val("host-adapter", "RUNNER_HOST_ADAPTER")),
            AuthToken = authToken.Length > 0 ? authToken : null,
            AuthTokenFile = authTokenFile.Length > 0 ? authTokenFile : null,
            HostCertificateFile = hostCertificateFile.Length > 0 ? hostCertificateFile : null,
            TlsServerCertificateSha256 = Val(
                "tls-certificate-sha256",
                "RUNNER_TLS_CERTIFICATE_SHA256").Trim() is { Length: > 0 } certificateSha
                    ? certificateSha
                    : null,
            GitRemote = Val("git-remote", "RUNNER_GIT_REMOTE").Trim() is { Length: > 0 } gitRemote ? gitRemote : null,
            WorkContainerGitReadTask = Val("work-container-git-read-task", "RUNNER_WORK_CONTAINER_GIT_READ_TASK")
                .Trim() is { Length: > 0 } gitReadTask ? gitReadTask : null,
            GitPushRemote = Val("git-push-remote", "RUNNER_GIT_PUSH_REMOTE").Trim() is { Length: > 0 } gitPushRemote ? gitPushRemote : null,
            WorkspaceGitRemote = Val("workspace-git-remote", "RUNNER_WORKSPACE_GIT_REMOTE").Trim() is { Length: > 0 } workspaceRemote ? workspaceRemote : null,
            WorkspaceGitRequiresPush = Val("workspace-git-requires-push", "RUNNER_WORKSPACE_GIT_REQUIRES_PUSH")
                .Trim().ToLowerInvariant() is "1" or "true",
            WorkDir = Val("workdir", "RUNNER_WORKDIR", Path.Combine(Path.GetTempPath(), "agent-runner-work")),
            PreparationCopiesMaxBytes = EnvInt("RUNNER_PREPARATION_COPIES_MAX_GB", 20) * 1_000_000_000L,
            ReviewRetentionBytes = (long)EnvInt("RUNNER_REVIEW_RETENTION_GIB", 20) * 1024 * 1024 * 1024,
            ReviewWorkDir = Val(
                "review-workdir",
                "RUNNER_REVIEW_WORKDIR",
                Path.Combine(Path.GetTempPath(), "agent-review-work")),
            ReviewCredentialEnvironment = Val(
                    "review-credential-env",
                "RUNNER_REVIEW_CREDENTIAL_ENV")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ReviewGitCredentialsFile = Val(
                    "review-git-credentials-file",
                    ReviewRepositoryCredentials.FileVariable)
                .Trim() is { Length: > 0 } reviewGitCredentials
                ? Path.GetFullPath(reviewGitCredentials)
                : null,
            RepositoryKeyFile = Env(RepositoryKeyFileVariable).Trim() is { Length: > 0 } repositoryKeyFile
                ? Path.GetFullPath(repositoryKeyFile)
                : null,
            ReviewNoCpuProgressSeconds = overrides.TryGetValue("review-no-cpu-progress-seconds", out var noProgress)
                                         && int.TryParse(noProgress, out var noProgressValue)
                                         && noProgressValue >= 0
                ? noProgressValue
                : EnvIntAllowingZero("RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS", 900),
            ReviewAspectParallelism = ReviewAspectFanOut.Normalize(
                overrides.TryGetValue("review-aspect-parallelism", out var aspectParallelism)
                && int.TryParse(aspectParallelism, out var aspectParallelismValue)
                && aspectParallelismValue > 0
                    ? aspectParallelismValue
                    : EnvInt("RUNNER_REVIEW_ASPECT_PARALLELISM", ReviewAspectFanOut.MaximumParallelism)),
            ReviewToolStepParallelism = NormalizeToolStepParallelism(
                overrides.TryGetValue("review-tool-step-parallelism", out var toolStepParallelism)
                && int.TryParse(toolStepParallelism, out var toolStepParallelismValue)
                && toolStepParallelismValue > 0
                    ? toolStepParallelismValue
                    : EnvInt("RUNNER_REVIEW_TOOL_STEP_PARALLELISM", DefaultReviewToolStepParallelism)),
            StateDir = stateDir,
            RequiredCapabilities = Val(
                    "required-capabilities",
                    "RUNNER_REQUIRED_CAPABILITIES")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => value.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
            IsWorkstation = OptIn(Val("workstation", "RUNNER_WORKSTATION")),
            WorkstationRepositoryRoots = WorkstationProfile.ParseRoots(
                Val("workstation-roots", "RUNNER_WORKSTATION_ROOTS")),
            WorkstationRequiredTools = WorkstationProfile.ParseTools(
                Val("workstation-tools", "RUNNER_WORKSTATION_TOOLS")),
            WorkstationPreview = WorkstationProfile.ParsePreview(
                Val("preview-origin", "RUNNER_PREVIEW_ORIGIN"),
                Val("preview-reachability", "RUNNER_PREVIEW_REACHABILITY", "operator-browser"),
                Val("preview-lifetime-seconds", "RUNNER_PREVIEW_LIFETIME_SECONDS", "3600")),
            Branch = Val("branch", "RUNNER_BRANCH") is { Length: > 0 } b ? b : null,
            BaseBranch = Val("base-branch", "RUNNER_BASE_BRANCH", "main"),
            CliType = Val("cli-type", "RUNNER_CLI_TYPE", CliSelection.ClaudeCli).Trim().ToLowerInvariant(),
            CodexCliBin = Val("codex-cli", "RUNNER_CODEX_CLI_BIN", "codex"),
            CodexImageTasks = ParseToolTasks(Variable("RUNNER_CODEX_IMAGE_TASKS")),
            CodexWebTasks = ParseToolTasks(Variable("RUNNER_CODEX_WEB_TASKS")),
            ClaudeCliBin = Val("claude-cli", "RUNNER_CLAUDE_CLI_BIN", "claude"),
            TtlSeconds = overrides.TryGetValue("ttl", out var ttl) && int.TryParse(ttl, out var ttlV) ? ttlV : EnvInt("RUNNER_TTL_SECONDS", 900),
            HeartbeatSeconds = EnvInt("RUNNER_HEARTBEAT_SECONDS", 30),
            HandoffLeaseTtlSeconds = EnvInt("RUNNER_HANDOFF_LEASE_TTL_SECONDS", 300),
            DrainTimeoutSeconds = overrides.TryGetValue("drain-timeout-seconds", out var drainTimeout)
                                          && int.TryParse(drainTimeout, out var drainTimeoutValue)
                                          && drainTimeoutValue > 0
                ? drainTimeoutValue
                : EnvInt("RUNNER_DRAIN_TIMEOUT_SECONDS", 3600),
            RunTimeoutSeconds = EnvInt("RUNNER_RUN_TIMEOUT_SECONDS", AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.DefaultSeconds),
            ChatSessions = OptOut(Val("chat-sessions", "RUNNER_CHAT_SESSIONS")),
            ChatMaxOpenSessions = EnvInt("RUNNER_CHAT_MAX_OPEN_SESSIONS", 8),
            ModelAcceptanceProbeTimeoutSeconds = Math.Min(600, EnvInt("RUNNER_MODEL_ACCEPTANCE_PROBE_TIMEOUT_SECONDS",
                RunnerModelAcceptanceProbe.DefaultTimeoutSeconds)),
            HostMaxParallelism = hostMaxParallelism,
            HostCodingSlots = EnvIntAllowingZero("RUNNER_HOST_CODING_SLOTS", hostMaxParallelism),
            HostReviewSlots = EnvIntAllowingZero("RUNNER_HOST_REVIEW_SLOTS", hostMaxParallelism),
            WorkerCpuBurst = EnvDouble(
                "RUNNER_WORKER_CPU_BURST",
                WorkerResourceEnvelope.DefaultCpuBurst),
            WorkerEnvelopeEnabled = OptOut(Val("worker-envelope", "RUNNER_WORKER_ENVELOPE")),
            SourceFactsProducerEnabled = OptOut(Val("source-facts-producer", "RUNNER_SOURCE_FACTS_PRODUCER")),
            PollSeconds = overrides.TryGetValue("poll-seconds", out var poll) && int.TryParse(poll, out var pollV) && pollV > 0
                ? pollV : EnvInt("RUNNER_POLL_SECONDS", 5),
            ServerRequestTimeoutSeconds = overrides.TryGetValue("server-request-timeout-seconds", out var requestTimeout)
                                                  && int.TryParse(requestTimeout, out var requestTimeoutValue)
                                                  && requestTimeoutValue > 0
                ? requestTimeoutValue
                : EnvInt("RUNNER_SERVER_REQUEST_TIMEOUT_SECONDS", 60),
            IdleWatchdogMinutes = overrides.TryGetValue("idle-watchdog-minutes", out var idleWatchdog)
                                      && int.TryParse(idleWatchdog, out var idleWatchdogValue)
                                      && idleWatchdogValue > 0
                ? idleWatchdogValue
                : EnvInt("RUNNER_IDLE_WATCHDOG_MINUTES", 5),
            ClaimMaxLoadPerCore = overrides.TryGetValue("claim-max-load-per-core", out var maxLoad)
                                      && double.TryParse(
                                          maxLoad,
                                          NumberStyles.Float,
                                          CultureInfo.InvariantCulture,
                                          out var maxLoadValue)
                                      && maxLoadValue > 0
                ? maxLoadValue
                : EnvDouble("RUNNER_CLAIM_MAX_LOAD_PER_CORE", 1.5),
            CommandSilenceWatchdogSeconds = EnvInt("RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS", 600),
            LoadGateSustainedSeconds = EnvInt("RUNNER_LOAD_GATE_SUSTAINED_SECONDS", 120),
            DockerDataRoot = Env("RUNNER_DOCKER_DATA_ROOT", "/var/lib/docker"),
            ZonePolicyStatePath = Env("RUNNER_ZONE_POLICY_STATE", ""),
            ComposeScenarioMinFreePercent = Math.Min(100, EnvIntAllowingZero(
                "RUNNER_COMPOSE_SCENARIO_MIN_FREE_PERCENT",
                ComposeScenarioDiskAdmission.DefaultMinFreePercent)),
            AllowInsecureHttp = OptIn(Val("allow-insecure-http", "RUNNER_ALLOW_INSECURE_HTTP")),
            ReviewReleaseDrain = OptIn(
                Val("review-release-drain", "RUNNER_REVIEW_RELEASE_DRAIN")),
            PackageReview = OptOut(Val("package-review", "RUNNER_PACKAGE_REVIEW")),
            HealthCheckOnly = healthCheck,
            DrainOnly = drain,
            RestartGuardOnly = restartGuard,
            Force = force,
            HoldAdmission = holdAdmission,
            SalvageDir = Val("salvage-dir", "RUNNER_SALVAGE_DIR", DefaultSalvageDir),
            ParentMachine = Val("parent-machine", "RUNNER_PARENT_MACHINE").Trim(),
            ContainerName = Val("container-name", "RUNNER_CONTAINER_NAME").Trim(),
            SalvageRetentionMode = Val(
                    "salvage-retention",
                    "RUNNER_SALVAGE_RETENTION",
                    SalvageRetentionSweeper.ModeApply)
                .Trim()
                .ToLowerInvariant(),
            SalvageRetentionDays = EnvInt("RUNNER_SALVAGE_RETENTION_DAYS", 14),
            SalvageMaxPerCard = EnvInt("RUNNER_SALVAGE_MAX_PER_CARD", 3),
            SalvageSweepHours = EnvInt("RUNNER_SALVAGE_SWEEP_HOURS", 6),
        };

        var serverUri = new Uri(options.ServerUrl, UriKind.Absolute);
        // Plain HTTP outside loopback stays refused unless the operator opted in
        // explicitly. The opt-in covers exactly one legitimate topology: a private
        // container network where the Task Server is addressed by service name and
        // never published outside it.
        var insecureHttpPermitted = options.AllowInsecureHttp
                                    && serverUri.Scheme == Uri.UriSchemeHttp;
        if (serverUri.Scheme != Uri.UriSchemeHttps && !serverUri.IsLoopback && !insecureHttpPermitted)
            throw new ArgumentException(
                "RUNNER_SERVER_URL must use HTTPS unless it is a loopback address. "
                + "Set RUNNER_ALLOW_INSECURE_HTTP=1 to opt in to plain HTTP on a trusted private "
                + "network (for example a container network such as http://orchestrator-api:5031).");
        if (options.HostCertificateFile is not null && serverUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("RUNNER_HOST_CERTIFICATE_FILE requires an HTTPS server URL.");
        if (!serverUri.IsLoopback && !options.HasServiceCredential)
            throw new ArgumentException("RUNNER_AUTH_TOKEN is required for a non-loopback Task Server.");
        if (options.PostMergeStateUrl is { } postMergeStateUrl)
        {
            var stateUri = new Uri(postMergeStateUrl, UriKind.Absolute);
            if (stateUri.Scheme != Uri.UriSchemeHttp && stateUri.Scheme != Uri.UriSchemeHttps
                || stateUri.Scheme == Uri.UriSchemeHttp && !stateUri.IsLoopback && !options.AllowInsecureHttp)
                throw new ArgumentException("RUNNER_POST_MERGE_STATE_URL must use HTTPS unless it is loopback or private HTTP is explicitly allowed.");
            if (options.HostCertificateFile is not null && !HostCertificateCredentialHandler.SameOrigin(serverUri, stateUri))
                throw new ArgumentException("Certificate mode requires RUNNER_POST_MERGE_STATE_URL to use the server origin.");
            if (!stateUri.IsLoopback && !options.HasServiceCredential)
                throw new ArgumentException("RUNNER_AUTH_TOKEN is required for a non-loopback post-merge state URL.");
        }
        if (options.Role is not ("coding" or "review" or "gate" or "integration" or "run-target" or "post"))
            throw new ArgumentException("RUNNER_ROLE must be 'coding', 'review', 'gate', 'integration', 'run-target', or 'post'.");
        if (options.Role is "review" or "gate"
            && string.Equals(
                Path.GetFullPath(options.WorkDir),
                Path.GetFullPath(options.ReviewWorkDir),
                StringComparison.Ordinal))
            throw new ArgumentException("Review and coding workspace roots must be different.");
        if (CliSelection.NormalizeCliType(options.CliType) is not (CliSelection.ClaudeCli or CliSelection.CodexCli))
            throw new ArgumentException("RUNNER_CLI_TYPE must be 'claude' or 'codex'.");
        foreach (var removed in new[] { "RUNNER_EXEC_ENGINE", "RUNNER_CLI_BIN", "RUNNER_CLI_ARGS", "RUNNER_CLI_RESUME_ARGS" })
        {
            if (!string.IsNullOrWhiteSpace(Env(removed)))
                throw new ArgumentException($"{removed} was removed in AGT-2373; use RUNNER_CLI_TYPE and provider-specific CLI paths.");
        }
        if (options.ReviewCredentialEnvironment.Any(WorkerEdgeCredentialBoundary.IsProtectedName))
            throw new ArgumentException("RUNNER_REVIEW_CREDENTIAL_ENV cannot include Task Server or browser-edge credentials.");
        if (options.SalvageRetentionMode is not (SalvageRetentionSweeper.ModeApply
                or SalvageRetentionSweeper.ModeReport
                or SalvageRetentionSweeper.ModeOff))
            throw new ArgumentException("RUNNER_SALVAGE_RETENTION must be 'apply', 'report', or 'off'.");
        if (!options.IsWorkstation && (options.WorkstationRepositoryRoots.Count > 0
                                       || options.WorkstationRequiredTools.Count > 0
                                       || options.WorkstationPreview is not null))
            throw new ArgumentException("Workstation roots, tools, and preview require RUNNER_WORKSTATION=1.");

        var taskKey = positional ?? (overrides.TryGetValue("task", out var tk) ? tk : null);
        return (options, string.IsNullOrWhiteSpace(taskKey) ? null : taskKey.Trim(), once, help);
    }

    private static IReadOnlySet<string> ParseToolTasks(string? value)
        => (value ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string ReadAuthTokenFile(string path)
        => ReadOwnerOnlySecretFile(path, "RUNNER_AUTH_TOKEN_FILE");

    internal static string ReadOwnerOnlySecretFile(string path, string variable)
    {
        if (!File.Exists(path)) throw new ArgumentException($"{variable} does not exist: {path}");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                throw new ArgumentException($"{variable} must not be accessible to other users.");
        }
        var token = File.ReadAllText(path).Trim();
        if (token.Length == 0) throw new ArgumentException($"{variable} is empty.");
        return token;
    }

    internal string AgyCliBin { get; init; } = "agy";
}
