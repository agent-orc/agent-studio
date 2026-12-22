using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Dispatch;

public sealed class ProviderFitRegistry
{
    public ProviderFitTable Table { get; }

    public ProviderFitRegistry(ILogger<ProviderFitRegistry> logger)
    {
        using var stream = typeof(ProviderFitRegistry).Assembly.GetManifestResourceStream("Policies.provider-fit.v1.json");
        Table = Load(stream, logger);
    }

    /// <summary>The fit of one card from its predicted scope, cited paths and touch forecast.</summary>
    public ProviderFitResult Classify(TaskInfo card, DispatchStore store) =>
        MonolithTransitionAdapter.ProviderFit(Table, card.Key ?? card.TaskKey,
            TaskScopePrediction.Predict(card).PredictedScope.Concat(card.CitedPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            TouchForecast.ForDecision(store.Read(card.ProjectName, card.TaskKey)), card.Mode, card.Title);

    internal static ProviderFitTable Load(Stream? stream, ILogger logger)
    {
        try
        {
            var table = stream is null ? null : JsonSerializer.Deserialize<ProviderFitTable>(stream,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var accepted = MonolithTransitionAdapter.ProviderFitTableOrFallback(table, out var error);
            if (error is not null) logger.LogError("provider-fit-table-invalid: {Reason}", error);
            return accepted;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogError(ex, "provider-fit-table-invalid");
        }
        return MonolithTransitionAdapter.ProviderFitTableOrFallback(null, out _);
    }
}
