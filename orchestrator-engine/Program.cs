using AgentStudio.OrchestratorEngine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (args is ["--version"])
{
    Console.WriteLine(EngineVersion.Display);
    return 0;
}

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("""
        orchestrator-engine - API-only flow execution service

        Configuration is read from engine.env through the process environment:
          SERVER_URL
          DECISION_PLANE_URL / DECISION_PLANE_CLIENT_CREDENTIAL_FILE
          CLIENT_ID
          CLIENT_CREDENTIAL
          ENGINE_ALLOW_INSECURE_HTTP
          REVIEW_CONCURRENCY
          COUNCIL_CONCURRENCY
          POST_PROCESSING_CONCURRENCY
          GATE_DISPATCH_CONCURRENCY
          COMPLETION_JUDGE_CONCURRENCY
          BATCH_PLAN_CONCURRENCY
          ADVISOR_ANTHROPIC_CREDENTIAL / ADVISOR_ANTHROPIC_CREDENTIAL_FILE
          ADVISOR_OPENAI_CREDENTIAL / ADVISOR_OPENAI_CREDENTIAL_FILE
          OPERATOR_DECISION_CONCURRENCY
          POLL_SECONDS
          LEASE_SECONDS
          HEALTH_PORT
          ENGINE_CONTROL_DIRECTORY
          SHADOW_DECISION_CONCURRENCY
          SHADOW_DECISION_TIMEOUT_SECONDS

        --health-check   Connect to the loopback health port and exit
                          (0 live, 4 unreachable). No Task Server call.
        """);
    return 0;
}

if (args is ["--health-check"])
{
    var port = EngineHealthProbe.ResolvePort(Environment.GetEnvironmentVariable);
    var healthy = await EngineHealthProbe.IsReachableAsync(port, TimeSpan.FromSeconds(3));
    if (!healthy)
        Console.Error.WriteLine($"orchestrator-engine health port unreachable: 127.0.0.1:{port}");
    return healthy ? 0 : 4;
}

try
{
    var options = EngineOptions.FromEnvironment();
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton<EngineTaskServerClient>();
    builder.Services.AddSingleton<EngineAdmission>();
    builder.Services.AddSingleton<IDecisionReceiptPlane>(services =>
        services.GetRequiredService<EngineTaskServerClient>());
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<ShadowDecisionStep>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, ReviewDecisionOrchestratorLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, CouncilLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, PostProcessingLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, GateDispatchLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, CompletionJudgeLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, OperatorSweepLoop>();
    builder.Services.AddSingleton<EngineModelInvocationPublisher>();
    builder.Services.AddHostedService(services => services.GetRequiredService<EngineModelInvocationPublisher>());
    builder.Services.AddSingleton<IBatchAdvisorModel, AnthropicBatchAdvisorModel>();
    builder.Services.AddSingleton<IBatchAdvisorModel, OpenAiBatchAdvisorModel>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, BatchPlanLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, AiOperatorDecisionLoop>();
    builder.Services.AddSingleton<IOrchestrationStageHandler, ReviewInputDecisionLoop>();
    builder.Services.AddHostedService<OrchestratorEngineService>();
    builder.Services.AddHostedService<EngineHealthServer>();
    builder.Services.AddHostedService<ShadowDecisionService>();
    await builder.Build().RunAsync();
    return 0;
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"orchestrator-engine configuration error: {exception.Message}");
    return 2;
}
catch (EngineProtocolException exception)
{
    Console.Error.WriteLine($"orchestrator-engine protocol handshake failed: {exception.Message}");
    return 4;
}
