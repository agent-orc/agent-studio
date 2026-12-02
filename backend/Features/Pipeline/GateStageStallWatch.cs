using System.Diagnostics;

namespace AgentStudio.Pipeline;

/// <summary>
/// Why a gate stage was stopped for lack of progress (AGT-4696): which stage,
/// how long it made none, and the last line it printed.
/// </summary>
public sealed record GateStageStallEvidence(string Stage, long StalledMs, double CpuMsInWindow, string? LastOutputLine)
{
    /// <summary>The reason slug the gate result and the integration failure carry.</summary>
    public const string Reason = "stage-stalled";

    public string Summary()
        => $"{Reason}: `{Stage}` made no progress for {Math.Round(StalledMs / 60_000d, 1):0.#} min "
           + $"(no output, {CpuMsInWindow / 1000d:0.#} s process-tree CPU); last output: "
           + (string.IsNullOrWhiteSpace(LastOutputLine) ? "(none)" : Trim(LastOutputLine));

    private static string Trim(string line)
    {
        var text = line.ReplaceLineEndings(" ").Trim();
        return text.Length <= 200 ? text : text[..197] + "...";
    }
}

/// <summary>
/// AGT-4696: supervises one gate stage for progress. A stage makes progress
/// when it prints a line or when its process tree burns at least
/// <see cref="MinimumCpuShare"/> of one core over the window. A stage without
/// either for <see cref="Window"/> is stalled: on 2 December 2026 an
/// <c>ng build</c> sat 61 minutes in <c>epoll_wait</c> at 0.6 % CPU after its
/// esbuild service died, holding the one integration lane. When the resource
/// sampler cannot measure the tree, CPU cannot prove a stall and the watch
/// treats the sample as progress; the run budget still applies.
/// </summary>
internal sealed class GateStageStallWatch
{
    /// <summary>Default window, well under the shortest class budget.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    /// <summary>Share of one core over the window that still counts as progress (5 %: 30 s per 10 min).</summary>
    public const double MinimumCpuShare = 0.05;

    private readonly object _sync = new();
    private readonly string _stage;
    private readonly Func<long> _nowMs;
    private long _markMs;
    private double? _markCpu;
    private bool _outputSinceMark;
    private string? _lastLine;

    public GateStageStallWatch(string stage, TimeSpan window, Func<long>? nowMs = null)
    {
        _stage = stage;
        Window = window;
        if (nowMs is null)
        {
            var clock = Stopwatch.StartNew();
            nowMs = () => clock.ElapsedMilliseconds;
        }
        _nowMs = nowMs;
        _markMs = _nowMs();
    }

    public TimeSpan Window { get; }

    private double MinimumCpuMs => Window.TotalMilliseconds * MinimumCpuShare;

    public void Observe(string line)
    {
        lock (_sync)
        {
            _outputSinceMark = true;
            if (!string.IsNullOrWhiteSpace(line)) _lastLine = line;
        }
    }

    /// <summary>Feeds one resource sample; returns evidence once the stage is stalled.</summary>
    public GateStageStallEvidence? Check(GateResourceEvidence sample)
    {
        lock (_sync)
        {
            var now = _nowMs();
            var cpu = sample.ProcessTreeCpuMs;
            if (_markCpu is null || _outputSinceMark || !sample.MeasurementAvailable
                || cpu - _markCpu.Value >= MinimumCpuMs || cpu < _markCpu.Value)
            {
                _markMs = now;
                _markCpu = cpu;
                _outputSinceMark = false;
                return null;
            }
            var silent = now - _markMs;
            return silent >= Window.TotalMilliseconds
                ? new GateStageStallEvidence(_stage, silent, Math.Max(0, cpu - _markCpu.Value), _lastLine)
                : null;
        }
    }
}

/// <summary>
/// The stage a gate run is in, reported to whoever supervises the run from
/// outside (the remote gate worker prints it for the dispatching backend).
/// </summary>
internal static class GateStageProgress
{
    private static readonly AsyncLocal<Action<string>?> Reporter = new();

    internal static Action<string>? Current
    {
        get => Reporter.Value;
        set => Reporter.Value = value;
    }

    /// <summary>One line, at most 160 characters, so the wire protocol stays line based.</summary>
    internal static string Label(string command)
    {
        var text = string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 160 ? text : text[..157] + "...";
    }

    internal static void Started(string command)
    {
        try { Reporter.Value?.Invoke(Label(command)); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        { SilentCatch.Note(ex, "GateStageProgress: stage report is evidence only"); }
    }
}
