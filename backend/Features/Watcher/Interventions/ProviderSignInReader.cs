using AgentStudio.Cli;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Watcher;

/// <summary>
/// AGT-5480: joins the sign-in reports of every runner role on one machine and
/// counts the work that waits for a provider. It reads; the shared policy decides.
/// </summary>
public sealed class ProviderSignInReader(V1ReviewExecutorRegistry registry, TaskScannerService tasks,
    AttemptAuthorityService attempts, IConfiguration configuration) : IProviderSignIns
{
    public IReadOnlyList<ProviderSignInHost> Read(DateTime nowUtc)
    {
        // A role that stopped reporting says nothing; the machine's other role may still tell.
        var silentAfter = TimeSpan.FromMinutes(
            WatcherOptions.FromConfiguration(configuration).OperationalThresholds.HostHeartbeatMinutes);
        return registry.ListProviderSignIns().Where(report => nowUtc - report.LastSeenAt <= silentAfter)
            .GroupBy(report => (report.HostId, report.Provider))
            .Select(host =>
            {
                var (state, since) = MonolithTransitionAdapter.HostSignIn(host.Select(report => report.Run).ToArray(), nowUtc);
                var names = host.OrderBy(report => report.ReviewRole).Select(report => report.RunnerName).ToArray();
                return new ProviderSignInHost(host.Key.HostId,
                    string.IsNullOrWhiteSpace(names[0]) ? host.Key.HostId : names[0], host.Key.Provider, state, since,
                    host.Any(report => report.Run.State != ProviderSignInState.Unknown && report.Run.FreshUntilUtc > nowUtc),
                    names);
            }).ToArray();
    }

    public int WaitingCards(string provider)
        => tasks.ScanAllJobs().Where(card => !card.Fixture && card.State == TaskStates.Ready
                && StudioCliTypes.Normalize(card.CliType) == provider).Select(card => card.Id)
            .Concat(attempts.ListPendingReviewAttempts().Where(attempt => attempt.PlanReaderHold is null
                && OperationalStallProbe.NeedsProvider(attempt, provider)).Select(attempt => attempt.TaskKey))
            .Distinct(StringComparer.Ordinal).Count();
}
