namespace AgentStudio.TaskServer.Contracts;

public static class RunnerEnrollmentRequestProtocol
{
    public const string StartPath = "/api/auth/runner-enrollment-request";
    public const string StatusPath = StartPath + "/status";
    public const string RedeemPath = StartPath + "/redeem";

    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
    public const string Used = "used";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public static bool IsHostPath(string path)
        => path.Equals(StartPath, StringComparison.OrdinalIgnoreCase)
            || path.Equals(StatusPath, StringComparison.OrdinalIgnoreCase)
            || path.Equals(RedeemPath, StringComparison.OrdinalIgnoreCase);
}

public sealed record StartRunnerEnrollmentRequest(string Name, string Purpose, int Cores, long MemoryBytes,
    string OperatingSystem, IReadOnlyList<string>? Projects, string ProofHash);

public sealed record StartedRunnerEnrollmentRequest(string Id, string ComparisonCode, DateTime ExpiresAt);
public sealed record ReadRunnerEnrollmentRequest(string Id);
public sealed record RunnerEnrollmentRequestStatus(string Status);
public sealed record RedeemRunnerEnrollmentRequest(string Id, string Proof);
