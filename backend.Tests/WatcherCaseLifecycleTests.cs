using AgentStudio.Watcher;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5339: a Watcher case follows the real state of its signal. The episode
/// start holds while the case stays open, a case closes when a successful
/// sweep no longer reports it, and a recurrence reopens it as a new episode.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class WatcherCaseLifecycleTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "watcher-case-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly WatcherCaseStore _store = new(NullLogger<WatcherCaseStore>.Instance);
    private readonly WatcherCaseEngine _engine;

    public WatcherCaseLifecycleTests()
        => _engine = new WatcherCaseEngine(_store, new WatcherSuppressionStore(NullLogger<WatcherSuppressionStore>.Instance));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Episode_start_holds_while_the_probe_reports_a_moving_since()
    {
        _engine.Ingest(_root, [Deploy(T0.AddSeconds(-20), T0)], "sweep-1", new(), T0);
        _engine.Ingest(_root, [Deploy(T0.AddSeconds(40), T0.AddMinutes(1))], "sweep-2", new(), T0.AddMinutes(1));
        Assert.Equal(T0.AddSeconds(-20), Assert.Single(_store.All(_root)).SinceUtc);

        // A cleared stall that comes back is a new episode with its own start.
        _engine.ResolveClearedOperationalCases(_root, [], T0.AddMinutes(2));
        var reopened = _engine.Ingest(_root, [Deploy(T0.AddMinutes(3), T0.AddMinutes(3))], "sweep-3", new(), T0.AddMinutes(3));
        var item = Assert.Single(reopened.Reopened);
        Assert.Equal((WatcherCaseStates.Open, T0.AddMinutes(3), 1), (item.State, item.SinceUtc, item.SweepCount));
    }

    [Fact]
    public void Transient_signal_seen_once_in_two_separate_episodes_is_not_ready_for_proposal()
    {
        _engine.Ingest(_root, [Hygiene(T0)], "sweep-1", new(), T0);
        Assert.Single(_engine.ResolveClearedCases(_root, [], T0.AddMinutes(5)));

        var later = T0.AddDays(21);
        var result = _engine.Ingest(_root, [Hygiene(later)], "sweep-2", new(), later);

        Assert.Empty(result.ReadyForProposal);
        var item = Assert.Single(result.Reopened);
        Assert.Equal((WatcherCaseStates.Open, 1, (string?)null), (item.State, item.SweepCount, item.ClearedReason));
    }

    [Fact]
    public void Case_closes_when_its_signal_is_gone_and_opens_again_when_it_returns()
    {
        _engine.Ingest(_root, [Hygiene(T0)], "sweep-1", new(), T0);
        Assert.Empty(_engine.ResolveClearedCases(_root, [Hygiene(T0)], T0));

        var closed = Assert.Single(_engine.ResolveClearedCases(_root, [], T0.AddMinutes(5)));
        Assert.Equal((WatcherCaseStates.Resolved, WatcherCaseEngine.NoLongerReported), (closed.State, closed.ClearedReason));
        Assert.Empty(_engine.ResolveClearedCases(_root, [], T0.AddMinutes(10)));

        _engine.Ingest(_root, [Hygiene(T0.AddMinutes(15))], "sweep-2", new(), T0.AddMinutes(15));
        Assert.Equal(WatcherCaseStates.Open, Assert.Single(_store.All(_root)).State);
    }

    [Fact]
    public void Approved_and_resolved_hygiene_case_reopens_when_the_fingerprint_recurs()
    {
        _engine.Ingest(_root, [Hygiene(T0)], "sweep-1", new(), T0);
        var drafted = Assert.Single(_store.All(_root)) with
        {
            State = WatcherCaseStates.DecisionRequired, ProposalId = "WP-1", ProposalJobId = "FIX-1",
        };
        // The operator approves: the endpoint resolves the case.
        _store.Save(_root, drafted with { State = WatcherCaseStates.Resolved });

        // The signal still shows until the fix lands: the approved case stays resolved.
        var stillShowing = _engine.Ingest(_root, [Hygiene(T0.AddMinutes(5))], "sweep-2", new(), T0.AddMinutes(5));
        Assert.Empty(stillShowing.Reopened);
        Assert.Equal(WatcherCaseStates.Resolved, Assert.Single(_store.All(_root)).State);

        // The fix lands and the signal goes quiet, then comes back.
        Assert.Empty(_engine.ResolveClearedCases(_root, [], T0.AddMinutes(10)));
        Assert.Equal(WatcherCaseEngine.NoLongerReported, Assert.Single(_store.All(_root)).ClearedReason);
        var recurred = _engine.Ingest(_root, [Hygiene(T0.AddDays(2))], "sweep-3", new(), T0.AddDays(2));

        var item = Assert.Single(recurred.Reopened);
        Assert.NotEqual(WatcherCaseStates.Resolved, item.State);
        Assert.Null(item.ProposalId);
        Assert.Equal("FIX-1", item.ProposalJobId);

        // A second sweep of the recurrence makes it ready for a new draft.
        var next = _engine.Ingest(_root, [Hygiene(T0.AddDays(2).AddMinutes(5))], "sweep-4", new(), T0.AddDays(2).AddMinutes(5));
        Assert.Single(next.ReadyForProposal);
    }

    [Fact]
    public void Operational_cases_are_left_to_their_own_clearing()
    {
        _engine.Ingest(_root, [Deploy(T0, T0)], "sweep-1", new(), T0);
        Assert.Empty(_engine.ResolveClearedCases(_root, [], T0.AddMinutes(5)));
        Assert.Equal(WatcherCaseStates.Open, Assert.Single(_store.All(_root)).State);
    }

    private static WatcherSignalObservation Hygiene(DateTime at) => new()
    {
        DetectorClass = WatcherDetectorClasses.Hygiene,
        Project = "Fixture",
        FingerprintKey = "descriptor:FIX-7/task.json",
        Summary = "FIX-7 has an invalid task descriptor.",
        ObservedAtUtc = at,
    };

    private static WatcherSignalObservation Deploy(DateTime sinceUtc, DateTime at) => new()
    {
        DetectorClass = WatcherDetectorClasses.Silence,
        Project = "Fixture",
        FingerprintKey = "operational:deploy-drift:container:kori-gate:engine",
        Summary = "engine on kori-gate does not match the deployed release.",
        Subject = "container:kori-gate:engine",
        Severity = "critical",
        SinceUtc = sinceUtc,
        ObservedAtUtc = at,
    };
}
