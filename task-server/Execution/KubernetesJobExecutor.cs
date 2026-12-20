using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.CliHosting.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.Execution;

/// <summary>
/// Reconciles a single finite DEV fixture under a sealed fence. Lost is the
/// shared infrastructure outcome. The caller owns any retry with a higher fence.
/// </summary>
public sealed class KubernetesJobExecutor : IAttemptExecutor<KubernetesFixtureWork>, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly IKubernetesFixtureApi _api;
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly FileStream _owner;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Entry(string AttemptId, string Role, string LeaseId, long Fence, string Executor,
        AttemptExecutionState State, DateTime UpdatedAtUtc)
    {
        public AttemptExecutionChoice? Choice { get; init; }
        public KubernetesFixtureWork? Work { get; init; }
        public string? GrantToken { get; init; }
        public DateTime SubmittedAtUtc { get; init; }
        public string? JobUid { get; init; }
        public DateTime? CreateUncertainUntilUtc { get; init; }
        public string? PodUid { get; init; }
        public string? Reason { get; init; }
        public bool CancelRequested { get; init; }
        public bool CleanupComplete { get; init; }
        public string? ResultDigest { get; init; }
        [JsonIgnore]
        public AttemptExecutionKey Key => new(AttemptId, LeaseId, Fence);
        [JsonIgnore]
        public AttemptExecutionRequest Request => new(Role, Key, Choice!);
    }

    public KubernetesJobExecutor(IKubernetesFixtureApi api, string stateDirectory, TimeProvider? clock = null)
    {
        _api = api;
        _directory = Path.GetFullPath(stateDirectory);
        _clock = clock ?? TimeProvider.System;
        ProtectedLocalFile.CreateDirectory(_directory);
        // A restart can adopt a Job, but two live controllers cannot issue grants from the same ledger.
        _owner = new FileStream(Path.Combine(_directory, "controller.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public string Kind => AttemptExecutorKinds.KubernetesJob;
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public Task<AttemptExecutionStatus> SubmitAsync(AttemptExecutionRequest request, KubernetesFixtureWork work, CancellationToken ct)
        => LockedAsync(async () =>
        {
            AttemptExecutionContract.Validate(request.Choice);
            if (request.Choice.Executor != Kind) throw Error(AttemptExecutionErrorClass.ExecutorUnavailable);
            KubernetesFixturePlan.Validate(request, work);
            var key = request.Key;
            if (Read(key.AttemptId) is { } existing)
            {
                CheckFence(key, existing, allowHigher: true);
                if (key.Fence == existing.Fence)
                {
                    if ((existing.Choice is { } choice && !choice.SameBinding(request.Choice))
                        || (existing.Work is { } savedWork && savedWork != work))
                        throw Error(AttemptExecutionErrorClass.ChoiceConflict);
                    return Status(await ReconcileAsync(existing, ct));
                }
                // A collected result still needs its caller's durable acknowledgement.
                if (existing.State == AttemptExecutionState.Collected) throw Error(AttemptExecutionErrorClass.ResultConflict);
                if (AttemptExecutionContract.CanMove(existing.State, AttemptExecutionState.Cancelled))
                    existing = await CancelCoreAsync(existing, "higher fence superseded the fixture", ct);
                await CleanupAsync(existing, ct);
            }
            var entry = Write(new Entry(key.AttemptId, request.Role, key.LeaseId, key.Fence, Kind,
                AttemptExecutionState.Submitted, Now)
            {
                Choice = request.Choice, Work = work, SubmittedAtUtc = Now,
                GrantToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            });
            return Status(await ReconcileAsync(entry, ct));
        }, ct);

    public Task<AttemptExecutionStatus> LookupAsync(AttemptExecutionKey key, CancellationToken ct)
        => LockedAsync(async () => Status(await ReconcileAsync(Require(key), ct)), ct);

    public Task<AttemptExecutionStatus> CancelAsync(AttemptExecutionKey key, string reason, CancellationToken ct)
        => LockedAsync(async () => Status(await CancelCoreAsync(Require(key), reason, ct)), ct);

    public Task<AttemptExecutionResult?> CollectResultAsync(AttemptExecutionKey key, CancellationToken ct)
        => LockedAsync<AttemptExecutionResult?>(async () =>
        {
            var entry = await ReconcileAsync(Require(key), ct);
            if (AttemptExecutionContract.IsActive(entry.State)) return null;
            if (entry.State is AttemptExecutionState.Cancelled or AttemptExecutionState.Lost)
                throw Error(AttemptExecutionErrorClass.ResultMissing);
            var payload = ReadPayload(entry);
            if (entry.State == AttemptExecutionState.Exited) Write(entry with { State = AttemptExecutionState.Collected });
            return new AttemptExecutionResult(key, Kind, "succeeded", 0, entry.ResultDigest!, payload);
        }, ct);

    public Task<AttemptExecutionStatus> AcknowledgeAsync(AttemptExecutionKey key, string resultDigest, CancellationToken ct)
        => LockedAsync(async () =>
        {
            var entry = Require(key);
            if (entry.State is not (AttemptExecutionState.Collected or AttemptExecutionState.Acknowledged))
                throw Error(AttemptExecutionErrorClass.ResultMissing);
            if (entry.ResultDigest != resultDigest) throw Error(AttemptExecutionErrorClass.ResultConflict);
            if (entry.State == AttemptExecutionState.Collected)
                entry = Write(entry with { State = AttemptExecutionState.Acknowledged });
            // A lost delete reply cannot undo an acknowledgement. Replay finishes the cleanup.
            return Status(await CleanupAsync(entry, ct));
        }, ct);

    /// <summary>One grant per fence, replayable only by the same observed Job-owned Pod UID.</summary>
    public Task<bool> GrantStartAsync(AttemptExecutionKey key, string token, string podUid, CancellationToken ct)
        => LockedAsync(async () =>
        {
            var entry = Require(key);
            if (!AttemptExecutionContract.IsActive(entry.State) || entry.CancelRequested || entry.GrantToken is null
                || string.IsNullOrWhiteSpace(podUid) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entry.GrantToken), Encoding.UTF8.GetBytes(token)))
                return false;
            try
            {
                entry = await ReconcileAsync(entry, ct);
                if (!AttemptExecutionContract.IsActive(entry.State) || entry.JobUid is null || entry.Reason is not null)
                    return false;
                var pods = await _api.FindPodsAsync(entry.AttemptId, ct);
                if (!pods.Any(p => p.JobUid == entry.JobUid && p.Uid == podUid && p.Phase == "Running" && !p.Deleting)) return false;
                if (entry.PodUid is not null) return entry.PodUid == podUid;
                Write(entry with { PodUid = podUid, State = AttemptExecutionState.Running });
                return true;
            }
            catch (KubernetesApiUnavailableException) { return false; }
        }, ct);

    public async Task<AttemptExecutionStatus> WaitAsync(AttemptExecutionKey key, CancellationToken ct)
    {
        while (true)
        {
            var status = await LookupAsync(key, ct);
            if (!AttemptExecutionContract.IsActive(status.State)) return status;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task<Entry> ReconcileAsync(Entry entry, CancellationToken ct)
    {
        if (entry.CancelRequested && !AttemptExecutionContract.IsTerminal(entry.State))
            return await CancelCoreAsync(entry, entry.Reason!, ct);
        if (!AttemptExecutionContract.IsActive(entry.State)) return entry;
        if (entry.Work is null || entry.Choice is null || entry.GrantToken is null)
            return Lost(entry, "executor-lost: no Kubernetes fixture binding was recorded");
        try
        {
            var job = await FindJobAsync(entry, ct);
            if (job is null)
            {
                if (entry.JobUid is not null) return Lost(entry, "executor-lost: Job disappeared");
                if (entry.CreateUncertainUntilUtc > Now) return entry;
                if (Now >= entry.SubmittedAtUtc.AddSeconds(KubernetesFixturePlan.SchedulingSeconds))
                    return Lost(entry, "executor-lost: Pending scheduling deadline exceeded");
                // Persist the in-flight window before sending. A cancelled uncertain create cannot
                // be declared absent while an admitted API request may still be completing.
                entry = Write(entry with { CreateUncertainUntilUtc = Now.AddSeconds(KubernetesFixturePlan.CreateUncertaintySeconds), Reason = "kubernetes-api-uncertain" });
                var uid = await _api.CreateJobAsync(KubernetesFixturePlan.Render(entry.Request, entry.Work, entry.GrantToken), ct);
                return Write(entry with { JobUid = uid, CreateUncertainUntilUtc = null, Reason = null });
            }
            if (entry.JobUid is null) entry = Write(entry with { JobUid = job.Uid, CreateUncertainUntilUtc = null });
            var pods = (await _api.FindPodsAsync(entry.AttemptId, ct)).Where(p => p.JobUid == job.Uid).ToArray();
            var granted = pods.SingleOrDefault(p => p.Uid == entry.PodUid);
            if (entry.PodUid is not null && granted is null) return Lost(entry, "executor-lost: granted Pod disappeared");
            var failure = KubernetesFixtureObservation.Failure(job, pods, granted,
                Now >= entry.SubmittedAtUtc.AddSeconds(KubernetesFixturePlan.SchedulingSeconds),
                Now >= entry.SubmittedAtUtc.AddSeconds(KubernetesFixturePlan.ActiveSeconds));
            if (failure is not null) return Lost(entry, failure);
            if (job.Condition == "Complete")
            {
                if (granted is not { Phase: "Succeeded", ExitCode: 0 }) return Lost(entry, "executor-lost: no successful granted Pod");
                var payload = await _api.ReadLogsAsync(granted.Name, ct);
                if (payload.TrimEnd('\r', '\n') != KubernetesFixturePlan.ResultPrefix + granted.Uid)
                    return Lost(entry, "executor-lost: fixture result did not match the grant");
                var digest = Digest(payload);
                ProtectedLocalFile.WriteAtomically(PayloadPath(entry), payload, overwrite: true);
                return Write(entry with { State = AttemptExecutionState.Exited, ResultDigest = digest, Reason = null });
            }
            return entry.Reason is null ? entry : Write(entry with { Reason = null });
        }
        catch (KubernetesJobRejectedException ex) { return Lost(entry with { CreateUncertainUntilUtc = null }, "executor-lost: " + ex.Message); }
        catch (KubernetesApiUnavailableException) { return Write(entry with { Reason = "kubernetes-api-uncertain" }); }
    }

    private async Task<Entry> CancelCoreAsync(Entry entry, string reason, CancellationToken ct)
    {
        if (entry.State is AttemptExecutionState.Lost or AttemptExecutionState.Cancelled or AttemptExecutionState.Acknowledged)
            return await CleanupAsync(entry, ct);
        if (!AttemptExecutionContract.CanMove(entry.State, AttemptExecutionState.Cancelled)) return entry;
        if (!entry.CancelRequested) entry = Write(entry with { CancelRequested = true, Reason = reason });
        entry = await CleanupAsync(entry, ct);
        return Write(entry with { State = AttemptExecutionState.Cancelled });
    }

    private async Task<Entry> CleanupAsync(Entry entry, CancellationToken ct)
    {
        if (entry.CleanupComplete || entry.Work is null) return entry;
        // The Job UID precondition prevents removal of an unrelated replacement.
        using var cleanupDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cleanupDeadline.CancelAfter(TimeSpan.FromSeconds(90));
        var cleanupToken = cleanupDeadline.Token;
        while (await FindJobAsync(entry, cleanupToken) is { } job)
        {
            if (entry.JobUid is null) entry = Write(entry with { JobUid = job.Uid, CreateUncertainUntilUtc = null });
            if (!job.Deleting) await _api.DeleteJobAsync(job, cleanupToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cleanupToken);
        }
        if (entry.CreateUncertainUntilUtc > Now)
            throw new KubernetesApiUnavailableException("Uncertain create is still within its API request window.");
        if (entry.JobUid is { } uid && (await _api.FindPodsAsync(entry.AttemptId, cleanupToken)).Any(p => p.JobUid == uid))
            throw new KubernetesApiUnavailableException("Job deletion has not removed its Pods yet.");
        return Write(entry with { CleanupComplete = true });
    }

    private async Task<FixtureJob?> FindJobAsync(Entry entry, CancellationToken ct)
    {
        var name = KubernetesFixturePlan.JobName(entry.Key);
        var jobs = await _api.FindJobsAsync(entry.AttemptId, ct);
        var job = jobs.SingleOrDefault(j => j.Name == name);
        if (jobs.Any(j => j.Name != name)) throw Error(AttemptExecutionErrorClass.ChoiceConflict);
        if (job is not null && (job.LeaseId != entry.LeaseId || job.Fence != entry.Fence
            || job.Binding != KubernetesFixturePlan.Binding(entry.Request, entry.Work!, entry.GrantToken!)
            || entry.JobUid is not null && job.Uid != entry.JobUid))
            throw Error(AttemptExecutionErrorClass.ChoiceConflict);
        return job;
    }

    private Entry Lost(Entry entry, string reason) => Write(entry with { State = AttemptExecutionState.Lost, Reason = reason });
    private static AttemptExecutionStatus Status(Entry entry) => new(entry.Key, entry.Executor, entry.State, entry.Choice, entry.Reason, entry.UpdatedAtUtc);
    private static AttemptExecutionException Error(AttemptExecutionErrorClass error) => new(error, AttemptExecutionContract.Code(error));

    private Entry Require(AttemptExecutionKey key)
    {
        var entry = Read(key.AttemptId) ?? throw Error(AttemptExecutionErrorClass.UnknownAttempt);
        CheckFence(key, entry, allowHigher: false);
        return entry;
    }

    private static void CheckFence(AttemptExecutionKey key, Entry entry, bool allowHigher)
    {
        if (key.Fence < entry.Fence || key.Fence == entry.Fence && key.LeaseId != entry.LeaseId)
            throw Error(AttemptExecutionErrorClass.StaleFence);
        if (!allowHigher && key.Fence > entry.Fence) throw Error(AttemptExecutionErrorClass.UnknownAttempt);
    }

    private string EntryPath(string attemptId) => Path.Combine(_directory, KubernetesFixturePlan.Hash(attemptId) + ".json");
    private string PayloadPath(Entry entry) => Path.Combine(_directory, KubernetesFixturePlan.JobName(entry.Key) + ".result");
    private Entry? Read(string attemptId) => File.Exists(EntryPath(attemptId))
        ? JsonSerializer.Deserialize<Entry>(File.ReadAllText(EntryPath(attemptId)), Json) ?? throw new InvalidDataException("Empty fixture ledger entry.") : null;

    private Entry Write(Entry entry)
    {
        entry = entry with { UpdatedAtUtc = Now };
        ProtectedLocalFile.WriteAtomically(EntryPath(entry.AttemptId), JsonSerializer.Serialize(entry, Json), overwrite: true);
        return entry;
    }

    private static string Digest(string payload) => "sha256:" + KubernetesFixturePlan.Hash(payload);
    private string ReadPayload(Entry entry)
    {
        string payload;
        try { payload = File.ReadAllText(PayloadPath(entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Error(AttemptExecutionErrorClass.ResultMissing); }
        if (Digest(payload) != entry.ResultDigest) throw Error(AttemptExecutionErrorClass.ResultConflict);
        return payload;
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await action(); }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        _owner.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
