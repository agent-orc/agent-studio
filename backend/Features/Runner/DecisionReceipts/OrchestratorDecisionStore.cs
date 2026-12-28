using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Runner;

/// <summary>
/// Durable AGT-W73 OD-S1 records under <c>&lt;TaskRepository&gt;/.orchestrator-decisions</c>:
/// the grounds input frozen when an occurrence is created, the claimable
/// shadow model jobs that runner hosts execute with their own provider
/// credentials, and one immutable decision receipt per occurrence. The first
/// stored input and receipt of an occurrence win; replays return them.
/// </summary>
public sealed class OrchestratorDecisionStore
{
    public const int MaxCallsPerCard = DecisionCostCapPolicy.MaxCallsPerCard;
    public const decimal MaxPricedUsdPerCard = DecisionCostCapPolicy.MaxPricedUsdPerCard;
    public const string SupersededByReceipt = "superseded-by-receipt";
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = DecisionGroundsPolicy.Json;
    private readonly object _gate = new();
    private readonly string? _directory;
    private readonly TimeProvider _time;
    private readonly ITokenPricing _pricing;
    private readonly StudioDecisionStore? _decisions;
    private readonly Dictionary<string, DecisionShadowInputV1> _inputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobRecord> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OrchestratorDecisionReceiptV1> _receipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DecisionOperatorIntentV1> _operatorIntents = new(StringComparer.Ordinal);

    public OrchestratorDecisionStore(IConfiguration configuration, TimeProvider time, ITokenPricing pricing,
        StudioDecisionStore? decisions = null)
        : this(string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : Path.Combine(configuration["TaskRepository"]!, ".orchestrator-decisions"), time, pricing, decisions) { }

    /// <param name="directory">Null keeps the records in memory, like the occurrence journal.</param>
    public OrchestratorDecisionStore(string? directory, TimeProvider time, ITokenPricing pricing,
        StudioDecisionStore? decisions = null)
    {
        _directory = directory;
        _time = time;
        _pricing = pricing;
        _decisions = decisions;
        if (directory is null) return;
        foreach (var input in Load<DecisionShadowInputV1>("inputs")) _inputs[input.Grounds.OccurrenceId] = input;
        foreach (var job in Load<JobRecord>("jobs")) _jobs[job.Dto.JobId] = job;
        foreach (var receipt in Load<OrchestratorDecisionReceiptV1>("receipts")) _receipts[receipt.OccurrenceId] = receipt;
        foreach (var intent in Load<DecisionOperatorIntentV1>("operator-intents")) _operatorIntents[intent.ReceiptId] = intent;
    }

    public DecisionShadowInputV1 FreezeInputs(DecisionShadowInputV1 input)
    {
        var occurrenceId = input.Grounds.OccurrenceId;
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrenceId);
        lock (_gate)
        {
            if (_inputs.TryGetValue(occurrenceId, out var existing)) return existing;
            Save("inputs", occurrenceId, input);
            _inputs.Add(occurrenceId, input);
        }
        StartRunVersions(input);
        return input;
    }

    /// <summary>
    /// AGT-4975: an engine decision call starts when its grounds freeze. Its version set holds
    /// the team, model route and platform known then; the receipt adds the call it made.
    /// </summary>
    private void StartRunVersions(DecisionShadowInputV1 input)
    {
        if (_decisions?.Capture is not { } capture) return;
        var route = input.Grounds.ModelRoute;
        var at = _time.GetUtcNow().UtcDateTime;
        try
        {
            _decisions.StartRun(StudioRunIds.Engine(input.Grounds.OccurrenceId), capture.Run(input.Grounds.Scope.ProjectId,
                null, route.Cli, route.Model, route.ThinkingLevel, at), at);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            AgentStudio.Shared.SilentCatch.Warn(ex, "Engine decision run versions could not be stored.");
        }
    }

    /// <summary>
    /// Freezes a card-free occurrence unless the host-day bucket of its cadence
    /// is exhausted. A replay returns the first frozen input.
    /// </summary>
    public HostDecisionFreezeResult FreezeHostInputs(DecisionShadowInputV1 input)
    {
        var occurrenceId = input.Grounds.OccurrenceId;
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrenceId);
        lock (_gate)
        {
            if (_inputs.TryGetValue(occurrenceId, out var existing)) return new(existing, null);
            var now = _time.GetUtcNow().UtcDateTime;
            var (maxInput, maxOutput) = MonolithTransitionAdapter.DecisionCostCapPolicyEnvelope(0, 0);
            var reason = HostDayReasonLocked(input.Grounds, now, maxInput, maxOutput,
                EstimatedEnvelopePrice(input.Grounds.ModelRoute.Model, maxInput, maxOutput, now), reserveWaiting: true);
            if (reason is not null) return new(null, reason);
            input = input with { AdmittedAt = now };
            Save("inputs", occurrenceId, input);
            _inputs.Add(occurrenceId, input);
        }
        StartRunVersions(input);
        return new(input, null);
    }

    public DecisionShadowInputV1? GetInputs(string occurrenceId)
    {
        lock (_gate) return _inputs.GetValueOrDefault(occurrenceId);
    }

    /// <summary>Occurrences whose frozen grounds still wait for a receipt, oldest first.</summary>
    public IReadOnlyList<string> PendingReceipts(int limit)
    {
        lock (_gate) return _inputs.Values.Where(input =>
                (input.Mode == DecisionReceiptPolicy.ShadowMode
                    || input.Mode == DecisionReceiptPolicy.ActiveMode && input.Grounds.Scope.Kind == "host")
                && !_receipts.ContainsKey(input.Grounds.OccurrenceId))
            .OrderBy(input => input.Grounds.Trigger.ObservedAt)
            .ThenBy(input => input.Grounds.OccurrenceId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100)).Select(input => input.Grounds.OccurrenceId).ToArray();
    }

    public OrchestratorDecisionJobDto CreateJob(OrchestratorDecisionJobRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Cli);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        if (request.Attempt is < 1 or > 2) throw new ArgumentException("A decision allows one primary and one alternate attempt.");
        lock (_gate)
        {
            var input = _inputs.GetValueOrDefault(request.OccurrenceId)?.Grounds
                ?? throw new KeyNotFoundException("No decision grounds were frozen for this occurrence.");
            // An occurrence without a card has null scope ids; the engine sends them as empty strings.
            if ((input.Scope.TaskId ?? string.Empty) != request.TaskId
                || (input.Scope.ProjectId ?? string.Empty) != request.ProjectId)
                throw new InvalidOperationException("decision-job-scope-mismatch");
            var existing = _jobs.Values.FirstOrDefault(job => job.Dto.OccurrenceId == request.OccurrenceId
                && job.Dto.Attempt == request.Attempt);
            if (existing is not null)
            {
                if (existing.GroundsDigest != request.GroundsDigest || existing.Dto.Model != request.Model
                    || existing.Dto.Cli != request.Cli || existing.Dto.ThinkingLevel != request.ThinkingLevel)
                    throw new InvalidOperationException("decision-job-idempotency-conflict");
                return WithClaimHistory(existing);
            }
            var route = input.ModelRoute;
            var configured = request.Attempt == 1
                ? (route.Cli, route.Model, route.ThinkingLevel)
                : (route.AlternateCli ?? route.Cli, route.AlternateModel, route.AlternateThinkingLevel);
            if (configured != (request.Cli, request.Model, request.ThinkingLevel))
                throw new InvalidOperationException("decision-job-route-mismatch");
            if (request.Attempt == 2 && !_jobs.Values.Any(job => job.Dto.OccurrenceId == request.OccurrenceId
                    && WithClaimHistory(job).MayUseConfiguredAlternate))
                throw new InvalidOperationException("decision-job-alternate-not-allowed");
            var now = _time.GetUtcNow().UtcDateTime;
            var (maxInput, maxOutput) = MonolithTransitionAdapter.DecisionCostCapPolicyEnvelope(request.MaxInputTokens, request.MaxOutputTokens);
            var capReason = JobBudgetReasonLocked(input, request.Model, maxInput, maxOutput, now, now);
            var record = new JobRecord
            {
                Dto = new($"odj_{Guid.NewGuid():N}", request.OccurrenceId, request.ProjectId, request.TaskId,
                    request.Attempt, capReason is null ? DecisionJobStatuses.Pending : DecisionJobStatuses.CapExhausted,
                    input.ModelRoute.Custody, request.Cli, request.Model, request.ThinkingLevel, now, null, null,
                    null, capReason),
                GroundsDigest = request.GroundsDigest,
                Prompt = request.Prompt,
                MaxInputTokens = maxInput,
                MaxOutputTokens = maxOutput,
            };
            Save("jobs", record.Dto.JobId, record);
            _jobs.Add(record.Dto.JobId, record);
            return record.Dto;
        }
    }

    public OrchestratorDecisionJobDto? GetJob(string jobId)
    {
        lock (_gate) return _jobs.TryGetValue(jobId, out var job) ? WithClaimHistory(job) : null;
    }

    private static OrchestratorDecisionJobDto WithClaimHistory(JobRecord job)
        => job.ReplacedClaims.Any(claim => claim.Admission?.Outcome == SelectionOutcome.Fallback)
            ? job.Dto with { EquivalentPreviouslyAdmitted = true }
            : job.Dto;

    public OrchestratorDecisionJobClaimResponse Claim(OrchestratorDecisionJobClaimRequest request,
        Func<OrchestratorDecisionJobDto, DecisionJobAdmission?> admit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RunnerId);
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var eligible = _jobs.Values
                .Where(job => job.Dto.Status == DecisionJobStatuses.Pending
                    || job.Dto.Status == DecisionJobStatuses.Claimed && job.ClaimExpiresAt <= now)
                .Where(job => !_receipts.ContainsKey(job.Dto.OccurrenceId))
                .OrderBy(job => job.Dto.CreatedAt).ThenBy(job => job.Dto.JobId, StringComparer.Ordinal);
            var demands = new HashSet<ConfiguredModelRouteDto>();
            foreach (var job in eligible)
            {
                if (!_inputs.TryGetValue(job.Dto.OccurrenceId, out var input)) continue;
                if (demands.Count < 16) demands.Add(new(job.Dto.Cli, job.Dto.Model));
                var admission = admit(job.Dto);
                if (admission is not { Outcome: SelectionOutcome.Primary or SelectionOutcome.Fallback,
                        Route.Model: { Length: > 0 } model }
                    || request.AccountFor(admission.Route.CliType)?.Generation is not { Length: > 0 } generation)
                    continue;
                var (maxInput, maxOutput) = Envelope(job);
                // Replace the open reservation for a pending job. An expired
                // claim may still have billed a call, so a reclaim adds one.
                var exclude = job.Dto.Status == DecisionJobStatuses.Pending ? job.Dto.JobId : null;
                if (JobBudgetReasonLocked(input.Grounds, model, maxInput, maxOutput, now, job.Dto.CreatedAt, exclude)
                    is not null)
                    continue;
                var token = Guid.NewGuid().ToString("N");
                var expiresAt = now + ClaimTtl;
                var claimed = job with
                {
                    ClaimToken = token,
                    ClaimExpiresAt = expiresAt,
                    Dto = job.Dto with { Status = DecisionJobStatuses.Claimed, ClaimedAt = now,
                        RunnerId = request.RunnerId, Admission = admission },
                    ReplacedClaims = job.ClaimToken is not null && job.Dto.RunnerId is not null
                        ? [.. job.ReplacedClaims, new() { ClaimToken = job.ClaimToken, RunnerId = job.Dto.RunnerId,
                            ClaimedAt = job.Dto.ClaimedAt, Admission = job.Dto.Admission }]
                        : job.ReplacedClaims,
                };
                SaveJob(claimed);
                return new(DecisionJobClaimStatuses.Claimed, new(job.Dto.JobId, token, job.Prompt,
                    admission.Route.CliType, model, admission.Route.ThinkingLevel, (int)ClaimTtl.TotalSeconds - 60,
                    expiresAt, maxInput, maxOutput, generation));
            }
            return new(DecisionJobClaimStatuses.Empty, ModelDemands: demands.Count > 0 ? demands.ToArray() : null);
        }
    }

    /// <summary>
    /// False for an unknown claim. A known claim settles once, even after
    /// replacement or receipt closure. Late usage is recorded separately.
    /// </summary>
    public bool Complete(OrchestratorDecisionJobCompletion completion)
    {
        lock (_gate)
        {
            var job = _jobs.GetValueOrDefault(completion.JobId);
            if (job is null)
                return false;
            if (job.ClaimToken != completion.ClaimToken || job.Dto.RunnerId != completion.RunnerId)
            {
                var replaced = job.ReplacedClaims.FirstOrDefault(claim => claim.ClaimToken == completion.ClaimToken
                    && claim.RunnerId == completion.RunnerId);
                if (replaced is null) return false;
                if (replaced.Result is not null) return true;
                var oldUsage = MonolithTransitionAdapter.CardRunLedgerPolicyDeduplicate(completion.Usage);
                var oldRoute = replaced.Admission?.Route ?? ConfiguredRoute(job.Dto);
                var oldModel = string.IsNullOrWhiteSpace(completion.Model) ? oldRoute.Model! : completion.Model.Trim();
                var oldResult = new OrchestratorDecisionJobResult(false, completion.ResponseText, oldRoute.CliType, oldModel,
                    oldRoute.ThinkingLevel, oldUsage.Tokens, Price(oldModel, oldUsage.Tokens, completion.EndedAt),
                    oldUsage.ProviderCallIds, oldUsage.ExcludedDuplicateFrames, completion.StartedAt,
                    completion.EndedAt, completion.RunnerId, "replaced-claim", completion.TransportFailure, completion.Cause);
                SaveJob(job with { ReplacedClaims = job.ReplacedClaims.Select(claim => claim == replaced
                    ? claim with { Result = oldResult } : claim).ToList() });
                return true;
            }
            var late = job.Dto.Result is null && (job.Dto.Error == SupersededByReceipt
                || job.Dto.Status == DecisionJobStatuses.Claimed && _receipts.ContainsKey(job.Dto.OccurrenceId));
            if (DecisionJobStatuses.IsTerminal(job.Dto.Status) && !late) return true;
            if (job.Dto.Status != DecisionJobStatuses.Claimed && !late) return false;
            var usage = MonolithTransitionAdapter.CardRunLedgerPolicyDeduplicate(completion.Usage);
            var route = job.Dto.Admission?.Route ?? ConfiguredRoute(job.Dto);
            var model = string.IsNullOrWhiteSpace(completion.Model) ? route.Model! : completion.Model.Trim();
            var (maxInput, maxOutput) = Envelope(job);
            var overrun = MonolithTransitionAdapter.DecisionCostCapPolicyMeasuredOverrunReason(usage.Tokens, maxInput, maxOutput);
            var success = completion.Success && !string.IsNullOrWhiteSpace(completion.ResponseText) && overrun is null;
            var error = success ? null : overrun ?? completion.Error ?? "empty-response";
            var settled = job.Dto with
            {
                Status = success && !late ? DecisionJobStatuses.Completed : DecisionJobStatuses.Failed,
                Error = late ? SupersededByReceipt : error,
                Result = new(success && !late, completion.ResponseText, route.CliType, model, route.ThinkingLevel,
                    usage.Tokens, Price(model, usage.Tokens, completion.EndedAt), usage.ProviderCallIds,
                    usage.ExcludedDuplicateFrames, completion.StartedAt, completion.EndedAt,
                    completion.RunnerId, error, completion.TransportFailure, completion.Cause),
            };
            SaveJob(job with { Dto = settled, LateAfterReceipt = late });
            return true;
        }
    }

    public (bool Accepted, IReadOnlyList<DecisionLateCallV1> NewLateCalls,
        DecisionJobAdmission? Admission, OrchestratorDecisionJobResult? Result) CompleteWithProjection(
        OrchestratorDecisionJobCompletion completion)
    {
        lock (_gate)
        {
            var occurrenceId = _jobs.GetValueOrDefault(completion.JobId)?.Dto.OccurrenceId;
            var hasReceipt = occurrenceId is not null && _receipts.ContainsKey(occurrenceId);
            var before = hasReceipt ? LateCallsLocked(occurrenceId!) : [];
            var accepted = Complete(completion);
            if (!accepted) return (false, [], null, null);
            var job = _jobs[completion.JobId];
            var replaced = job.ReplacedClaims.FirstOrDefault(claim => claim.ClaimToken == completion.ClaimToken
                && claim.RunnerId == completion.RunnerId);
            DecisionLateCallV1[] added = !hasReceipt ? [] : LateCallsLocked(occurrenceId!).Where(call => !before.Any(prior =>
                prior.JobId == call.JobId && prior.HostId == call.HostId
                && prior.EndedAt == call.EndedAt
                && prior.ProviderCallIds.SequenceEqual(call.ProviderCallIds))).ToArray();
            return replaced is null ? (true, added, job.Dto.Admission, job.Dto.Result)
                : (true, added, replaced.Admission, replaced.Result);
        }
    }

    /// <summary>Billed calls of an occurrence that completed after its receipt was stored.</summary>
    public IReadOnlyList<DecisionLateCallV1> LateCalls(string occurrenceId)
    {
        lock (_gate) return LateCallsLocked(occurrenceId);
    }

    private IReadOnlyList<DecisionLateCallV1> LateCallsLocked(string occurrenceId)
        => _jobs.Values.Where(job => job.Dto.OccurrenceId == occurrenceId)
            .SelectMany(job => BilledReplacedClaims(job)
                .Concat(job.LateAfterReceipt && job.Dto.Result is not null
                    ? [(job.Dto.JobId, job.Dto.Result)] : []))
            .OrderBy(item => item.Result.EndedAt).ThenBy(item => item.JobId, StringComparer.Ordinal)
            .Select(item => new DecisionLateCallV1(item.JobId, item.Result.HostId, item.Result.Model,
                item.Result.Tokens, item.Result.Price, item.Result.ProviderCallIds,
                item.Result.EndedAt, item.Result.Error))
            .ToArray();

    private IReadOnlyList<DecisionLateCallV1> OtherBilledCallsLocked(OrchestratorDecisionReceiptV1 receipt)
        => _jobs.Values.Where(job => job.Dto.OccurrenceId == receipt.OccurrenceId)
            .SelectMany(job => BilledReplacedClaims(job)
                .Concat((job.Dto.JobId != receipt.Call.JobId || job.LateAfterReceipt)
                    && job.Dto.Result is not null ? [(job.Dto.JobId, job.Dto.Result)] : []))
            .OrderBy(item => item.Result.EndedAt).ThenBy(item => item.JobId, StringComparer.Ordinal)
            .Select(item => new DecisionLateCallV1(item.JobId, item.Result.HostId, item.Result.Model,
                item.Result.Tokens, item.Result.Price, item.Result.ProviderCallIds,
                item.Result.EndedAt, item.Result.Error))
            .ToArray();

    private static IEnumerable<(string JobId, OrchestratorDecisionJobResult Result)> BilledReplacedClaims(JobRecord job)
        => job.ReplacedClaims.Where(claim => claim.Result is { Tokens.Total: > 0 })
            .Select(claim => (job.Dto.JobId, claim.Result!));

    public IReadOnlyList<DecisionLateCallV1> OtherBilledCalls(OrchestratorDecisionReceiptV1 receipt)
    {
        lock (_gate) return OtherBilledCallsLocked(receipt);
    }

    private OrchestratorDecisionReceiptSummary SummaryLocked(OrchestratorDecisionReceiptV1 receipt)
    {
        var other = OtherBilledCallsLocked(receipt);
        return Summary(receipt, other, LateCallsLocked(receipt.OccurrenceId).Count);
    }

    /// <summary>
    /// Stores the receipt once per occurrence after checking that it was built
    /// from the frozen input. A replayed or late duplicate returns the stored one.
    /// </summary>
    public OrchestratorDecisionReceiptV1 PutReceipt(OrchestratorDecisionReceiptV1 receipt)
    {
        lock (_gate)
        {
            if (_receipts.TryGetValue(receipt.OccurrenceId, out var stored)) return stored;
            var input = _inputs.GetValueOrDefault(receipt.OccurrenceId)?.Grounds
                ?? throw new KeyNotFoundException("No decision grounds were frozen for this occurrence.");
            var expected = MonolithTransitionAdapter.DecisionGroundsPolicyFreeze(input).ContentDigest;
            if (receipt.GroundsDigest != expected || receipt.Grounds.ContentDigest != expected
                || !MonolithTransitionAdapter.DecisionGroundsPolicyIsIntact(receipt.Grounds))
                throw new InvalidOperationException("decision-receipt-grounds-mismatch");
            if (receipt.ReceiptId != MonolithTransitionAdapter.DecisionReceiptPolicyReceiptId(receipt.OccurrenceId, expected)
                || receipt.EvidenceRef != MonolithTransitionAdapter.DecisionReceiptPolicyEvidenceRef(receipt.ReceiptId))
                throw new InvalidOperationException("decision-receipt-identity-mismatch");
            receipt = SaveReceipt(receipt);
            _receipts.Add(receipt.OccurrenceId, receipt);
            // A receipt written after an expired wait closes the occurrence; an
            // unclaimed or still running job must not spend a later call.
            foreach (var job in _jobs.Values.Where(job => job.Dto.OccurrenceId == receipt.OccurrenceId
                         && !DecisionJobStatuses.IsTerminal(job.Dto.Status)))
            {
                job.Dto = job.Dto with { Status = DecisionJobStatuses.Failed, Error = SupersededByReceipt };
                Save("jobs", job.Dto.JobId, job);
            }
            return receipt;
        }
    }

    internal string? OpenModelDecision(DecisionShadowInputV1 input) =>
        _decisions?.Open(StudioDecisionWriter.Source("orchestrator-receipt", input.Grounds.OccurrenceId),
            input.Grounds.Scope.ProjectId, $"Orchestrator decision for {input.Grounds.Trigger.Profile}",
            input.Grounds.Trigger.ObservedAt, input.Grounds.Scope.TaskId,
            options: input.Grounds.Alternatives.DistinctBy(option => option.Action)
                .Select(option => new StudioDecisionOption(option.Action, option.Action, option.Target)).ToArray());

    private OrchestratorDecisionReceiptV1 SaveReceipt(OrchestratorDecisionReceiptV1 receipt)
    {
        if (_decisions is null)
        {
            Save("receipts", receipt.ReceiptId, receipt);
            return receipt;
        }

        var facts = new StudioDecisionReceiptEvidence(receipt.GroundsDigest, receipt.Grounds.Facts, receipt.Call,
            OtherBilledCallsLocked(receipt));
        var choice = receipt.Chosen.FirstOrDefault()?.Action ?? receipt.DeterministicAction;
        var step = StudioDecisionWriter.Step("orchestrator-receipt", receipt.EndedAt, choice,
            receipt.Reasoning ?? receipt.DeterministicReason, receipt.Call.Model ?? "Orchestrator Engine",
            "engine", shadow: receipt.Mode == DecisionReceiptPolicy.ShadowMode) with { OrchestratorEvidence = facts };
        var sources = receipt.Grounds.Facts.Select(fact => StudioDecisionSource.Capture(
                fact.Source.Kind, fact.Id, fact, fact.Source.Digest, receipt.Scope.ProjectId, fact.Source.Ref))
            .Concat(receipt.Grounds.PriorDecisions.Select(prior =>
                StudioDecisionSource.Capture("decision", prior.ReceiptId, prior))).ToArray();
        var citations = receipt.Citations ?? receipt.Grounds.Facts.Where(fact => receipt.CitedFacts.Contains(fact.Id))
            .Select(fact => new DecisionCitationV1(fact.Id, DecisionCitationV1.Cited, fact.Value)).ToArray();
        var run = StudioRunIds.Engine(receipt.OccurrenceId);
        _decisions.AddRunVersions(run, StudioVersionIdentity.Union(
            receipt.PromptVersion is { Length: > 0 } prompt ? [StudioVersionIdentity.Prompt("orchestrator-decision", prompt)] : null,
            receipt.Call.Model is { Length: > 0 } model
                ? [StudioVersionIdentity.Model(receipt.Call.Provider, model, receipt.Call.ThinkingLevel)] : null));
        step = step with { Deciders = [step.Deciders[0].WithSources(sources, citations).WithRun(run) with
        { Model = receipt.Call.Model, ThinkingLevel = receipt.Call.ThinkingLevel }] };
        var options = receipt.Offered.DistinctBy(option => option.Action)
            .Select(option => new StudioDecisionOption(option.Action, option.Action, option.Target)).ToArray();
        _decisions.Create(StudioDecisionWriter.Source("orchestrator-receipt", receipt.OccurrenceId),
            receipt.Scope.ProjectId, $"Orchestrator decision for {receipt.Trigger.Profile}", options,
            new StudioDecisionPlaces { CardKeys = receipt.Scope.TaskId is { } card ? [card] : [] }, step,
            id =>
            {
                receipt = receipt with { DecisionId = id };
                Save("receipts", receipt.ReceiptId, receipt);
                return true;
            }, operation: "receipt");
        return receipt;
    }

    public (OrchestratorDecisionReceiptV1 Receipt, bool Created,
        IReadOnlyList<DecisionLateCallV1> OtherBilledCalls) PutReceiptWithProjection(
            OrchestratorDecisionReceiptV1 receipt)
    {
        lock (_gate)
        {
            var created = !_receipts.ContainsKey(receipt.OccurrenceId);
            var stored = PutReceipt(receipt);
            return (stored, created, OtherBilledCallsLocked(stored));
        }
    }

    public OrchestratorDecisionReceiptV1? GetReceipt(string receiptId)
    {
        lock (_gate) return _receipts.Values.FirstOrDefault(item => item.ReceiptId == receiptId);
    }

    public OrchestratorDecisionReceiptV1? ReceiptForOccurrence(string occurrenceId)
    {
        lock (_gate) return _receipts.GetValueOrDefault(occurrenceId);
    }

    /// <summary>
    /// AGT-4979: the prompt and route of the job the receipt's call ran, for a comparison run that
    /// replays it. Only a job with the receipt's grounds digest counts, so the stored input is the one
    /// the receipt decided on.
    /// </summary>
    internal (string Prompt, string Cli, string Model, string? ThinkingLevel)? CallPrompt(OrchestratorDecisionReceiptV1 receipt)
    {
        lock (_gate)
        {
            var jobs = _jobs.Values.Where(job => job.Dto.OccurrenceId == receipt.OccurrenceId
                && job.GroundsDigest == receipt.GroundsDigest && job.Prompt.Length > 0).ToArray();
            var job = receipt.Call.JobId is { } id ? jobs.FirstOrDefault(job => job.Dto.JobId == id)
                : jobs.OrderByDescending(job => job.Dto.Attempt).FirstOrDefault();
            return job is null ? null : (job.Prompt, job.Dto.Cli, job.Dto.Model, job.Dto.ThinkingLevel);
        }
    }

    public DecisionOperatorIntentV1? GetOperatorIntent(string receiptId)
    {
        lock (_gate) return _operatorIntents.GetValueOrDefault(receiptId);
    }

    public DecisionOperatorIntentV1 PutOperatorIntent(string receiptId, DecisionOperatorIntentRequest request,
        string actor = "Human Operator", int defaultRunLimitSeconds = CodingEmergencyLimit.DefaultSeconds)
    {
        lock (_gate)
        {
            var receipt = _receipts.Values.FirstOrDefault(item => item.ReceiptId == receiptId)
                ?? throw new KeyNotFoundException("Decision receipt was not found.");
            if (receipt.Scope.TaskId is not { } taskId
                || !receipt.Chosen.Any(choice => choice.Action == DecisionActionKinds.Ask
                    && !choice.Outcome.StartsWith("rejected:", StringComparison.Ordinal)))
                throw new InvalidOperationException("Only a card ask accepts an operator response.");
            if (_receipts.Values.Where(item => item.Scope.TaskId == taskId
                    && item.Scope.ProjectId == receipt.Scope.ProjectId)
                .OrderByDescending(item => item.EndedAt).ThenByDescending(item => item.ReceiptId, StringComparer.Ordinal)
                .First().ReceiptId != receiptId)
                throw new InvalidOperationException("A newer decision supersedes this ask.");
            if (request.Action is not ("raise" or "cut" or "stop"))
                throw new ArgumentException("Operator action must be raise, cut or stop.");
            if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
                throw new ArgumentException("An operator reason of at most 500 characters is required.");
            if (request.RequestedEmergencyHours is < 1 or > 168)
                throw new ArgumentException("A chosen limit in hours must be between 1 and 168.");
            var minutes = request.RequestedEmergencyMinutes
                ?? (request.RequestedEmergencyHours is { } hours ? hours * 60 : null);
            if (request.Action == "stop" ? minutes is not null
                : minutes is null || minutes < 1
                    || minutes > CodingEmergencyLimit.MaximumSeconds / 60)
                throw new ArgumentException("Raise and cut need a chosen limit of 1 to 10080 minutes; stop has no limit.");
            if (request.RequestedEmergencyHours is not null && request.RequestedEmergencyMinutes is not null)
                throw new ArgumentException("Provide the limit in hours or minutes, not both.");
            if (_operatorIntents.TryGetValue(receiptId, out var existing)) return existing;
            if (request.Action is "raise" or "cut")
            {
                var current = AppliedRunLimitSeconds(taskId, receipt.Scope.ProjectId) ?? defaultRunLimitSeconds;
                var chosen = minutes!.Value * 60;
                if (request.Action == "raise" ? chosen <= current : chosen >= current)
                    throw new InvalidOperationException("Chosen run limit must move in the selected direction.");
            }
            var choice = request.Action switch
            {
                "raise" => new DecisionChoiceV1(DecisionActionKinds.Adapt,
                    $"raise-emergency-limit:{minutes}m", "recorded, not applied"),
                "cut" => new DecisionChoiceV1(DecisionActionKinds.Adapt,
                    $"cut-emergency-limit:{minutes}m", "recorded, not applied"),
                _ => new DecisionChoiceV1(DecisionActionKinds.Halt, "stop", "recorded, not applied"),
            };
            var intent = new DecisionOperatorIntentV1(receiptId, taskId, request.Action,
                request.Reason.Trim(), request.RequestedEmergencyHours, _time.GetUtcNow().UtcDateTime, choice)
            {
                Actor = actor,
                RequestedEmergencyMinutes = minutes,
            };
            var source = _inputs.GetValueOrDefault(receipt.OccurrenceId)
                ?? throw new InvalidOperationException("The ask has no frozen decision grounds.");
            var occurrenceId = $"operator-response:{receiptId}";
            var reference = new GroundsSourceRefV1("operator-intent",
                $"/api/orchestration/decision-receipts/{receiptId}/operator-intent");
            var grounds = source.Grounds with
            {
                OccurrenceId = occurrenceId,
                Trigger = new GroundsTriggerV1("operator-response", "OperatorResponse", intent.RecordedAt),
                Facts = [.. source.Grounds.Facts,
                    new GroundsFactV1("operator.intent", "authority", "Human Operator choice",
                        $"{choice.Action}({choice.Target})", null, reference, intent.RecordedAt,
                        "complete", "authoritative", true),
                    new GroundsFactV1("operator.reason", "authority", "Human Operator reason",
                        intent.Reason, null, reference, intent.RecordedAt, "complete", "authoritative")],
                Alternatives = [new GroundsAlternativeV1(choice.Action, choice.Target,
                    "reversible", "human-approved", true)],
                PriorDecisions = [.. source.Grounds.PriorDecisions,
                    new GroundsPriorDecisionV1(receipt.ReceiptId, receipt.OccurrenceId,
                        DecisionActionKinds.Ask, receipt.Prediction, "answered", receipt.EndedAt)],
            };
            FreezeInputs(new DecisionShadowInputV1(grounds, choice.Action, choice.Target,
                $"Human Operator chose {request.Action}: {intent.Reason}"));
            Save("operator-intents", receiptId, intent);
            _operatorIntents.Add(receiptId, intent);
            return intent;
        }
    }

    public int? AppliedRunLimitSeconds(string taskId, string? projectId = null)
    {
        lock (_gate) return _operatorIntents.Values
            .Where(item => item.TaskId == taskId && item.AppliedAt is not null
                && (item.Action is "raise" or "cut")
                && (projectId is null || _receipts.Values.Any(receipt => receipt.ReceiptId == item.ReceiptId
                    && receipt.Scope.ProjectId == projectId)))
            .OrderByDescending(item => item.AppliedAt).ThenByDescending(item => item.ReceiptId, StringComparer.Ordinal)
            .FirstOrDefault()?.RequestedEmergencyMinutes * 60;
    }

    public DecisionOperatorIntentV1 ApplyRunLimit(string receiptId, int defaultSeconds)
    {
        lock (_gate)
        {
            var intent = _operatorIntents.GetValueOrDefault(receiptId)
                ?? throw new KeyNotFoundException("Operator intent was not found.");
            if (intent.AppliedAt is not null) return intent;
            if (intent.Action is not ("raise" or "cut") || intent.RequestedEmergencyMinutes is not { } minutes)
                throw new InvalidOperationException("This intent has no run limit.");
            var projectId = _receipts.Values.First(item => item.ReceiptId == receiptId).Scope.ProjectId;
            var current = AppliedRunLimitSeconds(intent.TaskId, projectId) ?? defaultSeconds;
            var chosen = minutes * 60;
            if (intent.Action == "raise" ? chosen <= current : chosen >= current)
                throw new InvalidOperationException("Chosen run limit must move in the selected direction.");
            return SetOperatorOutcome(receiptId, $"applied:run-limit:{chosen}s");
        }
    }

    public DecisionOperatorIntentV1 SetOperatorOutcome(string receiptId, string outcome)
    {
        lock (_gate)
        {
            var intent = _operatorIntents.GetValueOrDefault(receiptId)
                ?? throw new KeyNotFoundException("Operator intent was not found.");
            if (intent.AppliedAt is not null) return intent;
            var applied = intent with { Outcome = outcome,
                TypedChoice = intent.TypedChoice is { } choice ? choice with { Outcome = outcome } : null,
                AppliedAt = outcome.StartsWith("applied:", StringComparison.Ordinal)
                    ? _time.GetUtcNow().UtcDateTime : null };
            Save("operator-intents", receiptId, applied);
            _operatorIntents[receiptId] = applied;
            return applied;
        }
    }

    public DecisionOperatorIntentV1? LatestOperatorIntentForTask(string taskId)
    {
        lock (_gate) return _operatorIntents.Values.Where(item => item.TaskId == taskId)
            .OrderByDescending(item => item.RecordedAt).FirstOrDefault();
    }

    public IReadOnlyList<OrchestratorDecisionReceiptV1> ReceiptsForTask(string taskId)
    {
        lock (_gate) return _receipts.Values.Where(item => item.Scope.TaskId == taskId)
            .OrderBy(item => item.EndedAt).ThenBy(item => item.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<OrchestratorDecisionReceiptSummary> ListReceipts(string? taskId, int limit,
        string? projectId = null, Func<string?, bool>? allowsProject = null, string? hostId = null,
        string? workspaceId = null)
    {
        lock (_gate) return _receipts.Values
            .Where(item => (taskId is null || item.Scope.TaskId == taskId)
                && (projectId is null || item.Scope.ProjectId == projectId)
                && (hostId is null || item.Scope.HostId == hostId)
                && (workspaceId is null || item.Scope.WorkspaceId == workspaceId)
                && (allowsProject is null || allowsProject(item.Scope.ProjectId)))
            .OrderByDescending(item => item.EndedAt).ThenBy(item => item.ReceiptId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(SummaryLocked).ToArray();
    }

    public OrchestratorDecisionReceiptSummary Summary(OrchestratorDecisionReceiptV1 receipt)
    {
        lock (_gate) return SummaryLocked(receipt);
    }

    /// <summary>Spend columns add late calls to the immutable receipt call; unknown prices stay explicit.</summary>
    public static OrchestratorDecisionReceiptSummary Summary(OrchestratorDecisionReceiptV1 receipt,
        IReadOnlyList<DecisionLateCallV1> lateCalls, int? lateCount = null)
    {
        var prices = lateCalls.Select(call => call.Price).Prepend(receipt.Call.Price)
            .Where(price => price.Status != DecisionPriceStatuses.NoUsage).ToArray();
        var priceStatus = prices.Length == 0 ? receipt.Call.Price.Status
            : prices.All(price => price.Status == DecisionPriceStatuses.Priced) ? DecisionPriceStatuses.Priced
            : prices.Any(price => price.Status == DecisionPriceStatuses.Priced) ? DecisionPriceStatuses.Partial
            : prices[0].Status;
        decimal? usd = prices.Any(price => price.Status == DecisionPriceStatuses.Priced)
            ? prices.Sum(price => price.Status == DecisionPriceStatuses.Priced ? price.EstimatedUsd ?? 0 : 0)
            : null;
        return new(receipt.ReceiptId, receipt.OccurrenceId, receipt.Scope.TaskId, receipt.Trigger.Profile,
            receipt.Mode, string.Join(", ", receipt.Chosen.Where(item => !item.Outcome.StartsWith("rejected:",
                StringComparison.Ordinal)).Select(item => $"{item.Action}({item.Target})")),
            receipt.DeterministicAction, receipt.MatchesDeterministic, receipt.Call.Status, receipt.Call.Model,
            receipt.Call.ThinkingLevel, receipt.Call.Custody,
            receipt.Call.Tokens.Total + lateCalls.Sum(call => call.Tokens.Total), priceStatus, usd,
            receipt.EvidenceRef, receipt.EndedAt, lateCount ?? lateCalls.Count, receipt.Scope.ProjectId,
            receipt.Trigger.Kind == "operator-response" ? "human-operator"
                : receipt.Scope.Kind == "card" ? "decision-step" : "ai-operator",
            receipt.Call.Tokens.UncachedInput + receipt.Call.Tokens.CachedInput + receipt.Call.Tokens.CacheWrite
                + lateCalls.Sum(call => call.Tokens.UncachedInput + call.Tokens.CachedInput + call.Tokens.CacheWrite),
            receipt.Call.Tokens.Output + lateCalls.Sum(call => call.Tokens.Output),
            prices.Count(price => price.Status != DecisionPriceStatuses.Priced)
                + (receipt.Call.Price.Status == DecisionPriceStatuses.NoUsage && receipt.Call.Tokens.Total > 0 ? 1 : 0)
                + lateCalls.Count(call => call.Price.Status == DecisionPriceStatuses.NoUsage && call.Tokens.Total > 0),
            receipt.Scope.HostId, receipt.Scope.WorkspaceId) { DecisionId = receipt.DecisionId };
    }

    public OrchestratorDecisionSpendSummary SpendSummary(string? taskId, string? projectId,
        Func<string?, bool>? allowsProject = null, string? hostId = null, string? workspaceId = null)
    {
        lock (_gate)
        {
            var rows = _receipts.Values.Where(item => (taskId is null || item.Scope.TaskId == taskId)
                    && (projectId is null || item.Scope.ProjectId == projectId)
                    && (hostId is null || item.Scope.HostId == hostId)
                    && (workspaceId is null || item.Scope.WorkspaceId == workspaceId)
                    && (allowsProject is null || allowsProject(item.Scope.ProjectId)))
                .Select(SummaryLocked).ToArray();
            return new(taskId is not null ? "card" : projectId is not null ? "project" : hostId is not null ? "host" : "workspace",
                taskId ?? projectId ?? hostId ?? workspaceId, rows.Length, rows.Sum(row => row.InputTokens),
                rows.Sum(row => row.OutputTokens), rows.Sum(row => row.EstimatedUsd ?? 0),
                rows.Sum(row => row.UnknownPriceCalls));
        }
    }

    /// <summary>Newest receipts of a workspace that pass the caller's project filter.</summary>
    public IReadOnlyList<OrchestratorDecisionReceiptV1> RecentReceipts(string? workspaceId,
        Func<OrchestratorDecisionReceiptV1, bool> include, int limit = 100)
    {
        lock (_gate) return _receipts.Values.Where(item =>
                (workspaceId is null || item.Scope.WorkspaceId == workspaceId) && include(item))
            .OrderByDescending(item => item.EndedAt).Take(Math.Clamp(limit, 1, 100)).ToArray();
    }

    private string? JobBudgetReasonLocked(DecisionGroundsInputV1 input, string model, int maxInput, int maxOutput,
        DateTime pricedAt, DateTime bucketAt, string? excludedJobId = null)
    {
        var reason = MonolithTransitionAdapter.DecisionCostCapPolicyCallEnvelopeReason(maxInput, maxOutput);
        if (reason is not null) return reason;
        var estimatedUsd = EstimatedEnvelopePrice(model, maxInput, maxOutput, pricedAt);
        return MonolithTransitionAdapter.DecisionCostCapPolicyChargesCard(input.Scope)
            ? MonolithTransitionAdapter.DecisionCostCapPolicyCardReason(
                Spend(_jobs.Values.Where(job => job.Dto.TaskId == input.Scope.TaskId
                    && job.Dto.JobId != excludedJobId)), estimatedUsd)
            : HostDayReasonLocked(input, bucketAt, maxInput, maxOutput, estimatedUsd,
                reserveWaiting: false, excludedJobId);
    }

    /// <summary>With <paramref name="reserveWaiting"/>, a frozen host occurrence awaiting a job reserves the full envelope.</summary>
    private string? HostDayReasonLocked(DecisionGroundsInputV1 input, DateTime now, int maxInput, int maxOutput,
        decimal estimatedUsd, bool reserveWaiting, string? excludedJobId = null)
    {
        var day = MonolithTransitionAdapter.DecisionCostCapPolicyHostDayKey(input.Scope, now);
        var hostDay = _jobs.Values.Where(job => job.Dto.JobId != excludedJobId
            && _inputs.GetValueOrDefault(job.Dto.OccurrenceId)?.Grounds is { } grounds
            && !MonolithTransitionAdapter.DecisionCostCapPolicyChargesCard(grounds.Scope)
            && MonolithTransitionAdapter.DecisionCostCapPolicyHostDayKey(grounds.Scope, job.Dto.CreatedAt) == day).ToArray();
        bool Scheduled(GroundsTriggerV1 trigger) => MonolithTransitionAdapter.DecisionCostCapPolicyIsScheduled(trigger);
        // Waiting occurrences are keyed by the same clock as this request: the
        // plane's admission time. Records frozen before it was stored fall back
        // to the observation time.
        var waiting = reserveWaiting
            ? _inputs.Values.Where(item =>
                    !MonolithTransitionAdapter.DecisionCostCapPolicyChargesCard(item.Grounds.Scope)
                    && MonolithTransitionAdapter.DecisionCostCapPolicyHostDayKey(item.Grounds.Scope,
                        item.AdmittedAt ?? item.Grounds.Trigger.ObservedAt) == day
                    && !_receipts.ContainsKey(item.Grounds.OccurrenceId)
                    && _jobs.Values.All(job => job.Dto.OccurrenceId != item.Grounds.OccurrenceId))
                .Select(item => item.Grounds).ToArray()
            : [];
        DecisionSpendSnapshot Reserve(DecisionSpendSnapshot spend, int calls) => calls == 0 ? spend
            : new(spend.Calls + calls, spend.Tokens.Add(new(maxInput * (long)calls, 0, 0, maxOutput * (long)calls)),
                spend.PricedUsd + estimatedUsd * calls);
        return MonolithTransitionAdapter.DecisionCostCapPolicyHostDayReason(
            Reserve(Spend(hostDay.Where(job => Scheduled(_inputs[job.Dto.OccurrenceId].Grounds.Trigger))),
                waiting.Count(grounds => Scheduled(grounds.Trigger))),
            Reserve(Spend(hostDay.Where(job => !Scheduled(_inputs[job.Dto.OccurrenceId].Grounds.Trigger))),
                waiting.Count(grounds => !Scheduled(grounds.Trigger))),
            Scheduled(input.Trigger), maxInput, maxOutput, estimatedUsd);
    }

    /// <summary>
    /// Each issued claim reserves its envelope until its own completion arrives.
    /// A pending job that can still be claimed also reserves an envelope.
    /// </summary>
    private DecisionSpendSnapshot Spend(IEnumerable<JobRecord> jobs)
    {
        var calls = 0;
        var tokens = DecisionTokenUsageV1.Zero;
        var usd = 0m;
        foreach (var job in jobs)
        {
            if (job.Dto.ClaimedAt is not null || job.Dto.Status == DecisionJobStatuses.Claimed
                || (job.Dto.Status == DecisionJobStatuses.Pending && !_receipts.ContainsKey(job.Dto.OccurrenceId)))
                Charge(job, job.Dto.Result, job.Dto.Admission, job.Dto.ClaimedAt);
            foreach (var claim in job.ReplacedClaims)
                Charge(job, claim.Result, claim.Admission, claim.ClaimedAt);
        }
        return new(calls, tokens, usd);

        void Charge(JobRecord job, OrchestratorDecisionJobResult? result, DecisionJobAdmission? admission, DateTime? claimedAt)
        {
            calls++;
            if (result is not null)
            {
                tokens = tokens.Add(result.Tokens);
                if (result.Price.Status == DecisionPriceStatuses.Priced)
                    usd += result.Price.EstimatedUsd ?? 0;
                return;
            }
            var (input, output) = Envelope(job);
            tokens = tokens.Add(new(input, 0, 0, output));
            usd += EstimatedEnvelopePrice(admission?.Route.Model ?? job.Dto.Model,
                input, output, claimedAt ?? job.Dto.CreatedAt);
        }
    }

    private decimal EstimatedEnvelopePrice(string model, int input, int output, DateTime at)
    {
        var estimate = _pricing.Estimate(model, input, output, 0, 0, at);
        return estimate.ModelKnown ? estimate.Total : 0;
    }

    private static SelectionRoute ConfiguredRoute(OrchestratorDecisionJobDto job)
        => new(job.Cli, job.Model, job.ThinkingLevel);

    private void SaveJob(JobRecord job)
    {
        Save("jobs", job.Dto.JobId, job);
        _jobs[job.Dto.JobId] = job;
    }

    /// <summary>Records written before the envelope was stored use the per-call cap.</summary>
    private static (int Input, int Output) Envelope(JobRecord job)
        => MonolithTransitionAdapter.DecisionCostCapPolicyEnvelope(job.MaxInputTokens, job.MaxOutputTokens);

    private DecisionPriceV1 Price(string model, DecisionTokenUsageV1 tokens, DateTime at)
    {
        if (tokens.Total == 0) return new(DecisionPriceStatuses.NoUsage, null);
        var estimate = _pricing.Estimate(model, tokens.UncachedInput, tokens.Output, tokens.CachedInput,
            tokens.CacheWrite, at);
        return estimate.ModelKnown
            ? new(DecisionPriceStatuses.Priced, estimate.Total, estimate.PriceBasis is { } basis
                ? $"{basis.Source ?? "catalog"} valid from {basis.ValidFrom:yyyy-MM-dd}" : null)
            : new(estimate.Status == TokenEconomy.PriceStatus.NoPriceForDate
                ? DecisionPriceStatuses.NoPriceForDate : DecisionPriceStatuses.UnknownModel, null);
    }

    private IEnumerable<T> Load<T>(string kind)
    {
        var directory = Path.Combine(_directory!, kind);
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            yield return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json)
                ?? throw new InvalidDataException($"Orchestrator decision record is empty: {file}");
    }

    private void Save<T>(string kind, string id, T value)
    {
        if (_directory is null) return;
        var directory = Path.Combine(_directory, kind);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public sealed record HostDecisionFreezeResult(DecisionShadowInputV1? Input, string? CapReason);

    public sealed record JobRecord
    {
        public OrchestratorDecisionJobDto Dto { get; set; } = null!;
        public string GroundsDigest { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public string? ClaimToken { get; set; }
        public DateTime? ClaimExpiresAt { get; set; }
        public int MaxInputTokens { get; set; }
        public int MaxOutputTokens { get; set; }
        public bool LateAfterReceipt { get; set; }
        public List<ReplacedClaim> ReplacedClaims { get; set; } = [];
    }

    public sealed record ReplacedClaim
    {
        public string ClaimToken { get; set; } = string.Empty;
        public string RunnerId { get; set; } = string.Empty;
        public DateTime? ClaimedAt { get; init; }
        public DecisionJobAdmission? Admission { get; init; }
        public OrchestratorDecisionJobResult? Result { get; set; }
    }
}
