using System.Globalization;
using AgentStudio.Shared;

namespace AgentStudio.Gates;

/// <summary>One stage of a gate run as the run deadline saw it end.</summary>
public sealed record GateRunDeadlineSuite(string Command, string Phase, long DurationMs, string Outcome);

/// <summary>
/// AGT-5317: what the single run deadline saw when the run used it up: the
/// limit, the phase and stage that were running, and the stages that ended
/// before, with their times.
/// </summary>
public sealed record GateRunDeadlineEvidence(
    long LimitMs,
    long ElapsedMs,
    string Phase,
    string? RunningStage,
    IReadOnlyList<GateRunDeadlineSuite> FinishedSuites)
{
    /// <summary>The failure diagnosis (baseline run or clean repeat) was cut or skipped at the deadline.</summary>
    public string? DiagnosisCut { get; init; }
}

/// <summary>Phase names of one gate run, in order. They also appear in the server log.</summary>
internal static class GateRunPhases
{
    internal const string Queue = "queue";
    internal const string Checkout = "checkout";
    internal const string Preparation = "preparation";
    internal const string Verification = "verification";
    internal const string DiagnosisBaseline = "diagnosis-baseline";
    internal const string DiagnosisCleanRepeat = "diagnosis-clean-repeat";
    internal const string Finishing = "finishing";

    internal static bool IsDiagnosis(string phase)
        => phase is DiagnosisBaseline or DiagnosisCleanRepeat;
}

/// <summary>
/// AGT-5317: reports a phase change of the current gate run. The remote worker
/// writes each change as a <c>REMOTE_GATE_PHASE</c> line for the server log.
/// </summary>
internal static class GateRunPhaseProgress
{
    private static readonly AsyncLocal<Action<string, long>?> Reporter = new();

    internal static Action<string, long>? Current
    {
        get => Reporter.Value;
        set => Reporter.Value = value;
    }

    internal static void Report(string phase, long elapsedMs)
    {
        try { Reporter.Value?.Invoke(phase, elapsedMs); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        { SilentCatch.Note(ex, "GateRunPhaseProgress: phase report is evidence only"); }
    }
}

/// <summary>
/// AGT-5317: decisions over the one deadline of a gate run. Plain inputs, no clock.
/// </summary>
internal static class GateRunDeadlinePolicy
{
    /// <summary>
    /// Time between the run deadline and the outer process limit of a remote
    /// worker: enough to end the process tree and write the result file.
    /// </summary>
    internal static readonly TimeSpan WorkerExitGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The cancellation backstop fires this long after the deadline. Stage
    /// budgets end at the deadline itself, so their ordinary timeout evidence
    /// wins; the backstop only ends work that no stage budget bounds.
    /// </summary>
    internal static readonly TimeSpan BackstopGrace = TimeSpan.FromSeconds(30);

    /// <summary>The budget a stage receives: its own limit, never past the run deadline.</summary>
    internal static TimeSpan StageBudget(TimeSpan configured, TimeSpan remaining)
        => remaining < configured ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) : configured;

    /// <summary>A diagnosis side may only start while the run deadline has time left.</summary>
    internal static bool MayStartDiagnosis(TimeSpan remaining) => remaining > TimeSpan.Zero;

    /// <summary>
    /// The outer <c>timeout</c> of a remote worker process: the worker's own
    /// deadline plus <see cref="WorkerExitGrace"/>, so the worker always ends
    /// first and writes its result.
    /// </summary>
    internal static int WorkerOuterLimitSeconds(int workerDeadlineSeconds)
        => checked(workerDeadlineSeconds + (int)WorkerExitGrace.TotalSeconds);

    internal static string Describe(GateRunDeadlineEvidence evidence)
    {
        var finished = evidence.FinishedSuites.Count == 0 ? "none"
            : string.Join(", ", evidence.FinishedSuites.Select(suite => string.Create(CultureInfo.InvariantCulture,
                $"`{suite.Command}` {suite.Outcome} {suite.DurationMs / 1000d:0.#}s")));
        var text = string.Create(CultureInfo.InvariantCulture,
            $"run deadline of {evidence.LimitMs / 1000d:0.#}s reached after {evidence.ElapsedMs / 1000d:0.#}s in phase {evidence.Phase}");
        if (evidence.RunningStage is { } stage) text += $" (running `{stage}`)";
        text += "; finished stages: " + finished;
        if (evidence.DiagnosisCut is { } cut) text += "; " + cut;
        return text;
    }

    /// <summary>
    /// The result after the run's backstop ended it. A verdict that already
    /// passed keeps its verdict; anything else becomes a timeout naming the phase.
    /// </summary>
    internal static BuildTestGateResult AtBackstop(BuildTestGateResult? result, GateRunDeadlineEvidence evidence)
    {
        if (result is { Verdict: BuildTestGateVerdict.Ok or BuildTestGateVerdict.Warn
                or BuildTestGateVerdict.NotApplicable or BuildTestGateVerdict.Skipped })
            return result with { RunDeadline = evidence };
        var reason = "Gate " + Describe(evidence);
        return (result ?? new BuildTestGateResult(BuildTestGateVerdict.Fail, null, evidence.ElapsedMs,
                string.Empty, reason, false, false)) with
        {
            Verdict = BuildTestGateVerdict.Fail,
            FailureKind = BuildTestGateFailureKind.Timeout,
            DurationMs = Math.Max(result?.DurationMs ?? 0, evidence.ElapsedMs),
            Reason = reason,
            TerminationSignal = "timeout",
            ViolatedBudget = new BuildTestGateBudgetEvidence("gate-run-deadline", Math.Max(1, evidence.LimitMs),
                evidence.ElapsedMs, evidence.Phase),
            RunDeadline = evidence,
        };
    }

    /// <summary>
    /// The verdict of the run itself stands when its diagnosis is cut; the
    /// diagnosis is reported as not measured rather than as a red repeat.
    /// </summary>
    internal static BuildTestGateResult DiagnosisCut(BuildTestGateResult original, GateRunDeadlineEvidence evidence)
        => original with
        {
            Reason = original.Reason + "; " + evidence.DiagnosisCut,
            RunDeadline = evidence,
        };
}

/// <summary>
/// AGT-5317: the one deadline of a gate run. It starts when the run holds its
/// machine slot and covers checkout, preparation, verification, the baseline
/// run and the clean repeat. Its token is a backstop that fires
/// <see cref="GateRunDeadlinePolicy.BackstopGrace"/> after the deadline.
/// </summary>
internal sealed class GateRunDeadline : IDisposable
{
    private static readonly AsyncLocal<GateRunDeadline?> Active = new();

    private readonly object _sync = new();
    private readonly CancellationToken _outer;
    private readonly CancellationTokenSource _backstop;
    private readonly Action<string, long>? _phaseLog;
    private readonly TimeProvider _clock;
    private long? _startedAt;
    private readonly List<GateRunDeadlineSuite> _finished = [];
    private TimeSpan _limit;
    private string _phase = GateRunPhases.Queue;
    // Commands of a parallel phase run side by side, so several stages can be running.
    private readonly List<string> _running = [];
    private GateRunDeadlineEvidence? _reached;

    internal GateRunDeadline(CancellationToken outer, Action<string, long>? phaseLog = null, TimeProvider? clock = null)
    {
        _outer = outer;
        _clock = clock ?? TimeProvider.System;
        _phaseLog = phaseLog;
        _backstop = CancellationTokenSource.CreateLinkedTokenSource(outer);
        _backstop.Token.Register(() =>
        {
            lock (_sync) _reached ??= Snapshot();
        });
    }

    /// <summary>The deadline of the run in the current async flow, if any.</summary>
    internal static GateRunDeadline? Current
    {
        get => Active.Value;
        set => Active.Value = value;
    }

    internal CancellationToken Token => _backstop.Token;

    internal bool Armed { get { lock (_sync) return _startedAt.HasValue; } }

    internal TimeSpan Limit { get { lock (_sync) return _limit; } }

    internal TimeSpan Elapsed
    {
        get { lock (_sync) return _startedAt is { } start ? _clock.GetElapsedTime(start) : TimeSpan.Zero; }
    }

    /// <summary>Time left until the deadline; unlimited before the run holds its slot.</summary>
    internal TimeSpan Remaining
    {
        get
        {
            lock (_sync) return _startedAt.HasValue ? _limit - Elapsed : TimeSpan.MaxValue;
        }
    }

    internal string Phase { get { lock (_sync) return _phase; } }

    /// <summary>The backstop ended the run; the caller did not cancel it.</summary>
    internal bool BackstopReached => _backstop.IsCancellationRequested && !_outer.IsCancellationRequested;

    /// <summary>Starts the deadline once, when the run holds its machine slot.</summary>
    internal void Arm(TimeSpan limit)
    {
        lock (_sync)
        {
            if (_startedAt.HasValue || _backstop.IsCancellationRequested) return;
            _limit = limit > TimeSpan.Zero ? limit : TimeSpan.Zero;
            _startedAt = _clock.GetTimestamp();
            _backstop.CancelAfter(_limit + GateRunDeadlinePolicy.BackstopGrace);
        }
    }

    /// <summary>The one measured contention extension of the run moves the deadline with it.</summary>
    internal void Extend(TimeSpan by)
    {
        if (by <= TimeSpan.Zero) return;
        lock (_sync)
        {
            if (!_startedAt.HasValue || _backstop.IsCancellationRequested) return;
            _limit += by;
            var remaining = _limit - Elapsed + GateRunDeadlinePolicy.BackstopGrace;
            _backstop.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
    }

    internal void Enter(string phase)
    {
        long elapsed;
        lock (_sync)
        {
            if (_phase == phase) return;
            _phase = phase;
            _running.Clear();
            elapsed = (long)Elapsed.TotalMilliseconds;
        }
        _phaseLog?.Invoke(phase, elapsed);
        GateRunPhaseProgress.Report(phase, elapsed);
    }

    internal void StageStarted(string command)
    {
        lock (_sync) _running.Add(GateStageProgress.Label(command));
    }

    internal void StageEnded(BuildTestGateProcessEvidence process)
    {
        var outcome = process.OomKilled ? "oom-killed" : process.TimedOut ? "timed-out" : process.Cancelled ? "cancelled"
            : process.LaunchError is not null ? "launch-failed" : process.ExitCode == 0 ? "passed" : "failed";
        var duration = Math.Max(0, (long)(process.CompletedAtUtc - process.StartedAtUtc).TotalMilliseconds);
        lock (_sync)
        {
            var label = GateStageProgress.Label(process.Command);
            _finished.Add(new(label, process.Phase, duration, outcome));
            _running.Remove(label);
        }
    }

    /// <summary>The evidence at the moment the backstop fired, or now.</summary>
    internal GateRunDeadlineEvidence Evidence(string? diagnosisCut = null)
    {
        lock (_sync)
        {
            var evidence = _reached ?? Snapshot();
            return diagnosisCut is null ? evidence : evidence with { DiagnosisCut = diagnosisCut };
        }
    }

    private GateRunDeadlineEvidence Snapshot()
        => new((long)_limit.TotalMilliseconds, (long)Elapsed.TotalMilliseconds, _phase,
            _running.Count == 0 ? null : string.Join(", ", _running),
            _finished.ToArray());

    public void Dispose() => _backstop.Dispose();
}
