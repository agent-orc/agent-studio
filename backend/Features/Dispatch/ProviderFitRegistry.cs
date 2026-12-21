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
