using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>A named scheduling shape; each process receives one shared CPU token.</summary>
public sealed record TestEnvelopeDefinition(string Name, int Processes);

/// <summary>RT-D10 B: the process boundary shared by review, gate and post-merge tests.</summary>
public static class TestEnvelope
{
    public const int DefaultProcessorCount = 3;
    public const string SharedCompilation = "UseSharedCompilation";
    public const string CompilationId = "SharedCompilationId";
    public const string CanaryName = "TestEnvelopeCanaryTests";
    public static readonly IReadOnlyDictionary<string, string> EmptyEnvironment = new Dictionary<string, string>();
    private static readonly string[] ToolVariables =
    [
        "PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "LANG", "LC_ALL", "LC_CTYPE",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "PLAYWRIGHT_BROWSERS_PATH",
        "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT",
    ];

    // The same setting is read by all hosts, and never inherited by the child.
    public static int ProcessorCount => int.TryParse(Environment.GetEnvironmentVariable("TEST_ENVELOPE_CORES"),
        NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 64 ? count : DefaultProcessorCount;
    public static string CpuMax => $"{(long)ProcessorCount * 100000} 100000";
    // Keep room for the test host's ats-* child root and Unix socket names.
    public static string NewRunRoot() => Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
        "at-" + Guid.NewGuid().ToString("N")[..12]);
    public const string ReferenceShardPlan = "reference=1";
    public static TestEnvelopeDefinition Standard { get; } = new("standard", 1);
    public static TestEnvelopeDefinition Reference { get; } = new("reference", 1);

    public static Dictionary<string, string?> BuildEnvironment(IReadOnlyDictionary<string, string> declared,
        string home, string temp, Func<string, string?>? host = null)
    {
        host ??= Environment.GetEnvironmentVariable;
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ToolVariables)
            if (host(name) is { } value) result[name] = value;
        result["LANG"] = result.GetValueOrDefault("LANG") ?? "C.UTF-8";
        result["LC_ALL"] = result.GetValueOrDefault("LC_ALL") ?? "C.UTF-8";
        // Declared daemon settings remain visible so the canary diagnoses a bad project declaration.
        // Credentials are never supplied, even by a project declaration.
        foreach (var (name, value) in declared)
            if (!IsCredential(name)
                && !name.Equals(SharedCompilation, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(CompilationId, StringComparison.OrdinalIgnoreCase))
                result[name] = value;
        result["HOME"] = home;
        result["USERPROFILE"] = home;
        result["TMPDIR"] = result["TMP"] = result["TEMP"] = temp;
        result["DOTNET_CLI_HOME"] = Path.Combine(home, "dotnet");
        result["XDG_CACHE_HOME"] = Path.Combine(home, ".cache");
        result["MSBUILDDISABLENODEREUSE"] = "1";
        result["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        result[SharedCompilation] = "false";
        result["MSBUILDDEBUGPATH"] = temp;
        result["DOTNET_PROCESSOR_COUNT"] = ProcessorCount.ToString(CultureInfo.InvariantCulture);
        result["TEST_ENVELOPE_HOME"] = home;
        result["TEST_ENVELOPE_TEMP"] = temp;
        result["TEST_ENVELOPE_SHAPE"] = Standard.Name;
        return result;
    }

    public static bool IsCredential(string name)
        => name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
           || name.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
           || name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith("API_KEY", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("SSH_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("AZURE_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("CLAUDE_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("GEMINI_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("COPILOT_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("GITHUB_", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("GH_", StringComparison.OrdinalIgnoreCase);

    public static string NamesDigest(IEnumerable<string> names) => Digest(string.Join("\n",
        names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
    public static string DeclaredDigest(IReadOnlyDictionary<string, string> declared) => Digest(string.Join("\n",
        declared.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)));
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    public static bool MatchesReference(PostMergeEnvelopeFingerprint actual, PostMergeEnvelopeFingerprint reference)
        => actual.AllowlistDigest == reference.AllowlistDigest
           && actual.DeclaredEnvironmentDigest == reference.DeclaredEnvironmentDigest
           && actual.CgroupKind == reference.CgroupKind && actual.CpuMax == reference.CpuMax
           && actual.ProcessorCount == reference.ProcessorCount && actual.SdkVersion == reference.SdkVersion;

    public static bool CanaryFailed(IEnumerable<string> failedTests)
        => failedTests.Any(test => test.Contains(CanaryName, StringComparison.Ordinal));

    // Older post-merge workers and direct dotnet test invocations have no envelope
    // declaration. Any marker makes the canary enforce the complete contract.
    public static bool HasEnvelopeDeclaration(IReadOnlyDictionary<string, string?> environment)
        => environment.Keys.Any(name => name.StartsWith("TEST_ENVELOPE_", StringComparison.OrdinalIgnoreCase));

    /// <summary>Inside-process assertions, also usable by fixture tests without exposing values.</summary>
    public static IReadOnlyList<string> Violations(IReadOnlyDictionary<string, string?> environment, string? cgroup,
        long? inheritedLimitBytes = null)
    {
        var errors = new List<string>();
        foreach (var name in environment.Keys)
            if (name.StartsWith("RUNNER_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("AGENT_HOST_", StringComparison.OrdinalIgnoreCase) || IsCredential(name))
                errors.Add("Forbidden variable: " + name);
        if (!environment.TryGetValue("TEST_ENVELOPE_HOME", out var home) || string.IsNullOrEmpty(home)
            || environment.GetValueOrDefault("HOME") != home) errors.Add("HOME is not owned by this run.");
        if (!int.TryParse(environment.GetValueOrDefault("DOTNET_PROCESSOR_COUNT"), out var count) || count < 1)
            errors.Add("Processor count is missing.");
        if (OperatingSystem.IsLinux() && environment.GetValueOrDefault("TEST_ENVELOPE_CGROUP") == "worker"
            && !(cgroup?.Split('/').Any(part => part.StartsWith("worker-", StringComparison.Ordinal)) ?? false))
            errors.Add("The process is outside its worker cgroup.");
        if (environment.GetValueOrDefault("TEST_ENVELOPE_CGROUP") == "container" && inheritedLimitBytes is not > 0)
            errors.Add("The process has no finite container memory limit.");
        return errors;
    }
}

/// <summary>The delegated parent of a review attempt's commands. A null path means delegation is unavailable.</summary>
public sealed record TestCommandCgroupOwner(string? ParentDirectory);

/// <summary>
/// AGT-4234: memory ceiling of one test command's cgroup (<c>memory.max</c>,
/// <c>memory.high</c> below it, <c>memory.swap.max</c>). Null on an envelope
/// keeps the command without a memory limit, as before.
/// </summary>
public sealed record TestCommandMemoryLimit(long MaxBytes, long HighBytes, long SwapMaxBytes = 0);

/// <summary>Fresh per-command writable roots and Linux cgroup. No delegation is measured, not fatal.</summary>
public sealed class TestCommandEnvelope : IDisposable
{
    private readonly string _root;
    private readonly string _compilationId = Guid.NewGuid().ToString("N");
    private readonly string? _cgroup;
    private readonly bool _ownsCgroup;
    private readonly bool _container;
    private readonly object _peakGate = new();
    private long _sampledPeak = -1;
    private readonly Action<string>? _log;
    private readonly bool _memoryEnforced;
    private readonly TestMemoryEvidence? _baseline;
    private int _disposed;
    public Action<TestMemoryEvidence>? MemorySampled { get; set; }
    public Dictionary<string, string?> Environment { get; }
    private readonly double? _startLoad = LoadPerCore();
    private double? _peakLoad;
    private readonly Timer _sampler;
    private string? _sdkVersion;
    public string CgroupKind => _container ? "container" : _cgroup is null ? (OperatingSystem.IsLinux() ? "unavailable" : "none") : "worker";

    /// <param name="processorCount">
    /// AGT-4654: the cores of the envelope this command holds when review
    /// steps share one attempt's envelope. Null gives the whole envelope
    /// (<see cref="TestEnvelope.ProcessorCount"/>); larger values are clamped to it.
    /// </param>
    public TestCommandEnvelope(IReadOnlyDictionary<string, string> declared, Action<string>? log = null,
        string? home = null, string? temp = null, TestEnvelopeDefinition? definition = null,
        string? reservedCgroup = null, int? processorCount = null, TestCommandCgroupOwner? cgroupOwner = null,
        TestCommandMemoryLimit? memory = null, int? processorLimit = null, string? containerCgroup = null)
        : this(declared, log, home, temp, definition, null, null, reservedCgroup, processorCount, cgroupOwner, memory, processorLimit, containerCgroup) { }

    internal TestCommandEnvelope(IReadOnlyDictionary<string, string> declared, Action<string>? log,
        string? home, string? temp, TestEnvelopeDefinition? definition, string? mountRoot, string? selfCgroup,
        string? reservedCgroup = null, int? processorCount = null, TestCommandCgroupOwner? cgroupOwner = null,
        TestCommandMemoryLimit? memory = null, int? processorLimit = null, string? containerCgroup = null)
    {
        var limit = Math.Clamp(processorLimit ?? TestEnvelope.ProcessorCount, 1, 64);
        var cores = Math.Clamp(processorCount ?? TestEnvelope.ProcessorCount, 1, limit);
        _log = log;
        _peakLoad = _startLoad;
        _root = TestEnvelope.NewRunRoot();
        home ??= Path.Combine(_root, "home");
        temp ??= Path.Combine(_root, "t");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(temp);
        Environment = TestEnvelope.BuildEnvironment(declared, home, temp);
        // Linux supports exact, user-scoped compiler process cleanup even without a cgroup.
        if (OperatingSystem.IsLinux())
        {
            Environment[TestEnvelope.SharedCompilation] = "true";
            Environment[TestEnvelope.CompilationId] = _compilationId;
        }
        Environment["DOTNET_PROCESSOR_COUNT"] = cores.ToString(CultureInfo.InvariantCulture);
        _container = containerCgroup is not null;
        _cgroup = containerCgroup ?? reservedCgroup
            ?? TryCreateWorker(log, mountRoot ?? "/sys/fs/cgroup", selfCgroup,
                $"{(long)cores * 100000} 100000", cgroupOwner);
        _ownsCgroup = !_container && reservedCgroup is null;
        if (_ownsCgroup && _cgroup is not null && memory is not null)
            _memoryEnforced = TryLimitMemory(_cgroup, memory, log);
        _baseline = _cgroup is null ? null : ReadMemory(_cgroup, _container);
        if (_container) SampleContainer();
        var interval = TimeSpan.FromSeconds(_container ? 1 : 15);
        _sampler = new Timer(_ =>
        {
            var load = LoadPerCore();
            if (load is { } value) _peakLoad = Math.Max(_peakLoad ?? value, value);
            if (MemorySampled is { } report && MeasureMemory() is { } sample) report(sample);
        }, null, interval, interval);
        Environment["TEST_ENVELOPE_CGROUP"] = CgroupKind;
        Environment["TEST_ENVELOPE_SHAPE"] = (definition ?? TestEnvelope.Standard).Name;
    }

    private static string? TryCreateWorker(Action<string>? log, string mountRoot, string? selfCgroup, string cpuMax,
        TestCommandCgroupOwner? owner)
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (owner is { ParentDirectory: null }) return null;
        string? leaf = null;
        try
        {
            var parent = owner?.ParentDirectory ?? StandaloneCgroupParent(mountRoot, selfCgroup);
            if (parent is null
                || !File.ReadAllText(Path.Combine(parent, "cgroup.subtree_control")).Contains("cpu", StringComparison.Ordinal))
                throw new IOException("No delegated service subtree.");
            leaf = Path.Combine(parent, "worker-test-" + Guid.NewGuid().ToString("N"));
            if (owner is null) Directory.CreateDirectory(leaf);
            // A late command cannot recreate a generation removed by the daemon.
            else if (MakeDirectory(leaf, 0x1C0) != 0)
                throw new IOException($"Could not create an owned test cgroup (errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}).");
            if (!File.Exists(Path.Combine(leaf, "cpu.max"))) throw new IOException("CPU controller unavailable.");
            File.WriteAllText(Path.Combine(leaf, "cpu.max"), cpuMax);
            if (File.Exists(Path.Combine(leaf, "pids.max"))) File.WriteAllText(Path.Combine(leaf, "pids.max"), "4096");
            return leaf;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log?.Invoke("Test envelope cgroup unavailable: " + ex.Message);
            if (leaf is not null)
                try { Directory.Delete(leaf); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                { log?.Invoke("Test envelope cleanup: " + cleanup.Message); }
            return null;
        }
    }

    /// <summary>
    /// Best effort, like the CPU ceiling: without a delegated memory controller
    /// the command still runs in its CPU envelope and the log says the memory
    /// limit is not enforced.
    /// </summary>
    private static bool TryLimitMemory(string leaf, TestCommandMemoryLimit memory, Action<string>? log)
    {
        try
        {
            var parent = Path.GetDirectoryName(leaf)!;
            var control = Path.Combine(parent, "cgroup.subtree_control");
            if (File.Exists(control) && !File.ReadAllText(control)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains("memory", StringComparer.Ordinal))
                File.WriteAllText(control, "+memory");
            var max = Path.Combine(leaf, "memory.max");
            if (!File.Exists(max)) throw new IOException("the memory controller is not delegated to this subtree");
            var swap = Path.Combine(leaf, "memory.swap.max");
            if (File.Exists(swap)) File.WriteAllText(swap, memory.SwapMaxBytes.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(Path.Combine(leaf, "memory.high"), memory.HighBytes.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(max, memory.MaxBytes.ToString(CultureInfo.InvariantCulture));
            log?.Invoke($"Test envelope memory limit enforced: memoryMax={memory.MaxBytes} memoryHigh={memory.HighBytes} memorySwapMax={memory.SwapMaxBytes}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("Test envelope memory limit not enforced: " + ex.Message);
            return false;
        }
    }

    public static long? MemoryLimitBytes(string leaf) => ReadCounter(leaf, "memory.max");

    private static long? ReadCounter(string leaf, string file, string? key = null, string? field = null)
    {
        try
        {
            var path = Path.Combine(leaf, file);
            var text = key is null ? File.ReadAllText(path).Trim()
                : File.ReadLines(path).FirstOrDefault(line => line.StartsWith(key + " ", StringComparison.Ordinal))?[key.Length..].Trim();
            if (field is not null)
                text = text?.Split(' ').FirstOrDefault(word => word.StartsWith(field, StringComparison.Ordinal))?[field.Length..];
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static TestMemoryEvidence ReadMemory(string leaf, bool container)
        => new(ReadCounter(leaf, "memory.max"), ReadCounter(leaf, "memory.high"),
            ReadCounter(leaf, "memory.peak"), ReadCounter(leaf, "memory.events", "high"),
            ReadCounter(leaf, "memory.pressure", "full", "total="))
        {
            LowEvents = container ? ReadCounter(leaf, "memory.events", "low") : null,
            OomGroupKills = container ? ReadCounter(leaf, "memory.events", "oom_group_kill") : null,
            OomKills = container ? ReadCounter(leaf, "memory.events", "oom_kill") : null,
            MaxEvents = container ? ReadCounter(leaf, "memory.events", "max") : null,
            OomEvents = container ? ReadCounter(leaf, "memory.events", "oom") : null,
            PartialStallMicroseconds = container ? ReadCounter(leaf, "memory.pressure", "some", "total=") : null,
        };

    private long? SampleContainer()
    {
        if (ReadCounter(_cgroup!, "memory.current") is not { } current) return null;
        lock (_peakGate)
        {
            _sampledPeak = Math.Max(_sampledPeak, current);
            return _sampledPeak;
        }
    }

    public TestMemoryEvidence? MeasureMemory()
    {
        if (_cgroup is null || _baseline is null) return null;
        var end = ReadMemory(_cgroup, _container);
        static long? Delta(long? start, long? finish) => finish >= start ? finish - start : null;
        return end with
        {
            // On a read-only mount memory.peak includes earlier runs. Never feed it into command sizing.
            PeakBytes = _container && !(end.PeakBytes > _baseline.PeakBytes) ? null : end.PeakBytes,
            SampledRunPeakBytes = _container ? SampleContainer() : null,
            ContainerLifetimePeakBytes = _container ? end.PeakBytes : null,
            LowEvents = Delta(_baseline.LowEvents, end.LowEvents),
            OomGroupKills = Delta(_baseline.OomGroupKills, end.OomGroupKills),
            OomKills = Delta(_baseline.OomKills, end.OomKills),
            MaxEvents = Delta(_baseline.MaxEvents, end.MaxEvents),
            OomEvents = Delta(_baseline.OomEvents, end.OomEvents),
            PartialStallMicroseconds = Delta(_baseline.PartialStallMicroseconds, end.PartialStallMicroseconds),
            HighEvents = Delta(_baseline.HighEvents, end.HighEvents),
            FullStallMicroseconds = Delta(_baseline.FullStallMicroseconds, end.FullStallMicroseconds),
        };
    }

    public (long? PeakBytes, long? OomKills)? MemoryUsage()
        => _memoryEnforced && _cgroup is not null
            ? (ReadCounter(_cgroup, "memory.peak"), ReadCounter(_cgroup, "memory.events", "oom_kill")) : null;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MakeDirectory(string path, uint mode);

    private static string? StandaloneCgroupParent(string mountRoot, string? selfCgroup)
    {
        var relative = selfCgroup ?? File.ReadLines("/proc/self/cgroup")
            .First(line => line.StartsWith("0::", StringComparison.Ordinal))[3..];
        var service = new DirectoryInfo(Path.Combine(mountRoot, relative.TrimStart('/'))).Parent;
        return service?.Name.EndsWith(".service", StringComparison.Ordinal) == true ? service.FullName : null;
    }

    public (string FileName, IReadOnlyList<string> Arguments) Launch(string fileName, IReadOnlyList<string> arguments)
        => _container || _cgroup is null ? (fileName, arguments) : ("/bin/sh", new[] { "-c",
            "printf '%s\\n' \"$$\" >\"$1\" || { echo 'test envelope attach failed' >&2; exit 125; }; shift; exec \"$@\"", "test-envelope",
            Path.Combine(_cgroup, "cgroup.procs"), fileName }.Concat(arguments).ToArray());

    // The generated compiler ID is command-local, like the writable roots.
    // Keep the configuration fingerprint stable across commands and older checkpoints.
    public PostMergeEnvelopeFingerprint Fingerprint(IReadOnlyDictionary<string, string> declared,
        string shardPlan, string? sdkVersion = null, double? startLoad = null, double? peakLoad = null)
        => new(TestEnvelope.NamesDigest(TestEnvelope.BuildEnvironment(declared, "home", "temp").Keys.Append("TEST_ENVELOPE_CGROUP")), TestEnvelope.DeclaredDigest(declared), CgroupKind,
            _cgroup is null || !File.Exists(Path.Combine(_cgroup, "cpu.max")) ? null : File.ReadAllText(Path.Combine(_cgroup, "cpu.max")).Trim(),
            int.Parse(Environment["DOTNET_PROCESSOR_COUNT"]!, CultureInfo.InvariantCulture), sdkVersion ?? _sdkVersion, shardPlan.Length <= 512 ? shardPlan : shardPlan[..512], startLoad ?? _startLoad, peakLoad ?? _peakLoad)
        { Memory = MeasureMemory() };

    public async Task ProbeSdkAsync(string workingDirectory, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var launch = _ownsCgroup ? ("dotnet", (IReadOnlyList<string>)["--version"]) : Launch("dotnet", ["--version"]);
            var info = new System.Diagnostics.ProcessStartInfo(launch.Item1)
            { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in launch.Item2) info.ArgumentList.Add(argument);
            info.Environment.Clear();
            foreach (var (name, value) in Environment) info.Environment[name] = value;
            using var process = System.Diagnostics.Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            string version;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                version = (await stdout.WaitAsync(timeout.Token)).Trim();
                await stderr.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(cleanup.Token); }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
                throw;
            }
            if (process.ExitCode == 0 && version.Length is > 0 and <= 64) _sdkVersion = version;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested) { _log?.Invoke("Test SDK probe unavailable: " + ex.Message); }
    }

    private static double? LoadPerCore()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            // Host load is independent of the command's cgroup quota and processor setting.
            var cores = File.ReadLines("/proc/stat").Count(line => line.Length > 3
                && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line[3]));
            return cores == 0 ? null : double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture) / cores;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sampler.Dispose();
        if (MemoryUsage() is { } usage)
            _log?.Invoke($"Test envelope memory: peak={usage.PeakBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} "
                + $"oomKills={usage.OomKills?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"
                + (usage.OomKills > 0 ? " - the kernel killed a process of this command at its memory limit" : ""));
        if (_ownsCgroup && _cgroup is not null)
        {
            try
            {
                File.WriteAllText(Path.Combine(_cgroup, "cgroup.kill"), "1");
                Directory.Delete(_cgroup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Invoke("Test envelope cleanup: " + ex.Message); }
        }
        if (OperatingSystem.IsLinux())
            CommandCompilerServer.Stop(_compilationId, _log);
        if (Directory.Exists(_root))
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException ex) { _log?.Invoke("Test envelope cleanup: " + ex.Message); }
    }
}

/// <summary>Writable roots shared by prepare, build and tests of one run, removed on completion.</summary>
public sealed class TestEnvelopeWorkspace : IDisposable
{
    private readonly string _root = TestEnvelope.NewRunRoot();
    public string Home => Path.Combine(_root, "home");
    public string Temp => Path.Combine(_root, "t");
    public TestEnvelopeWorkspace() { Directory.CreateDirectory(Home); Directory.CreateDirectory(Temp); }
    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Test envelope workspace cleanup: " + ex.Message); }
    }
}
