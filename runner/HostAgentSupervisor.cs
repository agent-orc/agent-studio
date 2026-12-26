using AgentStudio.CliHosting;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed record HostAgentRoleConfiguration(
    string EnvironmentFile,
    string HomeDirectory,
    IReadOnlyList<string>? AdditionalEnvironmentFiles = null);
public sealed record HostAgentConfiguration(
    string StateDirectory,
    HostAgentRoleConfiguration Coding,
    HostAgentRoleConfiguration Review,
    HostAgentRoleConfiguration? Post = null,
    HostAgentRoleConfiguration? Gate = null);
public sealed record HostAgentRoleState(
    bool Enabled,
    string RunnerId,
    string StateDirectory,
    string? LegacyDrainId,
    int? LegacyProcessId,
    DateTime ChangedAtUtc);
public sealed record HostAgentState(Dictionary<string, HostAgentRoleState> Roles);
public sealed record HostAttemptInventoryEntry(
    string Role,
    string AttemptId,
    string LeaseId,
    long Fence,
    long AuthorityEpoch,
    string Phase,
    int? ProcessId,
    PhysicalHostGrant? PhysicalGrant = null,
    PhysicalCgroupObservation? EffectiveLimits = null,
    bool ProcessUnknown = false);
public sealed record HostAttemptInventory(DateTime ObservedAtUtc, IReadOnlyList<HostAttemptInventoryEntry> Attempts)
{
    public IReadOnlyList<HostReservationTotals> Reservations => Attempts
        .Select(attempt => attempt.PhysicalGrant).OfType<PhysicalHostGrant>()
        .GroupBy(grant => grant.HostId, StringComparer.Ordinal)
        .Select(host => new HostReservationTotals(host.Key, host.Sum(grant => (long)grant.HalfCores),
            host.Sum(grant => grant.Limits?.MemoryBytes ?? 0),
            host.Sum(grant => (long)(grant.Limits?.TasksMax ?? 0)))).ToArray();
}

public sealed record HostReservationTotals(string PhysicalHostId, long HalfCores, long MemoryBytes, long TasksMax);

/// <summary>
/// One OS-supervised host service owns the coding and review adapters and
/// the optional post and gate adapters. Each
/// adapter runs in a child process to preserve its own CLI home and existing
/// Task Server registration, renewal, report, and crash recovery semantics.
/// The coding adapter publishes placement for the shared registration host ID.
/// The host inventory is a projection of those durable role records, never a
/// second lease store.
/// </summary>
public static class HostAgentSupervisor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static IEnumerable<string> RolesOf(HostAgentConfiguration config)
    {
        yield return "coding";
        yield return "review";
        if (config.Post is not null) yield return "post";
        if (config.Gate is not null) yield return "gate";
    }
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendUnixSignal(int pid, int signal);
    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadUnixLink(string path, byte[] buffer, nuint size);

    public static async Task<int> ExecuteAsync(string[] args, Action<string> log, CancellationToken ct)
    {
        if (args.Length < 2 || args[0] is not ("run" or "migrate-role" or "drain-role" or "enable-role" or "prepare-role" or "rollback-role" or "inventory"))
            throw new ArgumentException("Usage: agent-host host-agent <run|migrate-role|drain-role|enable-role|prepare-role|rollback-role|inventory> <config.json> [coding|review|post|gate]");
        var operation = args[0];
        var config = JsonSerializer.Deserialize<HostAgentConfiguration>(File.ReadAllText(args[1]), Json)
                     ?? throw new InvalidDataException("Host agent configuration is empty.");
        var role = args.Length > 2 ? args[2] : null;
        var roles = RolesOf(config).ToArray();
        if (operation is not ("run" or "inventory") && !roles.Contains(role, StringComparer.Ordinal))
            throw new ArgumentException("A configured coding, review, post or gate role is required.");
        Directory.CreateDirectory(config.StateDirectory);
        var options = roles.ToDictionary(item => item, item => ParseRole(config, item), StringComparer.Ordinal);
        if (options.TryGetValue("gate", out var gate))
            ValidateGateIsolation(config, options, gate);
        if (options.TryGetValue("post", out var post)
            && (options.Values.Count(item => item.RunnerId == post.RunnerId) > 1
                || options.Values.Count(item => Path.GetFullPath(item.StateDir) == Path.GetFullPath(post.StateDir)) > 1
                || !string.Equals(post.Hostname, options["coding"].Hostname, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The post adapter needs its own runner identity and state directory on the same host.");
        if (options["coding"].RunnerId == options["review"].RunnerId
            || Path.GetFullPath(options["coding"].StateDir) == Path.GetFullPath(options["review"].StateDir))
            throw new InvalidOperationException("Coding and review must have separate runner identities and state directories.");
        if (Path.GetFullPath(config.Coding.HomeDirectory) == Path.GetFullPath(config.Review.HomeDirectory))
            throw new InvalidOperationException("Coding and review must have separate provider CLI homes.");
        if (!string.Equals(options["coding"].Hostname, options["review"].Hostname, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(options["coding"].ServerUrl, options["review"].ServerUrl, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Host adapters must use the same physical host and Task Server.");

        if (operation == "inventory")
        {
            log(JsonSerializer.Serialize(CaptureInventory(options), Json));
            return 0;
        }
        if (operation == "run") return await RunAsync(config, options, log, ct);
        using var roleControlLock = new FileStream(
            Path.Combine(config.StateDirectory, $"{role}.control.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var chosen = options[role!];
        if (operation == "prepare-role")
            return PrepareRole(config, role!, chosen, log);
        if (operation == "migrate-role" && role == "gate")
            throw new ArgumentException("Use enable-role to start a newly enrolled gate adapter.");
        if (operation == "migrate-role" && role == "post")
            return EnablePostRole(config, chosen, log);
        if (operation == "migrate-role")
            return await MigrateRoleAsync(config, role!, chosen, log, ct);
        if (operation == "drain-role" || operation == "rollback-role")
        {
            var drained = await DrainRoleAsync(config, role!, chosen, log, ct);
            if (drained != 0 || operation == "drain-role") return drained;
            // Only after the host adapter is gone may the legacy service claim again.
            if (role == "review") ReviewDrainGuard.ClearDrainState(chosen.StateDir);
            else if (role is "post" or "gate") HostRoleDrainControl.Clear(chosen.StateDir, role);
            else CodingDrainGuard.Clear(chosen.StateDir);
            log(role == "gate"
                ? "role=gate rollback ready"
                : $"role={role} rollback ready; start the old role service explicitly");
            return 0;
        }
        return EnableRole(config, role!, chosen, log);
    }

    private static void ValidateGateIsolation(HostAgentConfiguration config,
        IReadOnlyDictionary<string, RunnerOptions> options, RunnerOptions gate)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var useUnixIdentity = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        var gateState = useUnixIdentity ? null : ResolveStateDirectory(gate.StateDir);
        var gateIdentity = useUnixIdentity ? ReadUnixStateDirectoryIdentity(gate.StateDir) : default;
        bool SharesGateState(string path)
        {
            if (!useUnixIdentity) return pathComparer.Equals(gateState, ResolveStateDirectory(path));

            var otherIdentity = ReadUnixStateDirectoryIdentity(path);
            if (gateIdentity.Directory != otherIdentity.Directory) return false;

            return string.Equals(gateIdentity.Suffix, otherIdentity.Suffix, StringComparison.Ordinal)
                || (OperatingSystem.IsMacOS()
                    && string.Equals(gateIdentity.Suffix, otherIdentity.Suffix, StringComparison.OrdinalIgnoreCase)
                    && !MacFileMetadata.HasCaseSensitiveNames(gateIdentity.ExistingPath!));
        }

        if (SharesGateState(config.StateDirectory)
            || options.Any(item => item.Key != "gate" && (item.Value.RunnerId == gate.RunnerId
                || SharesGateState(item.Value.StateDir)))
            || !string.Equals(gate.Hostname, options["coding"].Hostname, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(gate.ServerUrl, options["coding"].ServerUrl, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The gate adapter needs its own runner identity and state directory on the same host and Task Server.");
    }

    private static ((uint Device, uint DeviceMinor, ulong Inode) Directory, string ExistingPath, string Suffix)
        ReadUnixStateDirectoryIdentity(string path)
    {
        const int noEntry = 2; // ENOENT
        var missing = new Stack<string>();
        // Match the managed file operations on the configured path. From here on,
        // only the kernel may interpret traversal components in symlink targets.
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        byte[]? linkBuffer = null;
        var links = 0;
        while (true)
        {
            var error = ReadUnixDirectoryMetadata(candidate, out var identity);
            if (error == 0) return (identity, candidate, string.Join('/', missing));
            if (error != noEntry)
                throw new IOException($"Could not inspect state directory '{path}'.", new Win32Exception(error));

            var separator = candidate.LastIndexOf('/');
            var component = candidate[(separator + 1)..];
            if (component is "" or "." or "..")
                throw new IOException($"Could not inspect state directory '{path}'.", new Win32Exception(error));

            // ENOENT can also mean the final component is a dangling symlink.
            // Read its literal target so a later lookup still traverses every
            // intermediate symlink before interpreting a parent component.
            linkBuffer ??= new byte[4096];
            var length = ReadUnixLink(candidate, linkBuffer, (nuint)linkBuffer.Length);
            if (length > 0)
            {
                if (++links > 40 || length >= linkBuffer.Length)
                    throw new IOException($"Could not resolve symbolic links in state directory '{path}'.");
                var target = new UTF8Encoding(false, true).GetString(linkBuffer, 0, (int)length);
                candidate = (target.StartsWith('/') ? target : candidate[..(separator + 1)] + target).TrimEnd('/');
                if (candidate.Length == 0) candidate = "/";
                continue;
            }

            error = Marshal.GetLastPInvokeError();
            if (error != noEntry)
                throw new IOException($"Could not inspect state directory '{path}'.", new Win32Exception(error));
            // New state directories share an identity if the same path would be
            // created under two names for an existing ancestor.
            missing.Push(component);
            var parent = candidate[..separator].TrimEnd('/');
            candidate = parent.Length == 0 ? "/" : parent;
        }
    }

    private static int ReadUnixDirectoryMetadata(string path, out (uint Device, uint DeviceMinor, ulong Inode) identity)
    {
        identity = default;
        if (OperatingSystem.IsMacOS())
        {
            if (MacFileMetadata.Read(path, out var attributes) != 0) return Marshal.GetLastPInvokeError();
            if (!attributes.IsDirectory)
                throw new IOException($"Could not establish the identity of state directory '{path}'.");
            identity = (attributes.Device, 0, attributes.FileId);
            return 0;
        }

        const int currentDirectory = -100; // AT_FDCWD
        const uint inodeAndType = 0x101; // STATX_INO | STATX_TYPE
        if (LinuxFileMetadata.Read(currentDirectory, path, 0, inodeAndType, out var metadata) != 0)
            return Marshal.GetLastPInvokeError();
        if ((metadata.Mask & inodeAndType) != inodeAndType || (metadata.Mode & 0xf000) != 0x4000)
            throw new IOException($"Could not establish the identity of state directory '{path}'.");
        // Bind mounts share a device and inode even when their mount IDs differ.
        identity = (metadata.DeviceMajor, metadata.DeviceMinor, metadata.Inode);
        return 0;
    }

    private static string ResolveStateDirectory(string path, int linksRemaining = 40)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null) return fullPath;

        // Resolve the parent first so aliases compare equal even before the state directory exists.
        var candidate = Path.Combine(ResolveStateDirectory(parent, linksRemaining), Path.GetFileName(fullPath));
        FileSystemInfo? target;
        try
        {
            target = Directory.ResolveLinkTarget(candidate, returnFinalTarget: false);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return candidate;
        }

        if (target is null) return candidate;
        if (linksRemaining == 0)
            throw new IOException($"Too many symbolic links in state directory '{path}'.");
        return ResolveStateDirectory(target.FullName, linksRemaining - 1);
    }

    private static RunnerOptions ParseRole(HostAgentConfiguration config, string role)
    {
        var values = ReadRoleEnvironment(config, role);
        values["RUNNER_ROLE"] = role;
        var parsed = RunnerOptions.Parse(["--poll"], name => values.GetValueOrDefault(name)).Options;
        if (parsed.Role != role) throw new InvalidOperationException($"Role configuration mismatch: {role}");
        return parsed;
    }

    private static Dictionary<string, string> ReadRoleEnvironment(HostAgentConfiguration config, string role)
    {
        var roleConfig = role switch
        {
            "coding" => config.Coding,
            "review" => config.Review,
            "post" when config.Post is not null => config.Post,
            "gate" when config.Gate is not null => config.Gate,
            _ => throw new InvalidOperationException($"The {role} role is not configured."),
        };
        if (!Path.IsPathFullyQualified(roleConfig.HomeDirectory))
            throw new InvalidDataException($"{role} home directory must be absolute.");
        var values = ReadEnvironmentFile(roleConfig.EnvironmentFile);
        foreach (var file in roleConfig.AdditionalEnvironmentFiles ?? [])
            foreach (var (key, value) in ReadEnvironmentFile(file)) values[key] = value;
        values["HOME"] = roleConfig.HomeDirectory;
        values["CODEX_HOME"] = Path.Combine(roleConfig.HomeDirectory, ".codex");
        values["CLAUDE_CONFIG_DIR"] = Path.Combine(roleConfig.HomeDirectory, ".claude");
        return values;
    }

    internal static Dictionary<string, string> ReadEnvironmentFile(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var equal = line.IndexOf('=');
            if (equal <= 0) throw new InvalidDataException($"Invalid environment assignment in {path}.");
            var key = line[..equal].Trim();
            if (key.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '_')))
                throw new InvalidDataException($"Invalid environment name in {path}.");
            var value = line[(equal + 1)..].Trim();
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '\'' or '"')
                value = value[1..^1];
            values[key] = value;
        }
        return values;
    }

    private static async Task<int> RunAsync(
        HostAgentConfiguration config, Dictionary<string, RunnerOptions> options,
        Action<string> log, CancellationToken ct)
    {
        using var singleton = new FileStream(Path.Combine(config.StateDirectory, "host-agent.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var children = new Dictionary<string, Process>(StringComparer.Ordinal);
        var retryAfter = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var releaseHeld = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var state = ReadState(config);
                foreach (var role in options.Keys)
                {
                    var enabled = state.Roles.GetValueOrDefault(role);
                    if (enabled is null || !enabled.Enabled) continue;
                    ValidateRoleState(role, enabled, options[role]);
                    if (HostRoleDrainControl.ReadRequest(options[role].StateDir, role) is { Standby: false } drain
                        && HostRoleDrainControl.ReadAcknowledgement(options[role].StateDir, role)
                            is { ActiveSlots: 0 } ack && ack.Id == drain.Id
                        && CaptureRoleInventory(role, options[role]).Count == 0)
                        continue;
                    if (releaseHeld.Contains(role)
                        || retryAfter.GetValueOrDefault(role) > DateTime.UtcNow)
                        continue;
                    if (children.TryGetValue(role, out var existing) && !existing.HasExited) continue;
                    if (existing is not null)
                    {
                        log($"role={role} adapter exited code={existing.ExitCode}; reconciling durable attempts before restart");
                        if (HostAdapterExitCodes.HoldsUntilHostRestart(existing.ExitCode))
                        {
                            releaseHeld.Add(role);
                            log($"role={role} release or Task Server compatibility held until host-agent restart");
                        }
                        existing.Dispose();
                        children.Remove(role);
                        retryAfter[role] = DateTime.UtcNow.AddSeconds(5);
                        continue;
                    }
                    // A malformed or unreadable slot aborts startup. The role
                    // daemon then re-registers and reconciles each exact lease.
                    _ = CaptureRoleInventory(role, options[role]);
                    children[role] = StartAdapter(config, role);
                    log($"role={role} adapter started pid={children[role].Id}");
                }
                WriteAtomically(InventoryPath(config), CaptureInventory(options));
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            foreach (var (role, child) in children)
            {
                if (!child.HasExited)
                {
                    log($"role={role} host stopping; adapter will flush durable state");
                    try
                    {
                        if (OperatingSystem.IsWindows()) child.CloseMainWindow();
                        else _ = SendUnixSignal(child.Id, 15);
                    }
                    catch (InvalidOperationException) { }
                }
            }
            foreach (var (role, child) in children)
            {
                if (!child.HasExited)
                {
                    try { await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch (TimeoutException)
                    {
                        log($"role={role} adapter stop timed out; durable recovery remains required");
                        try { child.Kill(entireProcessTree: false); } catch (InvalidOperationException) { }
                    }
                }
                child.Dispose();
            }
            WriteAtomically(InventoryPath(config), CaptureInventory(options));
        }
        return 0;
    }

    private static Process StartAdapter(HostAgentConfiguration config, string role)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Host executable path unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
            start.ArgumentList.Add(typeof(HostAgentSupervisor).Assembly.Location);
        start.ArgumentList.Add("--poll");
        start.ArgumentList.Add("--role");
        start.ArgumentList.Add(role);
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("RUNNER_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(key);
        foreach (var (key, value) in ReadRoleEnvironment(config, role)) start.Environment[key] = value;
        start.Environment["RUNNER_ROLE"] = role;
        start.Environment["RUNNER_HOST_ADAPTER"] = "1";
        return Process.Start(start) ?? throw new InvalidOperationException($"Could not start {role} adapter.");
    }

    private static async Task<int> MigrateRoleAsync(
        HostAgentConfiguration config, string role, RunnerOptions options,
        Action<string> log, CancellationToken ct)
    {
        if (ReadState(config).Roles.TryGetValue(role, out var current) && current.Enabled)
            throw new InvalidOperationException($"{role} is already enabled in the host agent.");
        var requestId = role == "review"
            ? (ReviewDrainGuard.ReadDrainRequest(options.StateDir)
               ?? ReviewDrainGuard.RequestDrain(options.StateDir, "host agent migration")).RequestId
            : CodingDrainGuard.RequestDrain(options.StateDir).Id;
        log($"role={role} old daemon drain requested id={requestId}");
        var deadline = DateTime.UtcNow.AddSeconds(options.DrainTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var (id, pid, active) = LegacyAcknowledgement(role, options.StateDir);
            if (HostAgentMigrationPolicy.CanEnable(requestId, id, active, pid,
                    pid is > 0 && ProcessAlive(pid.Value), CaptureRoleInventory(role, options).Count))
            {
                HostRoleDrainControl.Clear(options.StateDir, role);
                UpdateState(config, state => state.Roles[role] = new HostAgentRoleState(
                    true, options.RunnerId, options.StateDir, requestId, pid, DateTime.UtcNow));
                log($"role={role} old daemon exited with zero attempts; host adapter enabled");
                return 0;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        log($"role={role} migration held: old admission or attempt reconciliation did not reach zero; drain marker remains");
        return 3;
    }

    private static async Task<int> DrainRoleAsync(
        HostAgentConfiguration config, string role, RunnerOptions options,
        Action<string> log, CancellationToken ct)
    {
        var state = ReadState(config);
        if (!state.Roles.TryGetValue(role, out var enabled) || !enabled.Enabled) return 0;
        ValidateRoleState(role, enabled, options);
        var request = HostRoleDrainControl.RequestDrain(options.StateDir, role);
        var deadline = DateTime.UtcNow.AddSeconds(options.DrainTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var acknowledgement = HostRoleDrainControl.ReadAcknowledgement(options.StateDir, role);
            if (acknowledgement?.Id == request.Id && acknowledgement.ActiveSlots == 0
                && !ProcessAlive(acknowledgement.ProcessId)
                && CaptureRoleInventory(role, options).Count == 0)
            {
                UpdateState(config, current => current.Roles[role] = enabled with
                {
                    Enabled = false, ChangedAtUtc = DateTime.UtcNow,
                });
                log($"role={role} host adapter drained with zero attempts; role disabled");
                return 0;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        log($"role={role} drain held: adapter or persisted attempts remain; claim barrier remains");
        return 3;
    }

    private static int PrepareRole(HostAgentConfiguration config, string role, RunnerOptions options, Action<string> log)
    {
        if (HostRoleDrainControl.ReadRequest(options.StateDir, role) is not { Standby: true })
            throw new InvalidOperationException($"{role} requires a standby barrier before preparation.");
        if (CaptureRoleInventory(role, options).Count != 0)
            throw new InvalidOperationException($"{role} still has persisted attempts; reconcile before preparation.");

        var state = ReadState(config);
        if (!state.Roles.TryGetValue(role, out var existing))
        {
            if (LegacyAcknowledgement(role, options.StateDir).Id is not null
                || role == "coding" && CodingDrainGuard.ReadRequest(options.StateDir) is not null
                || role == "review" && ReviewDrainGuard.ReadDrainRequest(options.StateDir) is not null)
                throw new InvalidOperationException($"{role} legacy state requires migration before preparation.");
            existing = new HostAgentRoleState(false, options.RunnerId, options.StateDir, null, null, DateTime.UtcNow);
        }
        ValidateRoleState(role, existing, options);
        if (!existing.Enabled)
            UpdateState(config, current => current.Roles[role] = existing with { Enabled = true, ChangedAtUtc = DateTime.UtcNow });
        log($"role={role} prepared behind standby admission");
        return 0;
    }

    private static int EnableRole(HostAgentConfiguration config, string role, RunnerOptions options, Action<string> log)
    {
        var state = ReadState(config);
        if (!state.Roles.TryGetValue(role, out var disabled) && role != "gate")
            throw new InvalidOperationException($"{role} has not completed old-daemon migration.");
        disabled ??= new HostAgentRoleState(false, options.RunnerId, options.StateDir, null, null, DateTime.UtcNow);
        ValidateRoleState(role, disabled, options);
        if (role == "gate" && disabled.Enabled)
        {
            if (HostRoleDrainControl.ReadRequest(options.StateDir, role) is not null)
                throw new InvalidOperationException("Finish the gate drain before enabling the adapter again.");
            return 0;
        }
        if (CaptureRoleInventory(role, options).Count != 0)
            throw new InvalidOperationException($"{role} still has persisted attempts; reconcile before enabling.");
        if (role == "gate") Directory.CreateDirectory(options.StateDir);
        HostRoleDrainControl.Clear(options.StateDir, role);
        UpdateState(config, current => current.Roles[role] = disabled with
        {
            Enabled = true, ChangedAtUtc = DateTime.UtcNow,
        });
        log($"role={role} host adapter enabled");
        return 0;
    }

    /// <summary>
    /// The post role has no legacy daemon to drain: the backend queue keeps
    /// unconverted cards and the Task Server cohort switch admits host claims.
    /// </summary>
    private static int EnablePostRole(HostAgentConfiguration config, RunnerOptions options, Action<string> log)
    {
        if (CaptureRoleInventory("post", options).Count != 0)
            throw new InvalidOperationException("post still has a persisted attempt; reconcile before enabling.");
        HostRoleDrainControl.Clear(options.StateDir, "post");
        UpdateState(config, state => state.Roles["post"] = new HostAgentRoleState(
            true, options.RunnerId, options.StateDir, null, null, DateTime.UtcNow));
        log("role=post host adapter enabled");
        return 0;
    }

    private static (string? Id, int? Pid, int Active) LegacyAcknowledgement(string role, string stateDir)
    {
        if (role is "post" or "gate") return (null, null, 0);
        if (role == "review")
        {
            var ack = ReviewDrainGuard.ReadDrainAcknowledgement(stateDir);
            return (ack?.RequestId, ack?.DaemonProcessId, ack?.ActiveSlots ?? -1);
        }
        var coding = CodingDrainGuard.ReadAcknowledgement(stateDir);
        return (coding?.Id, coding?.ProcessId, coding?.ActiveSlots ?? -1);
    }

    private static bool ProcessAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static HostAttemptInventory CaptureInventory(Dictionary<string, RunnerOptions> options)
        => new(DateTime.UtcNow, options.Keys.Order(StringComparer.Ordinal)
            .SelectMany(role => CaptureRoleInventory(role, options[role])).ToArray());

    private static IReadOnlyList<HostAttemptInventoryEntry> CaptureRoleInventory(string role, RunnerOptions options)
    {
        if (role == "gate")
            return RemoteGateDaemon.ClaimPaths(options.StateDir)
                .Select(RemoteGateDaemon.ReadPersistedClaim).OfType<GateClaimResponse>()
                .Select(claim => new HostAttemptInventoryEntry(role, claim.Attempt!.AttemptId,
                    claim.Lease!.LeaseId, claim.Lease.Fence, claim.Lease.AuthorityEpoch, claim.Attempt.State, null,
                    claim.Lease.PhysicalGrant, WorkerCgroup.ObservePhysicalFor(
                        RemoteGateDaemon.PhysicalWorkerDirectory(options.StateDir, claim.Lease)), ProcessUnknown: true))
                .ToArray();
        if (role == "post")
            return PostWorkDaemon.ReadPersistedClaim(options.StateDir) is { } post
                ? [new HostAttemptInventoryEntry(role, post.AttemptId, post.LeaseId, post.Fence,
                    post.AuthorityEpoch, "claimed", null, post.PhysicalGrant, ProcessUnknown: true)]
                : [];
        if (role == "coding")
        {
            var slots = new RunnerStateStore(options.StateDir).LoadAll()
                .Select(slot => new HostAttemptInventoryEntry(role, slot.AttemptId,
                    slot.Lease.LeaseId, slot.Lease.FencingToken, slot.Lease.AuthorityEpoch,
                    slot.Phase, slot.ProcessId, slot.PhysicalGrant,
                    WorkerCgroup.ObservePhysicalFor(slot.WorkerDirectory),
                    ProcessUnknown: !DurableAgentProcess.VerifyLive(slot, out _))).ToArray();
            var activeIds = slots.Select(slot => slot.AttemptId).ToHashSet(StringComparer.Ordinal);
            var accepted = new HostOrchestratorJournal(
                    Path.Combine(options.StateDir, "host-orchestrator.json"))
                .RecoverAcceptedWork()
                .Where(work => !activeIds.Contains(work.Run.RunId))
                .Select(work => new HostAttemptInventoryEntry(role, work.Run.RunId,
                    work.Lease.LeaseId, work.Lease.Fence, 0, "accepted-permit", null, work.PhysicalGrant, ProcessUnknown: true));
            return slots.Concat(accepted).ToArray();
        }
        return new ReviewStateStore(options.StateDir).LoadAll()
            .Select(slot => new HostAttemptInventoryEntry(role, slot.AttemptId,
                slot.Claim.Lease!.LeaseId, slot.Claim.Lease.Fence, slot.Claim.Lease.AuthorityEpoch,
                slot.Phase, slot.ProcessId, slot.Claim.PhysicalGrant,
                WorkerCgroup.ObservePhysicalFor(slot.WorkerDirectory),
                ProcessUnknown: !DurableReviewProcess.VerifyLive(slot, out _))).ToArray();
    }

    private static void ValidateRoleState(string role, HostAgentRoleState state, RunnerOptions options)
    {
        if (state.RunnerId != options.RunnerId || Path.GetFullPath(state.StateDirectory) != Path.GetFullPath(options.StateDir))
            throw new InvalidOperationException($"{role} identity or state path changed after migration; role held.");
        var (id, _, _) = LegacyAcknowledgement(role, options.StateDir);
        if (id != state.LegacyDrainId)
            throw new InvalidOperationException($"{role} old-daemon drain barrier changed; role held.");
    }

    private static string StatePath(HostAgentConfiguration config) => Path.Combine(config.StateDirectory, "roles.json");
    private static string InventoryPath(HostAgentConfiguration config) => Path.Combine(config.StateDirectory, "attempt-inventory.json");

    private static HostAgentState ReadState(HostAgentConfiguration config)
        => File.Exists(StatePath(config))
            ? JsonSerializer.Deserialize<HostAgentState>(File.ReadAllText(StatePath(config)), Json)
              ?? throw new InvalidDataException("Host agent role state is empty.")
            : new HostAgentState(new Dictionary<string, HostAgentRoleState>(StringComparer.Ordinal));

    private static void UpdateState(HostAgentConfiguration config, Action<HostAgentState> update)
    {
        using var control = new FileStream(Path.Combine(config.StateDirectory, "roles.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var state = ReadState(config);
        update(state);
        WriteAtomically(StatePath(config), state);
    }

    private static void WriteAtomically<T>(string path, T value)
    {
        var temporary = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                   FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }
}

/// <summary>Pure migration gate for the old daemon to host adapter handoff.</summary>
public static class HostAgentMigrationPolicy
{
    public static bool CanEnable(string requestId, string? acknowledgementId,
        int acknowledgedActive, int? oldProcessId, bool oldProcessAlive, int persistedAttempts)
        => requestId == acknowledgementId
           && acknowledgedActive == 0
           && oldProcessId is > 0
           && !oldProcessAlive
           && persistedAttempts == 0;
}
