namespace AgentStudio.Diagnostics;

public sealed class ApiLatencyOptions
{
    internal static readonly RouteDefinition BoardRead = new("GET", "/api/tasks/grouped");
    internal static readonly RouteDefinition CardMove = new("POST", "/api/tasks/{jobId}/move");

    public double BoardReadThresholdMs { get; set; } = 2000;
    public int BoardReadMinimumCount { get; set; } = 10;
    public double CardMoveThresholdMs { get; set; } = 5000;
    public int CardMoveMinimumCount { get; set; } = 3;

    internal static ApiLatencyOptions FromConfiguration(IConfiguration configuration)
    {
        var options = configuration.GetSection("ApiLatency").Get<ApiLatencyOptions>() ?? new();
        if (!double.IsFinite(options.BoardReadThresholdMs) || options.BoardReadThresholdMs <= 0
            || !double.IsFinite(options.CardMoveThresholdMs) || options.CardMoveThresholdMs <= 0
            || options.BoardReadMinimumCount <= 0 || options.CardMoveMinimumCount <= 0)
            throw new InvalidOperationException("ApiLatency thresholds and minimum counts must be positive and finite.");
        return options;
    }
}
