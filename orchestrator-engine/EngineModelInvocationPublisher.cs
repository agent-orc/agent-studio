using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentStudio.OrchestratorEngine;

public sealed class EngineModelInvocationPublisher(EngineOptions options, EngineTaskServerClient client,
    ILogger<EngineModelInvocationPublisher> logger) : BackgroundService
{
    private readonly ModelInvocationOutbox? outbox = options.ModelCallStateDirectory is { } directory
        ? new(directory, $"engine:{options.ClientId}", message => logger.LogWarning("{ModelCallDiagnostic}", message))
        : null;

    internal ModelInvocationCapture? Capture(OrchestrationRunDto run, string cli, string model, string? decisionId)
    {
        if (outbox is null) return null;
        var id = Guid.NewGuid().ToString("N");
        // Batch scope is project-wide. The orchestration subject ID is a synthetic
        // batch subject, and the engine does not have a workspace prompt key.
        var context = new ModelInvocationContext("decision-job", null, run.ProjectId, null, run.RunId,
            ManifestId: "batch-plan-advisor", Mode: "live", DecisionId: decisionId,
            Decider: decisionId is null ? null : "orchestrator-engine");
        return new(cli, (usage, ready) => outbox.Save(id, usage, ready, item =>
            new ModelInvocationDelivery(id, options.ClientId, Environment.MachineName, cli, model, "low",
                null, context, item)));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (outbox is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try { await outbox.FlushAsync<ModelInvocationDelivery>(client.PublishModelInvocationAsync, stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is
                (IOException or UnauthorizedAccessException or SqliteException or HttpRequestException or
                 OperationCanceledException or System.Text.Json.JsonException or EngineTaskServerException))
            {
                logger.LogWarning("Engine model-call delivery will retry ({Fault}).", ex.GetType().Name);
            }
        } while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
