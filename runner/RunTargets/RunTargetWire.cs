namespace AgentRunner.RunTargets;

/// <summary>Answer to an AGT-3176 deploy job, posted to its existing report route.</summary>
public sealed record RunTargetJobReport(string Project, string JobId, string LeaseToken, bool Healthy, string Evidence,
    IReadOnlyList<string>? DeployedHostnames = null);

public static class RunTargetEvidence
{
    public const string HealthOk = "health-ok";
    public const string HealthFailed = "health-http-failed";
    public const string StepFailed = "deploy-step-failed";
}
