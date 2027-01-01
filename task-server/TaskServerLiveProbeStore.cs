using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

/// <summary>
/// AGT-5031 (AGT-4893 D7): admission of real provider requests made by runner
/// live probes. A PROD installation admits every request without a record. A
/// DEV installation charges each admitted request against its daily spend cap
/// and holds one concurrency slot for the lease; both are durable, so a restart
/// neither resets the day's spend nor frees a slot early.
/// </summary>
public sealed partial class TaskServerStore
{
    public async Task<LiveProbeAdmissionDto> AdmitLiveProbeAsync(
        string runnerId, string instanceId, string provider, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(provider) || provider.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("Provider is invalid.");
        provider = provider.ToLowerInvariant();
        // PROD keeps its existing behaviour: no record, no extra write.
        if (!_options.IsDevInstallation)
            return new(true, null, LiveProbeAdmissionProtocol.Uncapped);
        var cap = _options.DevLiveProbeCap;
        if (cap.Problem() is { } problem)
            throw new InvalidOperationException($"TaskServer:DevLiveProbeCap is incomplete: {problem}");
        var cost = ToMicroUsd(cap.EstimatedProbeCostUsd);
        var limit = ToMicroUsd(cap.DailySpendCapUsd);
        LiveProbeAdmissionDto? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await ReadCapabilityRunnerAsync(connection, transaction, runnerId, instanceId, ct);
            var now = UtcNow;
            var dayStart = now.Date;
            await ExecuteAsync(connection, """
                DELETE FROM live_probe_admissions WHERE admitted_at < $horizon;
                """, ct, transaction, ("$horizon", Iso(dayStart.AddDays(-2))));
            var active = Convert.ToInt32(await ScalarAsync(connection, """
                SELECT COUNT(*) FROM live_probe_admissions
                 WHERE meter_label = $meter AND active_until > $now;
                """, ct, transaction, ("$meter", cap.MeterLabel), ("$now", Iso(now))));
            if (active >= cap.MaxConcurrentProbes)
            {
                var free = Convert.ToString(await ScalarAsync(connection, """
                    SELECT MIN(active_until) FROM live_probe_admissions
                     WHERE meter_label = $meter AND active_until > $now;
                    """, ct, transaction, ("$meter", cap.MeterLabel), ("$now", Iso(now))));
                result = new(false, string.IsNullOrEmpty(free) ? now.AddSeconds(cap.LeaseSeconds) : Parse(free),
                    LiveProbeAdmissionProtocol.ConcurrencyCap, cap.MeterLabel);
                return;
            }
            var spent = Convert.ToInt64(await ScalarAsync(connection, """
                SELECT COALESCE(SUM(cost_micro_usd), 0) FROM live_probe_admissions
                 WHERE meter_label = $meter AND admitted_at >= $day;
                """, ct, transaction, ("$meter", cap.MeterLabel), ("$day", Iso(dayStart))));
            if (spent + cost > limit)
            {
                result = new(false, dayStart.AddDays(1), LiveProbeAdmissionProtocol.SpendCap, cap.MeterLabel);
                return;
            }
            await ExecuteAsync(connection, """
                INSERT INTO live_probe_admissions(meter_label, provider, runner_id, instance_id,
                    admitted_at, active_until, cost_micro_usd)
                VALUES($meter, $provider, $runner, $instance, $now, $until, $cost);
                """, ct, transaction, ("$meter", cap.MeterLabel), ("$provider", provider),
                ("$runner", runnerId), ("$instance", instanceId), ("$now", Iso(now)),
                ("$until", Iso(now.AddSeconds(cap.LeaseSeconds))), ("$cost", cost));
            result = new(true, null, LiveProbeAdmissionProtocol.Admitted, cap.MeterLabel);
        }, ct);
        return result!;
    }

    private static long ToMicroUsd(decimal usd) => (long)decimal.Round(usd * 1_000_000m, MidpointRounding.AwayFromZero);
}
