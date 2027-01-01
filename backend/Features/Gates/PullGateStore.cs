using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

public sealed record PullGateHost(string Id, string Name, int Slots, int ProcessorCount,
    DateTimeOffset LastHeartbeat, string? CurrentRun)
{
    public int Busy { get; init; }
    public RuntimeReaderIdentity? RuntimeReader { get; init; }
    /// <summary>AGT-5573: tells a registering worker that its host is drained and gets no run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Drained { get; init; }
}
public sealed record PullGateClaim(string RunId, string Lease, DateTimeOffset ExpiresAt);
internal sealed record PullGateJob(string RunId, string BundleSha256, string State,
    string? HostId, string? Lease, DateTimeOffset ExpiresAt, string? Progress,
    DateTimeOffset? EnqueuedAt = null, bool IntegrationPriority = false, DateTimeOffset? ClaimedAtUtc = null,
    RuntimeReaderIdentity? RuntimeReader = null, bool StackedIntegration = false, bool QuickCheck = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesReservedIntegrationSlot => IntegrationPriority && !StackedIntegration;
}

/// <summary>AGT-5566: how far a run on the pull way came.</summary>
internal enum PullGateRunState { Unknown, Queued, Running, HostSilent, Completed, Withdrawn }

/// <summary>Durable bundle and result authority. Every mutation is serialized and lease fenced.</summary>
public sealed class PullGateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan HealthyTime = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly IConfiguration? _configuration;
    private readonly GateCapacitySettings? _capacity;
    private readonly Dictionary<string, PullGateJob> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PullGateHost> _hosts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restartFences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _quickCheckHosts = new(StringComparer.Ordinal);

    public PullGateStore(string root, TimeProvider clock, IConfiguration? configuration = null,
        GateCapacitySettings? capacity = null)
    {
        _root = root;
        _clock = clock;
        _configuration = configuration;
        _capacity = capacity;
        Directory.CreateDirectory(root);
        LoadRestartFences();
        foreach (var file in Directory.EnumerateFiles(root, "job.json", SearchOption.AllDirectories))
        {
            var job = JsonSerializer.Deserialize<PullGateJob>(File.ReadAllText(file), Json);
            if (job is not null) _jobs[job.RunId] = job;
        }
    }

    private string Folder(string id) => Path.Combine(_root, id);
    private DateTimeOffset Now => _clock.GetUtcNow();
    public IReadOnlyList<PullGateHost> Hosts()
    {
        lock (_gate) return _hosts.Values.Select(SnapshotHost).OrderBy(host => host.Name).ToArray();
    }
    public int QueuedCount
    {
        get { lock (_gate) return _jobs.Values.Count(job => job.State == "queued"); }
    }

    public bool HasHealthyHost
    {
        get { lock (_gate) return _hosts.Values.Any(host => Now - host.LastHeartbeat < HealthyTime); }
    }
    public IReadOnlyList<PullGateHost> HealthyHosts()
    {
        lock (_gate) return _hosts.Values.Where(host => Now - host.LastHeartbeat < HealthyTime)
            .Select(SnapshotHost).ToArray();
    }

    /// <summary>Only queued jobs can be claimed by an idle pull gate worker.</summary>
    public (int Busy, int Queued)? Workload(string hostId)
    {
        lock (_gate)
        {
            if (!_hosts.ContainsKey(hostId)) return null;
            // An expired lease is still potentially executing on the host.
            return (_jobs.Values.Count(job => job.HostId == hostId && job.State == "claimed"),
                _jobs.Values.Count(job => job.State == "queued"));
        }
    }

    public DateTime? OldestQueuedAtUtc()
    {
        lock (_gate) return _jobs.Values.Where(job => job.State == "queued" && job.EnqueuedAt is not null)
            .Select(job => (DateTime?)job.EnqueuedAt!.Value.UtcDateTime).OrderBy(value => value).FirstOrDefault();
    }

    internal (int Count, DateTime? OldestAt) QueueObservation()
    {
        lock (_gate)
        {
            var queued = _jobs.Values.Where(job => job.State == "queued").ToArray();
            return (queued.Length, queued.All(job => job.EnqueuedAt is not null)
                ? queued.Min(job => job.EnqueuedAt?.UtcDateTime) : null);
        }
    }

    public IDisposable? TryFenceHostClaims(string hostId)
    {
        lock (_gate)
        {
            if (_restartFences.Contains("*") || _restartFences.Contains(hostId) || Workload(hostId) is not { Busy: 0 })
                return null;
            _restartFences.Add(hostId);
            try { SaveRestartFences(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _restartFences.Remove(hostId);
                return null;
            }
            return new GateRestartFence(this, hostId);
        }
    }

    public bool HasRestartFence(string hostId)
    {
        lock (_gate) return _restartFences.Contains("*") || _restartFences.Contains(hostId);
    }

    public void ReleaseRestartFence(string hostId)
    {
        lock (_gate)
        {
            if (!_restartFences.Remove(hostId)) return;
            try { SaveRestartFences(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { _restartFences.Add(hostId); }
        }
    }

    private sealed class GateRestartFence(PullGateStore owner, string hostId) : IRestartClaimFence
    {
        private bool _retained;
        public void Retain() => _retained = true;
        public void ConfirmTerminal() => _retained = false;
        public void Dispose()
        {
            if (_retained) return;
            lock (owner._gate)
            {
                owner._restartFences.Remove(hostId);
                try { owner.SaveRestartFences(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { owner._restartFences.Add(hostId); }
            }
        }
    }

    private string RestartFencePath => Path.Combine(_root, "restart-fences.json");
    private void LoadRestartFences()
    {
        if (!File.Exists(RestartFencePath)) return;
        try
        {
            foreach (var host in JsonSerializer.Deserialize<string[]>(File.ReadAllText(RestartFencePath)) ?? [])
                if (!string.IsNullOrWhiteSpace(host)) _restartFences.Add(host);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            _restartFences.Add("*");
        }
    }

    private void SaveRestartFences()
    {
        var temporary = RestartFencePath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, _restartFences.OrderBy(host => host).ToArray());
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, RestartFencePath, overwrite: true);
    }

    private PullGateHost SnapshotHost(PullGateHost host)
    {
        if (_capacity is { HasOverride: true })
        {
            var capacity = _capacity.Current(host.Id);
            host = host with { Slots = capacity.Slots, ProcessorCount = capacity.ProcessorsPerGate };
        }
        var active = _jobs.Values.Where(job => job.HostId == host.Id && job.State == "claimed"
            && job.ExpiresAt > Now).ToArray();
        return host with { Busy = active.Length, CurrentRun = active.FirstOrDefault()?.RunId };
    }

    internal IReadOnlyList<RuntimeReaderIdentity> RuntimeReaders()
    {
        lock (_gate)
        {
            RuntimeReaderIdentity Unknown(string host, string suffix) =>
                new(RuntimeReaderRoles.Gate, "pull:" + host + suffix, null, null, null, []);
            return _hosts.Values.Where(host => Now - host.LastHeartbeat < HealthyTime)
                .Select(host => host.RuntimeReader ?? Unknown(host.Id, ""))
                .Concat(_jobs.Values.Where(job => job.State == "claimed" && job.HostId is not null)
                    .Select(job => job.RuntimeReader ?? Unknown(job.HostId!, "/" + job.RunId)))
                .DistinctBy(reader => reader.Instance).ToArray();
        }
    }

    public PullGateHost Register(string id, string name, RuntimeReaderIdentity? runtimeReader = null,
        IReadOnlyList<string>? runKinds = null)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Gate host identity is invalid.");
        lock (_gate)
        {
            // Host capacity is an operator decision held by the server. The
            // worker cannot raise it by advertising more local slots.
            var slots = _capacity?.Current(id).Slots ?? _configuration?.GetValue<int?>($"RemoteGate:HostCapacity:{id}:Slots")
                ?? _configuration?.GetValue<int?>("RemoteGate:GateSlots") ?? 1;
            var processors = _capacity?.Current(id).ProcessorsPerGate ?? _configuration?.GetValue<int?>($"RemoteGate:HostCapacity:{id}:ProcessorCount")
                ?? _configuration?.GetValue<int?>("RemoteGate:ProcessorCount") ?? 2;
            if (slots is < 1 or > 64 || processors is < 1 or > 64)
                throw new ArgumentException("Server gate host capacity is invalid.");
            var active = _jobs.Values.FirstOrDefault(job => job.HostId == id && job.State == "claimed"
                && job.ExpiresAt > Now);
            var host = new PullGateHost(id, name, slots, processors, Now, active?.RunId)
            {
                RuntimeReader = GateReader(id, runtimeReader),
            };
            _hosts[id] = host;
            if (runKinds?.Contains(QuickCheckRuns.Kind) == true) _quickCheckHosts[id] = Now;
            return host with { Drained = HasRestartFence(id) };
        }
    }

    public string Enqueue(RemoteGateInvocation invocation, string bundlePath)
    {
        RemoteGateWorker.Validate(invocation, invocation.RunId);
        var folder = Folder(invocation.RunId);
        Directory.CreateDirectory(folder);
        File.Copy(bundlePath, Path.Combine(folder, "source.bundle"));
        File.WriteAllText(Path.Combine(folder, "request.json"),
            JsonSerializer.Serialize(invocation, Json));
        lock (_gate)
        {
            var job = new PullGateJob(invocation.RunId, invocation.BundleSha256, "queued",
                null, null, default, null, Now, invocation.Request.IntegrationPriority,
                StackedIntegration: invocation.Request.StackedIntegration, QuickCheck: invocation.Request.IsQuickCheck);
            Save(job);
            return job.RunId;
        }
    }

    public DateTimeOffset? StartedAt(string runId)
    {
        lock (_gate) return _jobs.TryGetValue(runId, out var job) && job.HostId is not null
            ? job.ClaimedAtUtc : null;
    }

    private static RuntimeReaderIdentity? GateReader(string hostId, RuntimeReaderIdentity? reader)
        => reader is null ? null : reader with
        {
            Role = RuntimeReaderRoles.Gate, Instance = "pull:" + hostId + "/" + reader.Instance,
        };

    /// <summary>
    /// Claims one queued run. The claim records the release identity the
    /// claiming process sends, never the latest registration of the
    /// principal: a draining process and its replacement share a principal,
    /// and the claim must stay attributed to the release that runs it.
    /// Without a sent identity the claim's reader stays unknown. A short check
    /// (AGT-5566) goes only to a process that names the kind.
    /// </summary>
    public PullGateClaim? Claim(string hostId, RuntimeReaderIdentity? runtimeReader = null,
        IReadOnlyList<string>? runKinds = null)
    {
        lock (_gate)
        {
            if (_restartFences.Contains("*") || _restartFences.Contains(hostId)) return null;
            if (!_hosts.TryGetValue(hostId, out var host) || Now - host.LastHeartbeat >= HealthyTime)
                return null;
            var capacity = _capacity?.Current(hostId);
            if (capacity is not null) host = host with { Slots = capacity.Slots,
                ProcessorCount = capacity.ProcessorsPerGate };
            var active = _jobs.Values.Where(job => job.HostId == hostId && job.State == "claimed"
                && job.ExpiresAt > Now).ToArray();
            var regular = active.Count(job => !job.UsesReservedIntegrationSlot);
            var integration = active.Length - regular;
            var job = _jobs.Values
                .Where(item => (item.State == "queued" || item.State == "claimed" && item.ExpiresAt <= Now
                        && AgentStudio.Runner.MonolithTransitionAdapter.MayReclaimExpiredGate(item.QuickCheck))
                    && (!item.QuickCheck || runKinds?.Contains(QuickCheckRuns.Kind) == true)
                    && AgentStudio.Runner.MonolithTransitionAdapter.MayClaimMergeCheck(
                        item.UsesReservedIntegrationSlot, regular, integration, host.Slots))
                .OrderBy(item => AgentStudio.Runner.MonolithTransitionAdapter.MergeCheckQueuePriority(item.IntegrationPriority, item.QuickCheck))
                .ThenBy(item => item.EnqueuedAt).ThenBy(item => item.RunId).FirstOrDefault();
            if (job is null) return null;
            var staleArtifacts = Path.Combine(Folder(job.RunId), "artifacts");
            if (Directory.Exists(staleArtifacts)) Directory.Delete(staleArtifacts, recursive: true);
            var claimed = job with { State = "claimed", HostId = hostId,
                Lease = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                ExpiresAt = Now.Add(LeaseTime), ClaimedAtUtc = Now, Progress = "claimed", RuntimeReader = GateReader(hostId, runtimeReader) };
            var requestPath = Path.Combine(Folder(job.RunId), "request.json");
            var invocation = JsonSerializer.Deserialize<RemoteGateInvocation>(
                File.ReadAllText(requestPath), Json)!;
            File.WriteAllText(requestPath, JsonSerializer.Serialize(invocation with
            {
                GateSlots = host.Slots, ProcessorCount = host.ProcessorCount,
            }, Json));
            Save(claimed);
            _hosts[hostId] = host with { CurrentRun = job.RunId };
            return new PullGateClaim(job.RunId, claimed.Lease!, claimed.ExpiresAt);
        }
    }

    public DateTimeOffset Heartbeat(string hostId, string runId, string lease, string? progress)
    {
        lock (_gate)
        {
            var job = RequireLease(hostId, runId, lease);
            var expiry = Now.Add(LeaseTime);
            Save(job with { ExpiresAt = expiry, Progress = progress ?? job.Progress });
            var host = _hosts[hostId];
            _hosts[hostId] = host with { LastHeartbeat = Now, CurrentRun = runId };
            return expiry;
        }
    }

    public void ReportProgress(string hostId, string runId, string lease, string progress)
    {
        if (progress.Length > 2048) throw new ArgumentException("Gate progress line is too long.");
        lock (_gate)
        {
            var job = RequireLease(hostId, runId, lease);
            Save(job with { Progress = progress });
        }
    }

    public string FileForLease(string hostId, string runId, string lease, string name)
    {
        lock (_gate)
        {
            RequireLease(hostId, runId, lease);
            return Path.Combine(Folder(runId), name);
        }
    }

    /// <summary>Serve only the objects newer than a verified host tip when it is an ancestor.</summary>
    public async Task<(string Path, string Digest)> BundleForLeaseAsync(string hostId, string runId,
        string lease, string? baseSha, CancellationToken ct)
    {
        var full = FileForLease(hostId, runId, lease, "source.bundle");
        var fullDigest = JsonSerializer.Deserialize<RemoteGateInvocation>(
            await File.ReadAllTextAsync(FileForLease(hostId, runId, lease, "request.json"), ct), Json)!
            .BundleSha256;
        if (baseSha is null) return (full, fullDigest);
        if (!RemoteBuildTestGateRunner.ValidSha(baseSha))
            throw new ArgumentException("Invalid source cache tip.", nameof(baseSha));
        var folder = Folder(runId);
        var thin = Path.Combine(folder, "source-" + baseSha.ToLowerInvariant() + ".bundle");
        if (File.Exists(thin)) return (thin, await DigestAsync(thin, ct));
        var temporary = Path.Combine(folder, "thin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var repository = Path.Combine(temporary, "source.git");
            await RemoteGateProcess.RunAsync("git", ["clone", "--bare", "--quiet", full, repository],
                temporary, TimeSpan.FromMinutes(2), ct);
            try
            {
                await RemoteGateProcess.RunAsync("git", ["-C", repository, "merge-base", "--is-ancestor",
                    baseSha, "refs/heads/gate-subject"], temporary, TimeSpan.FromMinutes(2), ct);
            }
            catch (IOException) { return (full, fullDigest); }
            var output = Path.Combine(temporary, "source.bundle");
            await RemoteGateProcess.RunAsync("git", RemoteGateTransport.BundleArguments(repository,
                output, [baseSha]), temporary, TimeSpan.FromMinutes(2), ct);
            File.Move(output, thin, overwrite: true);
            return (thin, await DigestAsync(thin, ct));
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    private static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
    }

    public void UploadArtifact(string hostId, string runId, string lease, string name, Stream input)
    {
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name)
            || name is "." or ".." || name.Length > 128)
            throw new ArgumentException("Invalid artifact name.");
        string target;
        lock (_gate)
        {
            RequireLease(hostId, runId, lease);
            var folder = Path.Combine(Folder(runId), "artifacts");
            Directory.CreateDirectory(folder);
            target = Path.Combine(folder, name);
        }
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[64 * 1024];
                long copied = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    copied += read;
                    if (copied > 512L * 1024 * 1024)
                        throw new InvalidDataException("Gate artifact exceeds 512 MiB.");
                    output.Write(buffer, 0, read);
                }
            }
            lock (_gate)
            {
                RequireLease(hostId, runId, lease);
                File.Move(temporary, target, true);
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public string? Artifact(string runId, string name)
    {
        if (name != Path.GetFileName(name) || name is "." or "..") return null;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(runId, out var job) || job.State != "completed") return null;
            var path = Path.Combine(Folder(runId), "artifacts", name);
            return File.Exists(path) ? path : null;
        }
    }

    public IReadOnlyList<string> Artifacts(string runId)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(runId, out var job) || job.State != "completed") return [];
            var folder = Path.Combine(Folder(runId), "artifacts");
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder).Select(Path.GetFileName).Where(name => name is not null)
                    .Select(name => name!).OrderBy(name => name).ToArray()
                : [];
        }
    }

    public void Complete(string hostId, string runId, string lease, RemoteGateResponse response)
    {
        lock (_gate)
        {
            var job = RequireLease(hostId, runId, lease);
            if (response.Version != 1 || response.RunId != runId
                || response.BundleSha256 != job.BundleSha256
                || response.Result.ExpectedSha is null)
                throw new InvalidDataException("Gate result does not match the claimed bundle.");
            var completed = response with { Result = response.Result with { Executor = $"pull:{hostId}/{runId}" } };
            File.WriteAllText(Path.Combine(Folder(runId), "response.json"),
                JsonSerializer.Serialize(completed, Json));
            Save(job with { State = "completed", Lease = null, Progress = "completed" });
            _hosts[hostId] = _hosts[hostId] with { LastHeartbeat = Now, CurrentRun = null };
        }
    }

    public RemoteGateResponse? Response(string runId)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(runId, out var job) || job.State != "completed") return null;
            return JsonSerializer.Deserialize<RemoteGateResponse>(
                File.ReadAllText(Path.Combine(Folder(runId), "response.json")), Json);
        }
    }

    public string? Progress(string runId)
    {
        lock (_gate) return _jobs.GetValueOrDefault(runId)?.Progress;
    }

    internal PullGateRunState RunState(string runId)
    {
        lock (_gate)
            return _jobs.GetValueOrDefault(runId) switch
            {
                null => PullGateRunState.Unknown,
                { State: "queued" } => PullGateRunState.Queued,
                { State: "completed" } => PullGateRunState.Completed,
                { State: "claimed" } job => job.ExpiresAt > Now ? PullGateRunState.Running : PullGateRunState.HostSilent,
                _ => PullGateRunState.Withdrawn,
            };
    }

    /// <summary>Takes a run back that no host has claimed yet; false when a host was faster.</summary>
    internal bool TryWithdraw(string runId)
    {
        lock (_gate)
        {
            if (RunState(runId) != PullGateRunState.Queued) return false;
            Abandon(runId);
            return true;
        }
    }

    /// <summary>Whether hosts answer, but none of them knows the run kind of the short check.</summary>
    internal bool OnlyOldHosts()
    {
        lock (_gate)
        {
            var healthy = _hosts.Values.Where(host => Now - host.LastHeartbeat < HealthyTime).ToArray();
            return healthy.Length > 0 && healthy.All(host => !_quickCheckHosts.TryGetValue(host.Id, out var named)
                || Now - named >= HealthyTime);
        }
    }

    /// <summary>Hands the folder with the uploaded files of a completed run to <paramref name="read"/>.</summary>
    internal void ReadArtifacts(string runId, Action<string> read)
    {
        if (RunState(runId) != PullGateRunState.Completed) throw new InvalidOperationException("The gate run is not completed.");
        read(Path.Combine(Folder(runId), "artifacts"));
    }

    public void Abandon(string runId)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(runId, out var job) || job.State == "completed") return;
            Save(job with { State = "abandoned", Lease = null });
        }
    }

    private PullGateJob RequireLease(string hostId, string runId, string lease)
    {
        if (!_jobs.TryGetValue(runId, out var job) || job.State != "claimed"
            || job.HostId != hostId || job.Lease != lease || job.ExpiresAt <= Now)
            throw new InvalidOperationException("Gate lease expired or was replaced.");
        return job;
    }

    private void Save(PullGateJob job)
    {
        var path = Path.Combine(Folder(job.RunId), "job.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(job, Json));
        File.Move(path + ".tmp", path, true);
        _jobs[job.RunId] = job;
    }
}
