using AgentStudio.Pipeline;
using RunnerProcessInventory = AgentStudio.TaskServer.Contracts.RunnerProcessInventory;
using SelectionRoute = AgentStudio.TaskServer.Contracts.SelectionRoute;

namespace AgentStudio.RunnerProtocol;

/// <summary>
/// Compatibility facade for the runner lease API. Canonical identity, lease,
/// fence, epoch, heartbeat, and restart persistence are owned by
/// <see cref="AttemptAuthorityService"/>; this type preserves the established
/// lease wire contract while callers migrate to explicit Attempt IDs. Epochs
/// identify claim generations; an older epoch remains valid while its exact
/// current lease drains.
/// </summary>
public sealed class RunLeaseService
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(PickupLockFile.LeaseTtlSeconds);

    // Serializes a local lease release with an HTTP stop acknowledgement. A
    // request accepted while the lease is held must be visible to release.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _localStopGates =
        new(StringComparer.OrdinalIgnoreCase);

    internal SemaphoreSlim LocalStopGate(string taskKey)
        => _localStopGates.GetOrAdd(taskKey, static _ => new SemaphoreSlim(1, 1));

    // The result upload each lease is in, for the card. A restart forgets it
    // and the next package states it again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskResultUpload> _resultUploads =
        new(StringComparer.Ordinal);

    internal void RecordResultUpload(string? leaseId, int sent, int total)
    {
        if (Blank(leaseId) || total <= 0) return;
        _resultUploads[leaseId!] = new TaskResultUpload(Math.Clamp(sent, 0, total), total);
    }

    internal void EndResultUpload(string? leaseId)
    {
        if (!Blank(leaseId)) _resultUploads.TryRemove(leaseId!, out _);
    }

    internal TaskResultUpload? ResultUpload(string leaseId) => _resultUploads.GetValueOrDefault(leaseId);

    private readonly AttemptAuthorityService _authority;
    private readonly Func<DateTime> _utcNow;
    private readonly IntegrationConflictOwnership? _conflicts;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public RunLeaseService(ILogger<RunLeaseService> logger, AttemptAuthorityService authority)
        : this(logger, authority, null)
    {
    }

    internal RunLeaseService(ILogger<RunLeaseService> logger, AttemptAuthorityService authority,
        Func<DateTime>? utcNow, IntegrationConflictOwnership? conflicts = null)
    {
        _authority = authority;
        _conflicts = conflicts;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public RunLeaseService(ILogger<RunLeaseService> logger, Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _authority = new AttemptAuthorityService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AttemptAuthorityService>.Instance,
            _utcNow);
    }

    /// <summary>
    /// The linked-conflict refusal a claim of this card would meet, read before
    /// any lease is taken (AGT-4815), or null when the card may try to acquire.
    /// </summary>
    internal string? ConflictHold(TaskInfo card, string branch)
        => _conflicts?.ClaimHold(card, branch, PreviousConflictAttemptRetired);

    private bool PreviousConflictAttemptRetired(AgentStudio.OrchestrationDecisions.ConflictOwner prior)
        => _authority.GetRun(prior.AttemptId) is not { State: AttemptLifecycleState.Leased, Lease: { } lease }
           || lease.ExpiresAt <= _utcNow();

    internal RunLeaseResponse GuardClaim(TaskInfo card, string branch, Func<RunLeaseResponse> acquire)
        => _conflicts?.Acquire(card, branch, acquire, PreviousConflictAttemptRetired,
            lease => Release(new RunLeaseReleaseRequest(lease.TaskKey, lease.LeaseId, lease.FencingToken,
                lease.RunnerId, lease.AttemptId, lease.AuthorityEpoch, $"conflict-claim-refused:{lease.LeaseId}")))
            ?? acquire();

    public RunLeaseResponse TryAcquire(RunLeaseAcquireRequest request)
        => TryAcquire(request, null);

    /// <param name="providerUse">
    /// The CLI and sign-in the run uses, counted against <see cref="ClaudeParallelCap"/>.
    /// Null for a run that does not use a host sign-in.
    /// </param>
    /// <param name="admittedRoute">The final coding route to replay with this attempt.</param>
    /// <param name="routeOrigin">The card route and fallback decision saved with the fence.</param>
    internal RunLeaseResponse TryAcquire(RunLeaseAcquireRequest request, RunnerProcessInventory? inventory,
        ProviderLeaseUse? providerUse = null, SelectionRoute? admittedRoute = null,
        AgentStudio.TaskServer.Contracts.SessionRouteOrigin? routeOrigin = null)
    {
        if (Blank(request.TaskKey) || Blank(request.RunnerId))
            return new RunLeaseResponse("Invalid", false, null, "TaskKey and RunnerId are required.");

        var result = _authority.AcquireRun(
            request.TaskKey,
            Blank(request.RepositoryId) ? $"legacy:{Normalize(request.TaskKey)}" : request.RepositoryId!,
            request.SourceRunAttemptId,
            request.RunnerId,
            request.Hostname,
            request.RequestedTtlSeconds,
            Blank(request.IdempotencyKey) ? NewDelivery("lease-acquire") : request.IdempotencyKey!,
            request.RunnerName,
            request.BackendName,
            request.Pid,
            request.ClientId,
            request.LeaseInstanceId,
            request.BriefVersion,
            inventory,
            request.SignInPool,
            providerUse,
            admittedRoute,
            routeOrigin);

        return result.Status switch
        {
            AttemptWriteStatus.Accepted => new RunLeaseResponse("Acquired", true, ToLease(result.RunAttempt)),
            AttemptWriteStatus.Duplicate when result.RunAttempt?.Lease is not null
                => new RunLeaseResponse("AlreadyOwn", true, ToLease(result.RunAttempt)),
            AttemptWriteStatus.InvalidState => new RunLeaseResponse("Held", false, ToLease(result.RunAttempt), result.Message),
            AttemptWriteStatus.Invalid => new RunLeaseResponse("Invalid", false, null, result.Message),
            AttemptWriteStatus.ClaudeParallelCap
                => new RunLeaseResponse(ClaudeParallelCap.Code, false, null, result.Message),
            _ => new RunLeaseResponse(result.Status.ToString(), false, ToLease(result.RunAttempt), result.Message),
        };
    }

    /// <summary>
    /// Read before a claim prepares a card. <see cref="TryAcquire(RunLeaseAcquireRequest, RunnerProcessInventory?, ProviderLeaseUse?, SelectionRoute?, AgentStudio.TaskServer.Contracts.SessionRouteOrigin?)"/>
    /// repeats the check in the same step that takes the lease.
    /// </summary>
    internal bool HasClaudeRoom(ProviderLeaseUse use) => _authority.HasClaudeRoom(use);

    /// <summary>The waiting reason behind <see cref="HasClaudeRoom"/>, or null when there is room.</summary>
    internal string? ClaudeRefusal(ProviderLeaseUse use) => _authority.ClaudeRefusal(use);

    /// <summary>
    /// Replays a daemon acquire delivery before the server selects a Ready
    /// task. A null result means the delivery has never acquired a task; any
    /// non-null result is authoritative and must not fall through to selection.
    /// </summary>
    public RunLeaseResponse? TryReplayAcquire(string runnerId, string idempotencyKey)
        => TryReplayAcquire(runnerId, idempotencyKey, out _);

    internal RunLeaseResponse? TryReplayAcquire(string runnerId, string idempotencyKey, out SelectionRoute? admittedRoute)
    {
        var result = _authority.ReplayRunAcquire(runnerId, idempotencyKey, out admittedRoute);
        if (result.Status == AttemptWriteStatus.NotFound) return null;
        return result.Status switch
        {
            AttemptWriteStatus.Duplicate when result.RunAttempt?.Lease is not null
                => new RunLeaseResponse("AlreadyOwn", true, ToLease(result.RunAttempt)),
            AttemptWriteStatus.Invalid
                => new RunLeaseResponse("Invalid", false, null, result.Message),
            _ => new RunLeaseResponse(
                result.Status.ToString(), false, ToLease(result.RunAttempt), result.Message),
        };
    }

    public RunLeaseResponse Renew(RunLeaseHeartbeatRequest request, Func<string?>? beforeRenew = null)
    {
        if (request.Finalizing && (Blank(request.TaskKey) || Blank(request.LeaseId)
            || Blank(request.RunnerId) || Blank(request.AttemptId) || request.AuthorityEpoch is null))
            return new RunLeaseResponse("Invalid", false, null, "Completion custody requires the exact fenced lease.");
        var reference = ResolveReference(
            request.TaskKey, request.AttemptId, request.FencingToken, request.AuthorityEpoch,
            request.IdempotencyKey, "lease-renew");
        if (reference is null)
            return new RunLeaseResponse("NotHeld", false, null, "No canonical RunAttempt is held for this task.");

        var result = _authority.RenewRun(
            reference, request.RunnerId, request.RequestedTtlSeconds, request.LeaseId, beforeRenew,
            expectedTaskKey: request.TaskKey, finalizing: request.Finalizing, inventory: request.Inventory,
            capacityWait: request.CapacityWait);
        return MapMutation(result, "Renewed");
    }

    public RunLeaseResponse Release(RunLeaseReleaseRequest request, Action? beforeRelease = null,
        Action? beforeActiveRelease = null)
    {
        var before = Current(request.TaskKey);
        var reference = ResolveReference(
            request.TaskKey, request.AttemptId, request.FencingToken, request.AuthorityEpoch,
            request.IdempotencyKey, "lease-release");
        if (reference is null)
            return new RunLeaseResponse("NotHeld", false, null, "No canonical RunAttempt is held for this task.");

        // Retire the matching stop while the exact lease is still held. Once a
        // stopped attempt is settled, Peek already reports Free.
        if (beforeRelease is not null
            && IsCurrent(request.TaskKey, request.LeaseId, request.FencingToken, request.RunnerId)
            && string.Equals(before?.AttemptId, request.AttemptId, StringComparison.Ordinal)
            && before?.AuthorityEpoch == request.AuthorityEpoch)
            beforeRelease();

        if (string.Equals(request.Outcome, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            var settled = _authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = reference with { IdempotencyKey = reference.IdempotencyKey + ":settle" },
                Outcome = "stopped",
                Reason = "Operator stopped the local run.",
                ExecutorId = request.RunnerId,
                LeaseId = request.LeaseId,
                ExpectedTaskKey = request.TaskKey,
                RequireResultSha = false,
            });
            if (!settled.Accepted) return MapMutation(settled, "Released");
        }
        var result = _authority.ReleaseRun(reference, request.RunnerId, request.LeaseId,
            expectedTaskKey: request.TaskKey, beforeActiveRelease: beforeActiveRelease);
        var mapped = MapMutation(result, "Released");
        if (result.Accepted) EndResultUpload(request.LeaseId);
        return mapped with { Lease = mapped.Lease ?? ToLease(before) };
    }

    internal bool IsCompletionPending(string taskKey) => Current(taskKey)?.CompletionPending == true;

    /// <summary>
    /// AGT-4774: the current attempt that still owns its completion, or null.
    /// Records from before the pending timestamp fall back to the settle time
    /// or the last heartbeat.
    /// </summary>
    internal PendingRunCompletion? PendingCompletion(string taskKey)
        => Current(taskKey) is { CompletionPending: true } run
            ? new PendingRunCompletion(run.AttemptId, PendingCompletionRecoveryPolicy.PendingSince(run))
            : null;

    public RunLeaseResponse Peek(string taskKey)
    {
        if (Blank(taskKey)) return new RunLeaseResponse("Invalid", false, null, "TaskKey is required.");
        var run = Current(taskKey);
        if (run is not { State: AttemptLifecycleState.Leased, Lease: not null }
            || run.Lease.ExpiresAt <= _utcNow())
            return new RunLeaseResponse("Free", false, null);
        return new RunLeaseResponse("Held", false, ToLease(run));
    }

    /// <summary>
    /// AGT-5439: the live lease of a card and the key it was found under.
    /// Remote claims file the run under the authority key (the visible card
    /// key); older callers can still hold a lease under the storage key.
    /// Without a live lease the key is the authority key.
    /// </summary>
    internal CardRunLease FindLive(TaskInfo card)
    {
        var authorityKey = TaskIdentity.AuthorityKey(card);
        if (Peek(authorityKey).Lease is { } lease) return new(authorityKey, lease);
        return authorityKey != card.TaskKey && Peek(card.TaskKey).Lease is { } stored
            ? new(card.TaskKey, stored)
            : new(authorityKey, null);
    }

    /// <summary>
    /// AGT-5332: a recovery sweep may move a progress card only after its run
    /// has let go of it. A live lease or a completion the current attempt still
    /// owns under any of the keys keeps the card with its host.
    /// </summary>
    public bool HoldsRun(IEnumerable<string> taskKeys)
        => taskKeys.Any(key => Peek(key).Outcome == "Held" || IsCompletionPending(key));

    /// <summary>
    /// Read-side inspection that retains the most recent expired or released
    /// owner for health and historical attribution. It never grants authority:
    /// only <see cref="Peek"/> and <see cref="IsCurrent"/> describe a live lease.
    /// </summary>
    public RunLeaseInspection Inspect(string taskKey)
    {
        if (Blank(taskKey)) return new RunLeaseInspection("none", null);
        var run = Current(taskKey);
        if (run?.Lease is null) return new RunLeaseInspection("none", null);
        var active = run.State == AttemptLifecycleState.Leased
                     && run.Lease.ExpiresAt > _utcNow();
        var state = active
            ? "active"
            : run.Lease.ExpiresAt <= _utcNow() ? "expired" : "released";
        return new RunLeaseInspection(state, ToLease(run));
    }

    /// <summary>Display-only lease read from the last committed authority publication.</summary>
    public RunLeaseInspection InspectBoard(string taskKey)
    {
        if (Blank(taskKey)) return new RunLeaseInspection("none", null);
        var snapshot = _authority.ReadBoardAuthoritySnapshot();
        if (snapshot.Runs is null || !snapshot.Runs.TryGetValue(Normalize(taskKey), out var run))
            return new RunLeaseInspection("none", null);
        var lease = run.Lease;
        var now = _utcNow();
        var state = run.State == AttemptLifecycleState.Leased && lease.ExpiresAt > now
            ? "active" : lease.ExpiresAt <= now ? "expired" : "released";
        return new RunLeaseInspection(state, new RunLeaseInfoDto(
            run.TaskKey, lease.ExecutorId,
            string.IsNullOrWhiteSpace(lease.ExecutorDisplayName) ? lease.ExecutorId : lease.ExecutorDisplayName,
            lease.HostId, lease.ProcessId, lease.BackendName ?? "remote", lease.LeaseId,
            lease.Fence, lease.AcquiredAt, lease.ExpiresAt, run.AttemptId, run.AuthorityEpoch)
        {
            LastHeartbeatAt = lease.LastHeartbeat,
            ClientId = string.IsNullOrWhiteSpace(lease.ClientId) ? null : lease.ClientId,
        });
    }

    /// <summary>
    /// The §8.2C write gate: a state-affecting write (log-chunk ingestion, timeline
    /// append, run completion, lane transition, integration, cleanup) is allowed
    /// only while this exact lease is still current. After a TTL takeover raised the
    /// fencing token, an old holder's token no longer matches, so this returns false
    /// and the caller rejects the stale write instead of corrupting task state.
    /// </summary>
    public bool IsCurrent(string taskKey, string leaseId, long fencingToken, string runnerId)
    {
        var run = Current(taskKey);
        return run is { State: AttemptLifecycleState.Leased, Lease: not null }
               && run.LastFence == fencingToken
               && run.Lease.ExpiresAt > _utcNow()
               && string.Equals(run.Lease.LeaseId, leaseId, StringComparison.Ordinal)
               && string.Equals(run.Lease.ExecutorId, Normalize(runnerId), StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-5627: whether a release comes from the card's newest attempt after its
    /// authority ended with the host. The exact fenced identity must match, so a
    /// superseded, revoked, stopped or completed attempt never qualifies.
    /// </summary>
    internal bool IsInterruptedAttempt(RunLeaseReleaseRequest request)
    {
        var run = Current(request.TaskKey);
        if (run is not { Lease: not null, CompletionPending: false }
            || !string.Equals(run.AttemptId, request.AttemptId, StringComparison.Ordinal)
            || run.AuthorityEpoch != request.AuthorityEpoch
            || run.LastFence != request.FencingToken
            || !string.Equals(run.Lease.LeaseId, request.LeaseId, StringComparison.Ordinal)
            || !string.Equals(run.Lease.ExecutorId, Normalize(request.RunnerId), StringComparison.Ordinal))
            return false;
        // A lost worker whose lease is still live gets its continuation round. After
        // the expiry that round has no authority left to move the card.
        return LostWorkerContinuationPolicy.IsLostWorkerRelease(request.Outcome)
            ? run.State == AttemptLifecycleState.Leased && run.Lease.ExpiresAt <= _utcNow()
            : request.Outcome == InterruptedRunWork.DeadlineOutcome
              && run.State is AttemptLifecycleState.Leased or AttemptLifecycleState.Pending;
    }

    public AttemptWriteReference? CurrentWriteReference(string taskKey, string? idempotencyKey = null)
    {
        var run = Current(taskKey);
        return run is not { Lease: not null }
            ? null
            : new AttemptWriteReference(
            run.AttemptId,
            run.LastFence,
            run.AuthorityEpoch,
            Blank(idempotencyKey) ? NewDelivery("write") : idempotencyKey!);
    }

    private AttemptWriteReference? ResolveReference(
        string taskKey,
        string? attemptId,
        long fence,
        long? epoch,
        string? idempotencyKey,
        string operation)
    {
        var run = Blank(attemptId) ? Current(taskKey) : _authority.GetRun(attemptId!);
        if (run is null) return null;
        return new AttemptWriteReference(
            run.AttemptId,
            fence,
            epoch.GetValueOrDefault(run.AuthorityEpoch),
            Blank(idempotencyKey) ? NewDelivery(operation) : idempotencyKey!);
    }

    private RunAttemptDto? Current(string taskKey) => _authority.GetTaskProjection(taskKey).CurrentRunAttempt;

    private static RunLeaseResponse MapMutation(AttemptWriteResult result, string success)
    {
        var outcome = result.Status switch
        {
            AttemptWriteStatus.Accepted => success,
            AttemptWriteStatus.Duplicate => success,
            AttemptWriteStatus.LeaseExpired => "Expired",
            AttemptWriteStatus.StaleFence or AttemptWriteStatus.AuthorityEpochMismatch or AttemptWriteStatus.Superseded => "StaleToken",
            AttemptWriteStatus.NotFound => "NotHeld",
            _ => result.Status.ToString(),
        };
        var message = result.RunAttempt?.TerminalOutcome == "operator-revoked"
                ? "The operator revoked this run."
                : result.Message;
        return new RunLeaseResponse(outcome, outcome == "Renewed", ToLease(result.RunAttempt), message);
    }

    private static RunLeaseInfoDto? ToLease(RunAttemptDto? run)
    {
        if (run?.Lease is null) return null;
        var lease = run.Lease;
        return new RunLeaseInfoDto(
            run.TaskKey,
            lease.ExecutorId,
            string.IsNullOrWhiteSpace(lease.ExecutorDisplayName) ? lease.ExecutorId : lease.ExecutorDisplayName,
            lease.HostId,
            lease.ProcessId,
            lease.BackendName ?? "remote",
            lease.LeaseId,
            lease.Fence,
            lease.AcquiredAt,
            lease.ExpiresAt,
            run.AttemptId,
            run.AuthorityEpoch)
        {
            LastHeartbeatAt = lease.LastHeartbeat,
            ClientId = string.IsNullOrWhiteSpace(lease.ClientId) ? null : lease.ClientId,
        };
    }

    private static string NewDelivery(string operation) => $"{operation}:{Guid.NewGuid():N}";
    private static string Normalize(string? value) => (value ?? string.Empty).Trim();
    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);
}

public sealed record RunLeaseInspection(string State, RunLeaseInfoDto? Lease);

/// <summary>AGT-4774: a run attempt whose completion the server has not yet acknowledged.</summary>
internal sealed record PendingRunCompletion(string AttemptId, DateTime Since);

/// <summary>A card's live run lease, or null, with the key that holds it (AGT-5439).</summary>
internal sealed record CardRunLease(string Key, RunLeaseInfoDto? Lease);
