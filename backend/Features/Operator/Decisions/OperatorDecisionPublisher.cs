namespace AgentStudio.Operator;

/// <summary>
/// Publishes the decision stream (OP-2). Every sweep reads the fact sources,
/// lets <see cref="OperatorDecisionPolicy.Diff"/> pick the occurrences not yet
/// published, appends them to the log, and saves the published keys. It runs
/// on the configured interval (at most 5 seconds) and at once after a lane
/// move or a written deploy record. Before the facts, the sweep runs the green
/// deploy releases (AGT-5469), so a card the policy released is not published
/// as pending. The publisher itself only publishes facts.
/// Each read also keeps the current facts, which the attention list
/// (AGT-3576) serves through <see cref="CurrentFactsAsync"/>.
/// </summary>
public sealed class OperatorDecisionPublisher : BackgroundService
{
    private readonly OperatorDecisionLog _log;
    private readonly OperatorAttentionDismissals? _dismissals;
    private readonly GreenDeployReleases? _releases;
    private readonly IReadOnlyList<IOperatorDecisionFactSource> _sources;
    private readonly IReadOnlyList<OperatorDecisionFact>[] _sourceFacts;
    private readonly OperatorDecisionOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<OperatorDecisionPublisher> _logger;
    private readonly SemaphoreSlim _sweep = new(1, 1);
    private readonly object _wakeGate = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlySet<string>? _published;
    private volatile FactSnapshot? _current;

    public OperatorDecisionPublisher(OperatorDecisionLog log, IEnumerable<IOperatorDecisionFactSource> sources,
        OperatorDecisionOptions options, TimeProvider clock, ILogger<OperatorDecisionPublisher> logger,
        OperatorAttentionDismissals? dismissals = null, GreenDeployReleases? releases = null)
    {
        _releases = releases;
        _log = log;
        _dismissals = dismissals;
        _sources = sources.ToArray();
        _sourceFacts = _sources.Select(_ => (IReadOnlyList<OperatorDecisionFact>)[]).ToArray();
        _options = options;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Starts the next sweep now instead of at the end of the interval.</summary>
    public void Wake()
    {
        lock (_wakeGate) _wake.TrySetResult();
    }

    /// <summary>
    /// The facts the sources report now. A read younger than the sweep
    /// interval is reused; otherwise the sources are read again without
    /// publishing, so the list also works where the publisher loop does not
    /// run. A source that fails or has nothing to read yet keeps the facts of
    /// its previous read; another source of the same type still reports its own.
    /// </summary>
    public async Task<IReadOnlyList<OperatorDecisionFact>> CurrentFactsAsync(CancellationToken ct = default)
        => (await ReadFactsAsync(ct)).Facts;

    internal async Task<FactSnapshot> ReadFactsAsync(CancellationToken ct)
    {
        if (Fresh() is { } cached) return cached;
        await _sweep.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Fresh() is { } fresh) return fresh;
            Collect(_clock.GetUtcNow().UtcDateTime);
            return _current!;
        }
        finally
        {
            _sweep.Release();
        }
    }

    public async Task<IReadOnlyList<OperatorDecisionEvent>> SweepOnceAsync(CancellationToken ct = default)
    {
        // Outside the sweep lock: a slow check read must not hold back a reader of the attention list.
        if (_releases is not null) await _releases.RunAsync(ct).ConfigureAwait(false);
        await _sweep.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (facts, observed) = Collect(_clock.GetUtcNow().UtcDateTime);
            _published ??= _log.LoadPublishedFacts();
            var diff = OperatorDecisionPolicy.Diff(_published, facts, observed);
            var appended = _log.Append(diff.Publish);
            if (appended.Count > 0 || !_published.SetEquals(diff.Published))
                _log.SavePublishedFacts(diff.Published);
            _published = diff.Published;
            return appended;
        }
        finally
        {
            _sweep.Release();
        }
    }

    private FactSnapshot? Fresh()
        => _current is { } current && _clock.GetUtcNow().UtcDateTime - current.ReadAtUtc < _options.SweepInterval
            ? current : null;

    /// <summary>Reads every source once; the caller holds the sweep lock.</summary>
    private (IReadOnlyList<OperatorDecisionFact> Facts, IReadOnlySet<string> Observed) Collect(DateTime now)
    {
        var facts = new List<OperatorDecisionFact>();
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<OperatorDecisionFact>();
        for (var index = 0; index < _sources.Count; index++)
        {
            var source = _sources[index];
            try
            {
                if (source.Collect(now) is { } collected)
                {
                    facts.AddRange(collected);
                    observed.UnionWith(source.Types);
                    _sourceFacts[index] = collected;
                    continue;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "operator decision source {Source} failed; its facts keep their published state",
                    source.GetType().Name);
            }
            // AGT-4804: the facts of this source only, so a source without a
            // read yet does not hide another source's facts of the same type.
            failed.UnionWith(source.Types);
            kept.AddRange(_sourceFacts[index]);
        }
        observed.ExceptWith(failed);
        var current = facts.Concat(kept).ToArray();
        _dismissals?.Observe(current, observed);
        _current = new FactSnapshot(now, current, observed);
        return (facts, observed);
    }

    internal sealed record FactSnapshot(DateTime ReadAtUtc, IReadOnlyList<OperatorDecisionFact> Facts,
        IReadOnlySet<string> ObservedTypes);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wakes before this sweep are answered by it; a wake during the
            // sweep leaves the signal set, so the next sweep starts at once.
            lock (_wakeGate)
                if (_wake.Task.IsCompleted) _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "operator decision sweep failed");
            }
            Task wake;
            lock (_wakeGate) wake = _wake.Task;
            var interval = Task.Delay(_options.SweepInterval, _clock, stoppingToken);
            await Task.WhenAny(wake, interval).ConfigureAwait(false);
        }
    }
}
