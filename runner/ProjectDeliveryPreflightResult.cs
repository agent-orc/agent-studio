namespace AgentRunner;

public sealed record ProjectDeliveryPreflightResult(
    bool Succeeded,
    string FetchUrl,
    string PushUrl,
    string Detail)
{
    public RunnerGitOperation? TimedOutOperation { get; init; }
}
