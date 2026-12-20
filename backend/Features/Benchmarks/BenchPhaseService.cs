using AgentStudio.Deploy;

namespace AgentStudio.Benchmarks;

internal sealed record BenchDeployment(string Id, string ReleaseId, string Commit, string Hostname, DateTimeOffset DeployedAt);
internal sealed record BenchGateResult(IReadOnlyList<BenchCheck> Checks, IReadOnlyList<BenchScreenshot> Screenshots);

internal interface IBenchPhaseEffects
{
    Task<bool> TriggerAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct);
    BenchDeployment? Observe(BenchRun run, BenchPhase phase);
    Task<BenchGateResult> GateAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct);
    Task<string?> PromoteAsync(BenchRun run, BenchPhase phase, CancellationToken ct);
    Task<IReadOnlyList<BenchCheck>> CheckStageAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit,
        string deploymentId, CancellationToken ct);
    IReadOnlyList<BenchTokens> Usage(BenchRun run, BenchPhase phase, DateTimeOffset now);
}

internal sealed class BenchPhaseService(BenchRunStore store, IBenchPhaseEffects effects, TimeProvider clock)
{
    internal async Task AdvanceAsync(BenchRun run, CancellationToken ct)
    {
        var phase = run.Phases!.FirstOrDefault(item => item.State != "passed");
        if (phase is null || phase.State == "failed") return;
        var now = clock.GetUtcNow();
        if (phase.State == "pending")
        {
            var started = run.Phases!.LastOrDefault(item => item.State == "passed")?.FinishedAt ?? run.StartedAt ?? now;
            phase = phase with { State = "running", StartedAt = started, RoundStartedAt = started };
            Save(run, phase);
            return;
        }
        if (phase.State == "retrying")
        {
            // Persist round intent before creating its deterministic follow-up card.
            Save(run, phase with { State = "running", Triggered = false, Rounds = phase.Rounds + 1, RoundStartedAt = phase.GateFinishedAt ?? now });
            return;
        }
        if (phase.State == "running" && !phase.Triggered)
        {
            if (await effects.TriggerAsync(run, phase, store.ReadKit(run.Id), ct))
            {
                now = clock.GetUtcNow();
                Save(run, phase with { Triggered = true, RoundStartedAt = now,
                    WaitSeconds = phase.WaitSeconds + Math.Max(0, (now - phase.RoundStartedAt!.Value).TotalSeconds) });
            }
            return;
        }
        if (phase.State == "running")
        {
            if (effects.Observe(run, phase) is not { } deployment) return;
            phase = phase with { State = "checking", Commit = deployment.Commit, Hostname = deployment.Hostname,
                DeployedAt = deployment.DeployedAt, DeploymentId = deployment.Id, ReleaseId = deployment.ReleaseId,
                WorkSeconds = phase.WorkSeconds + Math.Max(0, (now - phase.RoundStartedAt!.Value).TotalSeconds),
                GateStartedAt = now };
            Save(run, phase);
            return;
        }
        if (phase.State == "checking")
        {
            if (phase.CheckRetryAt > now) return;
            BenchGateResult gate;
            try
            {
                gate = await effects.GateAsync(run, phase, store.ReadKit(run.Id), ct);
            }
            catch (ReleaseCheckHostException error) when (!ct.IsCancellationRequested)
            {
                Save(run, BenchPhasePolicy.RetryCheckHost(phase, error.Message, clock.GetUtcNow()));
                return;
            }
            now = clock.GetUtcNow();
            phase = BenchPhasePolicy.CompleteGate(phase, gate.Checks, gate.Screenshots, effects.Usage(run, phase, now), now);
            Save(run, phase);
            return;
        }
        if (phase.State == "promoting" && !(phase.CheckRetryAt > now)
            && await effects.PromoteAsync(run, phase, ct) is { } deploymentId)
        {
            // The promotion receipt is durable. Until the checks are recorded, a restart
            // observes that receipt again and resumes the checks for the same release.
            IReadOnlyList<BenchCheck> checks;
            try
            {
                checks = await effects.CheckStageAsync(run, phase, store.ReadKit(run.Id), deploymentId, ct);
            }
            catch (ReleaseCheckHostException error) when (!ct.IsCancellationRequested)
            {
                Save(run, BenchPhasePolicy.RetryCheckHost(phase, error.Message, clock.GetUtcNow()));
                return;
            }
            ct.ThrowIfCancellationRequested();
            now = clock.GetUtcNow();
            Save(run, BenchPhasePolicy.CompletePromotion(phase, checks, effects.Usage(run, phase, now), now));
        }
    }

    internal void Fail(BenchRun run, string reason)
    {
        var phase = run.Phases!.FirstOrDefault(item => item.State is not ("passed" or "pending"));
        if (phase is null) return;
        store.TryWritePhase(run with { State = BenchRunStates.Failed, Failure = reason, EndedAt = clock.GetUtcNow(),
            Phases = run.Phases!.Select(item => item.Id == phase.Id
                ? item with { State = "failed", FinishedAt = clock.GetUtcNow(), Escalations = item.Escalations + 1 } : item).ToArray() });
    }

    private void Save(BenchRun run, BenchPhase phase)
    {
        var phases = run.Phases!.Select(item => item.Id == phase.Id ? phase : item).ToArray();
        var failed = phase.State == "failed";
        var finished = phases.All(item => item.State == "passed");
        store.TryWritePhase(run with { Phases = phases, State = failed ? BenchRunStates.Failed : finished ? BenchRunStates.Finished : run.State,
            Failure = failed ? "bench-gate-failed" : run.Failure,
            EndedAt = failed || finished ? clock.GetUtcNow() : run.EndedAt });
    }
}
