namespace AgentStudio.Shared;

public sealed record TaskTestRunEvidence
{
    public string? RunId { get; init; }
    public string? RunCommit { get; init; }
    public string? RunState { get; init; }
    public string? RunResult { get; init; }
    public string MatchQuality { get; init; } = "none";
    public string Direction { get; init; } = "none";
    public int? Distance { get; init; }
    public bool DiffContained { get; init; }
    public string EvidenceState { get; init; } = "unassigned";
    public bool AwaitingEvidence { get; init; }
    public string Summary { get; init; } = "No test evidence assigned";
    public IReadOnlyList<TaskTestEvidenceSource> Sources { get; init; } = [];
}

public sealed record TaskTestEvidenceSource
{
    public string Kind { get; init; } = "";
    public string Id { get; init; } = "";
    public string Commit { get; init; } = "";
    public string Result { get; init; } = "";
    public DateTime? ObservedAt { get; init; }
    public string Summary { get; init; } = "";
    public string Reason { get; init; } = "";
    public string ReportRef { get; init; } = "";

    /// <summary>
    /// Task-folder file holding the command output the reason cites, for a
    /// review build-tests verdict that found the integration branch red
    /// (AGT-3812); null otherwise.
    /// </summary>
    public string? OutputRef { get; init; }
    internal IReadOnlyList<string>? GuardFailures { get; init; }
}
