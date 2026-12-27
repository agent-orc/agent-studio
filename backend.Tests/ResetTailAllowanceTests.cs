using AgentStudio.Cli;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5244, QD-D4 option B with the 15 December 2026 fixture: at 10:00Z the Claude weekly window
/// stands at 95 % with its reset at 12:00Z. The round's allowance raises that account window's cap
/// to 98 % until the reset through the quota cap change, lifts the coding reserve for it and ends at
/// the reset. The 5-hour window keeps its cap and a second allowance is refused.
/// </summary>
public sealed class ResetTailAllowanceTests : IDisposable
{
    private const string Project = "Tail Project";
    private static readonly DateTime Start = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Reset = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Account = ProviderAccountDigest.Create("claude", "tail-fixture");
    private static readonly string CodexAccount = ProviderAccountDigest.Create("codex", "tail-fixture");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tail-allowance-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Start));
    private string Watch => Path.Combine(_root, "cards");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private sealed record Fixture(ResetTailAllowanceService Allowances, ModelSelectionPolicyStore Policy,
        QuotaChangeAdapter Adapter, CardMoveStore Store, ModelSelectionService Selection, OrchestratorLog Feed);

    /// <summary>A fresh backend: every service is built again over the same files.</summary>
    private Fixture Backend()
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Watch,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var ledger = new ModelSelectionLedger(config, _clock);
        var logging = new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config, _clock, ledger);
        var policy = new ModelSelectionPolicyStore(config, projects, logging);
        var cache = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        cache.Write([Claude(95), Codex()]);
        var quota = new QuotaService(NullLogger<QuotaService>.Instance, [new Probe("claude"), new Probe("codex")],
            config, cache, clock: _clock);
        var caps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config, policy);
        var adapter = new QuotaChangeAdapter(policy, new Evidence(() => new QuotaReport
        {
            At = Now, TtlSeconds = 600, Snapshots = [Claude(95), Codex()],
        }), ledger, _clock);
        var store = new CardMoveStore(config, new AtomicJsonFileWriter());
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config);
        var allowances = new ResetTailAllowanceService(store, adapter, policy, new DistributionFeed(scanner, log), _clock,
            NullLogger<ResetTailAllowanceService>.Instance);
        var selection = new ModelSelectionService(quota, caps,
            new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance),
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config), projects,
            timeProvider: _clock, ledger: logging, policy: policy, distribution: store);
        return new(allowances, policy, adapter, store, selection, log);
    }

    private QuotaSnapshot Claude(double weekly) => new()
    {
        CliType = "claude", SubscriptionKey = Account, Source = "host /status", FetchedAt = Now,
        Windows =
        [
            new QuotaWindow { Label = "Weekly", UsedPct = weekly, ResetAt = Reset },
            new QuotaWindow { Label = "5h", UsedPct = 20, ResetAt = Start.AddHours(3) },
        ],
    };

    private QuotaSnapshot Codex() => new()
    {
        CliType = "codex", SubscriptionKey = CodexAccount, Source = "host /status", FetchedAt = Now,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 12, ResetAt = Start.AddHours(134) }],
    };

    private static QuotaOutlookWindow Outlook(string provider, string account, string label, double used, DateTime reset,
        double? projected) =>
        new(provider, account, label, used, reset, (reset - Start).TotalHours, 95, 85, 95 - used, projected, null, null, "fresh", 1);

    /// <summary>The round's policy decision for the 15 December fixture at 10:00Z.</summary>
    private static DistributionDecision Round() => QuotaDistributionPolicy.Decide(new(
        [Outlook("claude", Account, "Weekly", 95, Reset, 95), Outlook("claude", Account, "5h", 20, Start.AddHours(3), 30),
         Outlook("codex", CodexAccount, "Weekly", 12, Start.AddHours(134), null)], [], [], [], new(10), Start));

    private static TailAllowanceRequest Request(DistributionDecision decision, string round = "round-1",
        string label = "Weekly", DateTime? reset = null) =>
        new(Project, "claude", Account, label, reset ?? Reset, round, "decision-1", "Use the last points before the reset", decision);

    private SelectionResult Admit(Fixture fixture) => fixture.Selection.Select(new ModelSelectionCall(new SelectionRequest
    {
        Consumer = SelectionConsumers.Coding, Project = Project, TaskKey = "TST-1",
        Pins = new("claude", "claude-sonnet-5-5", "medium"), IsExplicitPin = true,
    }, "tail-allowance-test", SnapshotOverride: cli => cli == "claude" ? Claude(95) : Codex(), RecordEveryCall: false)).Result;

    [Fact]
    public void ResetTailAllowance_raises_the_weekly_cap_to_98_until_the_reset_and_refuses_a_second()
    {
        var fixture = Backend();
        var round = Round();
        Assert.Contains(round.AllowedMoves, move => move.Kind == "allowance" && move.Ceiling == 98);

        var response = fixture.Allowances.Apply(Request(round), "operator");
        Assert.Null(response.Reason);
        var allowance = Assert.IsType<TailAllowance>(response.Allowance);
        Assert.True(allowance.Applied);
        Assert.Equal(Start, allowance.SetAt);
        Assert.Equal(Reset, allowance.Until);
        Assert.Equal(98, fixture.Policy.Get().CapFor("claude", "Weekly", Account, Reset));
        Assert.Equal(95, fixture.Policy.Get().CapFor("claude", "5h", Account, Start.AddHours(3)));
        Assert.Equal(95, fixture.Policy.Get().CapFor("claude", "Weekly", Account, Reset.AddDays(7)));
        var change = fixture.Adapter.Read(allowance.ChangeId).Request;
        Assert.Equal(QuotaChangeAdapter.Cap, change.Plan.Field);
        Assert.Equal(new DateTimeOffset(Reset), change.Plan.Deadline);
        Assert.NotNull(change.Applied);

        Assert.Equal(allowance, fixture.Allowances.Apply(Request(round), "operator").Allowance);
        var second = fixture.Allowances.Apply(Request(round, "round-2"), "operator");
        Assert.Null(second.Allowance);
        Assert.Equal("allowance-active", second.Reason);
        Assert.Equal("not-weekly", fixture.Allowances.Apply(Request(round with
        {
            AllowedMoves = [.. round.AllowedMoves, round.AllowedMoves.Single(move => move.Kind == "allowance") with
            {
                Window = round.Windows[1].Outlook, Until = Start.AddHours(3),
            }],
        }, "round-3", "5h", Start.AddHours(3)), "operator").Reason);
        Assert.Equal(95, fixture.Policy.Get().CapFor("claude", "5h", Account, Start.AddHours(3)));
        Assert.Single(fixture.Store.ReadAllowances());

        _clock.Advance(TimeSpan.FromMinutes(119));
        Assert.Single(fixture.Allowances.Reconcile());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Allowances.Reconcile());
        var ended = Assert.Single(fixture.Store.ReadAllowances());
        Assert.Equal(DistributionMoveStatus.Restored, ended.Status);
        Assert.Equal("window-reset", ended.EndReason);
        Assert.Equal(95, fixture.Policy.Get().CapFor("claude", "Weekly", Account, Reset.AddDays(7)));
        Assert.Empty(fixture.Adapter.RestoreRequests());
        Assert.Equal(new[] { $"{OrchestratorLogTopics.DistributionAllowance}:{allowance.Id}:apply",
                $"{OrchestratorLogTopics.DistributionAllowance}:{allowance.Id}:restored" },
            fixture.Feed.Read(Watch).Where(entry => entry.Topic == OrchestratorLogTopics.DistributionAllowance)
                .Select(entry => entry.ReceiptId));
    }

    [Fact]
    public void ResetTailAllowance_admits_coding_at_95_percent_only_while_active()
    {
        var fixture = Backend();
        var refused = Admit(fixture);
        Assert.NotEqual(SelectionOutcome.Primary, refused.Outcome);

        Assert.Null(fixture.Allowances.Apply(Request(Round()), "operator").Reason);
        var admitted = Admit(fixture);
        Assert.Equal(SelectionOutcome.Primary, admitted.Outcome);
        Assert.Equal("claude", admitted.Route.CliType);
    }

    [Fact]
    public void ResetTailAllowance_ends_at_the_reset_after_a_backend_restart()
    {
        var first = Backend();
        var allowance = Assert.IsType<TailAllowance>(first.Allowances.Apply(Request(Round()), "operator").Allowance);

        _clock.Advance(TimeSpan.FromHours(3));
        var restarted = Backend();
        Assert.Empty(restarted.Allowances.Reconcile());
        Assert.Equal(DistributionMoveStatus.Restored, Assert.Single(restarted.Store.ReadAllowances()).Status);
        Assert.Equal(95, restarted.Policy.Get().CapFor("claude", "Weekly", Account, Reset.AddDays(7)));
        Assert.Contains(restarted.Feed.Read(Watch), entry =>
            entry.ReceiptId == $"{OrchestratorLogTopics.DistributionAllowance}:{allowance.Id}:restored");
    }

    [Fact]
    public void ResetTailAllowance_interrupted_before_the_cap_write_fails_on_restart()
    {
        var first = Backend();
        first.Store.TransactAllowances(rows => (new[]
        {
            new TailAllowance("interrupted", Project, "claude", Account, "Weekly", Reset, 98, Reset, "round-1", "decision-1",
                "Use the last points", "operator", Start, DistributionMoveStatus.Active, Guid.NewGuid()),
        }, true));

        var restarted = Backend();
        Assert.Empty(restarted.Allowances.Reconcile());
        var failed = Assert.Single(restarted.Store.ReadAllowances());
        Assert.Equal(DistributionMoveStatus.Failed, failed.Status);
        Assert.Equal("not-written", failed.EndReason);
        Assert.NotEqual(SelectionOutcome.Primary, Admit(restarted).Outcome);
    }

    [Fact]
    public void ResetTailAllowance_the_round_did_not_allow_is_not_written()
    {
        var fixture = Backend();
        var round = Round();
        var metered = round with
        {
            AllowedMoves = round.AllowedMoves.Where(move => move.Kind != "allowance").ToArray(),
            RefusedCandidates = [.. round.RefusedCandidates, new("allowance", "claude", "metered-cap")],
        };

        var response = fixture.Allowances.Apply(Request(metered), "operator");

        Assert.Null(response.Allowance);
        Assert.Equal("metered-cap", response.Reason);
        Assert.Equal("not-allowed", fixture.Allowances.Apply(Request(round, reset: Reset.AddDays(7)), "operator").Reason);
        Assert.Empty(fixture.Policy.Get().QuotaChanges);
        Assert.Equal(95, fixture.Policy.Get().CapFor("claude", "Weekly", Account, Reset));
        Assert.Empty(fixture.Store.ReadAllowances());
        Assert.NotEqual(SelectionOutcome.Primary, Admit(fixture).Outcome);

        // A label-wide account cap would be replaced by the reset-scoped allowance and lost at the reset.
        ((IQuotaChangePolicyStore)fixture.Policy).Transact(policy =>
            (ModelSelectionPolicyStore.WithCap(policy, "claude", "Weekly", Account, 96), true));
        Assert.Equal("account-cap-configured", fixture.Allowances.Apply(Request(round), "operator").Reason);
        Assert.Equal(96, fixture.Policy.Get().CapFor("claude", "Weekly", Account, Reset));
        Assert.Empty(fixture.Store.ReadAllowances());
    }

    private sealed class Evidence(Func<QuotaReport> report) : IQuotaChangeEvidence
    {
        public T WithReport<T>(Func<QuotaReport, T> action) => action(report());
    }

    private sealed class Probe(string cli) : IQuotaProbe
    {
        public string CliType => cli;
        public Task<QuotaSnapshot> ProbeAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected quota probe.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
