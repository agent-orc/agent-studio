using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentStudio.OrchestratorEngine;

public sealed class OrchestratorEngineService : BackgroundService
{
    private readonly EngineOptions _options;
    private readonly EngineTaskServerClient _client;
    private readonly IReadOnlyDictionary<OrchestrationStage, IOrchestrationStageHandler> _handlers;
    private readonly EngineAdmission _admission;
    private readonly ILogger<OrchestratorEngineService> _logger;
    private readonly string _instanceId =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public OrchestratorEngineService(
        EngineOptions options,
        EngineTaskServerClient client,
        IEnumerable<IOrchestrationStageHandler> handlers,
        ILogger<OrchestratorEngineService> logger,
        EngineAdmission? admission = null)
    {
        _options = options;
        _client = client;
        _handlers = handlers.ToDictionary(handler => handler.Stage);
        _logger = logger;
        _admission = admission ?? new EngineAdmission(options);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _client.EnsureCompatibleAsync(stoppingToken);
        _admission.Ready();
        _logger.LogInformation(
            "orchestrator-engine compatible with Task Server; client={ClientId} instance={InstanceId}",
            _options.ClientId,
            _instanceId);

        var loops = new List<Task>();
        Start(OrchestrationStage.ReviewDecision, _options.ReviewConcurrency);
        Start(OrchestrationStage.Council, _options.CouncilConcurrency);
        Start(OrchestrationStage.PostProcessing, _options.PostProcessingConcurrency);
        Start(OrchestrationStage.GateDispatch, _options.GateDispatchConcurrency);
        Start(OrchestrationStage.CompletionJudge, _options.CompletionJudgeConcurrency);
        Start(OrchestrationStage.OperatorSweep, 1);
        Start(OrchestrationStage.BatchPlan, _options.BatchPlanConcurrency);
        Start(OrchestrationStage.OperatorDecision, _options.OperatorDecisionConcurrency);
        Start(OrchestrationStage.ReviewInputDecision, _options.ReviewConcurrency);
        await Task.WhenAll(loops);
        return;

        void Start(OrchestrationStage stage, int concurrency)
        {
            for (var slot = 0; slot < concurrency; slot++)
                loops.Add(RunStageLoopAsync(stage, slot, stoppingToken));
        }
    }

    private async Task RunStageLoopAsync(
        OrchestrationStage stage,
        int slot,
        CancellationToken ct)
    {
        var handler = _handlers[stage];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var admission = _admission.TryEnter();
                if (admission is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), ct);
                    continue;
                }
                var claim = await _client.ClaimAsync(
                    new OrchestrationClaimRequest(
                        _options.ClientId,
                        _instanceId,
                        [stage],
                        _options.LeaseSeconds),
                    ct);
                if (claim.Status != "claimed" || claim.Run is null || claim.Lease is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), ct);
                    continue;
                }
                await ProcessClaimAsync(handler, claim.Run, claim.Lease, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (EngineProtocolException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "orchestration loop failed; stage={Stage} slot={Slot}",
                    stage,
                    slot);
                await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), ct);
            }
        }
    }

    private async Task ProcessClaimAsync(
        IOrchestrationStageHandler handler,
        OrchestrationRunDto run,
        OrchestrationLeaseDto lease,
        CancellationToken ct)
    {
        using var stageLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewStageLeaseAsync(run.RunId, lease, stageLifetime);
        try
        {
            var decision = await handler.ExecuteAsync(run, stageLifetime.Token);
            var request = new CompleteOrchestrationStageRequest(
                _options.ClientId,
                _instanceId,
                lease.LeaseId,
                lease.Fence,
                handler.Stage,
                decision.Action,
                decision.OutputJson,
                $"engine:{run.RunId}:{handler.Stage}:{lease.Fence}");
            var submitted = await CompleteWithRetryAsync(run.RunId, request, stageLifetime.Token);
            _logger.LogInformation(
                "orchestration decision submitted; run={RunId} stage={Stage} action={Action} status={Status}",
                run.RunId,
                handler.Stage,
                decision.Action,
                submitted.Status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "orchestration stage execution failed; run={RunId} stage={Stage}; releasing lease",
                run.RunId,
                handler.Stage);
            await ReleaseStageAsync(run.RunId, new ReleaseOrchestrationLeaseRequest(
                _options.ClientId, _instanceId, lease.LeaseId, lease.Fence, exception.GetType().Name),
                stageLifetime.Token);
        }
        finally
        {
            stageLifetime.Cancel();
            try { await renewal; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<OrchestrationRunDto> CompleteWithRetryAsync(
        string runId, CompleteOrchestrationStageRequest request, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await _client.CompleteStageAsync(runId, request, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && IsUnconfirmedDelivery(exception))
            {
                _logger.LogWarning(exception, "orchestration completion unconfirmed; retrying run={RunId}", runId);
                await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), ct);
            }
        }
    }

    private async Task ReleaseStageAsync(string runId, ReleaseOrchestrationLeaseRequest request, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _client.ReleaseAsync(runId, request, ct);
                return;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && IsUnconfirmedDelivery(exception))
            {
                _logger.LogWarning(exception, "orchestration release unconfirmed; retrying run={RunId}", runId);
                await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), ct);
            }
            catch (EngineTaskServerException exception)
            {
                _logger.LogWarning(exception, "orchestration lease release refused; run={RunId}", runId);
                return;
            }
        }
    }

    private static bool IsUnconfirmedDelivery(Exception exception) => exception is
        HttpRequestException or OperationCanceledException
        or EngineTaskServerException { StatusCode: >= 500 or 408 or 429 or >= 200 and < 300 };

    private async Task RenewStageLeaseAsync(
        string runId, OrchestrationLeaseDto initial, CancellationTokenSource lifetime)
    {
        var expiry = initial.ExpiresAt;
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, _options.LeaseSeconds / 3)), lifetime.Token);
                var current = await _client.RenewAsync(runId, new OrchestrationLeaseRenewRequest(
                    _options.ClientId, _instanceId, initial.LeaseId, initial.Fence,
                    _options.LeaseSeconds), lifetime.Token);
                expiry = current.ExpiresAt;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "orchestration lease renewal failed; run={RunId}", runId);
                if (DateTime.UtcNow >= expiry)
                {
                    lifetime.Cancel();
                    return;
                }
            }
        }
    }
}
