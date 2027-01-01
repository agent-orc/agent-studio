using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Cli;

/// <summary>
/// Ticks the distribution round service every minute (AGT-5246). A tick refreshes the outlook
/// signals, finishes interrupted rounds and runs a round every 15 minutes or when a signal is raised.
/// </summary>
internal sealed class DistributionRoundHostedService(DistributionRoundService rounds, TimeProvider clock,
    ILogger<DistributionRoundHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try { rounds.Tick(); }
            catch (Exception ex) { logger.LogError(ex, "Quota distribution round failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>
/// Publishes <c>quota.reset-headroom</c> and <c>quota.near-limit</c> (AGT-5246) from the outlook state
/// changes the round service observed, at most one per provider window and hour.
/// </summary>
internal sealed class QuotaDistributionSignalSource(DistributionRoundService rounds) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.QuotaResetHeadroom, OperatorDecisionTypes.QuotaNearLimit];

    public IReadOnlyList<OperatorDecisionFact>? Collect(DateTime nowUtc) => rounds.Signals?.Select(Fact).ToArray();

    internal static OperatorDecisionFact Fact(DistributionWindowSignal signal) => new(signal.Type, signal.Key, null, null,
        signal.Type == QuotaDistributionRoundPolicy.ResetHeadroom
            ? $"The {signal.CliType} {signal.WindowLabel} window resets at {signal.ResetAt:yyyy-MM-dd HH:mm}Z with points left; "
                + "a distribution round may use them before the reset."
            : $"The {signal.CliType} {signal.WindowLabel} window is {signal.State} before its reset at {signal.ResetAt:yyyy-MM-dd HH:mm}Z; "
                + "a distribution round may spare it.",
        signal.EmittedAt, [new OperatorEvidenceLink("Quota outlook", "/api/cli/quota/outlook")],
        Title: signal.Type == QuotaDistributionRoundPolicy.ResetHeadroom ? "Quota window resets with points left" : "Quota window near its limit");
}
