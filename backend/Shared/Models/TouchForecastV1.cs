namespace AgentStudio.Shared;

public sealed record ForecastAccuracy(double? Precision, double? Recall);

public sealed record TouchDelivery(string ResultSha, string MergeBase, DateTimeOffset RecordedAt,
    IReadOnlyList<string> RealFiles, IReadOnlyList<string> Modules,
    ForecastAccuracy FileAccuracy, ForecastAccuracy ModuleAccuracy)
{
    public TouchForecastV1? Forecast { get; init; }
}

public sealed record TouchForecastV1(IReadOnlyList<string> CitedFiles, IReadOnlyList<string> ForecastFiles,
    IReadOnlyList<string> Modules, IReadOnlyList<string> HubFiles, string Confidence, string IndexRevision)
{
    public int Version { get; init; } = 1;
    public string RepositoryStatus { get; init; } = "available";
    public string IntegrationTip { get; init; } = "";
    public string PromptRevision { get; init; } = "";
    public DateTimeOffset ComputedAt { get; init; }
    public DateTime ReadyEntryAt { get; init; }
    public IReadOnlyList<TouchDelivery> Deliveries { get; init; } = [];
}
