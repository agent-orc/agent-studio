using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class AuthorCheckRoutingPolicy
{
    public static bool RecentEvidence(DateTime? observedAt, DateTime now)
        => observedAt > now.AddDays(-7) && observedAt <= now;

    public static string? LoadBand(double? load1, int cores)
        => load1 is not >= 0 || !double.IsFinite(load1.Value) || cores <= 0 ? null
            : load1 < cores / 2.0 ? "low" : load1 < cores ? "medium" : "high";

    public static bool EligiblePlan(AuthorCheckPlan plan, string solution)
    {
        if (plan.Name == "build")
            return plan.Steps.Any(step => step.Id.StartsWith("build-", StringComparison.Ordinal)
                && step.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["dotnet", "build", var target, ..]
                && target == solution);
        if (plan.Name != "test" || plan.TestClass is not null) return false;
        var tests = plan.Steps.Where(step => step.Id.StartsWith("test-", StringComparison.Ordinal)).ToArray();
        return tests.Length > 1 || tests.Any(step =>
            step.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["dotnet", "test", var target, ..]
            && target == solution);
    }

    public static bool ValidCacheBand(string? band) => band is "cold" or "warm";

    public static string TimingDecision(IReadOnlyList<AuthorCheckTimingPair> evidence, DateTime now, string plan,
        string profile, string sourceBand, string destinationBand, string cacheBand)
    {
        var pairs = evidence.Where(pair => RecentEvidence(pair.ObservedAt, now)
            && pair.PlanDigest == plan && pair.ProfileDigest == profile && pair.SourceLoadBand == sourceBand
            && pair.DestinationLoadBand == destinationBand && pair.CacheBand == cacheBand
            && AuthorCheckProtocol.IsHex(pair.Tree, 40)
            && pair.LocalMs > 0 && pair.RemoteMs > 0
            && double.IsFinite(pair.LocalCpuSeconds) && pair.LocalCpuSeconds > 0
            && double.IsFinite(pair.RemoteCpuSeconds) && pair.RemoteCpuSeconds > 0)
            .Distinct().Take(100).ToArray();
        if (pairs.Length < 10) return "insufficient-timing";
        var local = pairs.Select(pair => pair.LocalMs).Order().ToArray();
        var remote = pairs.Select(pair => pair.RemoteMs).Order().ToArray();
        var middle = local.Length / 2;
        var localP50 = local.Length % 2 == 0 ? local[middle - 1] / 2.0 + local[middle] / 2.0 : local[middle];
        var remoteP90 = remote[(int)Math.Ceiling(remote.Length * 0.9) - 1];
        return localP50 >= 120_000 && localP50 - remoteP90 >= 30_000 ? "remote" : "insufficient-benefit";
    }
}
