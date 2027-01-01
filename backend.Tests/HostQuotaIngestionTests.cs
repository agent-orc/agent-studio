using AgentStudio.Cli;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class HostQuotaIngestionTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "host-quota-ingestion-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _config;

    public HostQuotaIngestionTests()
    {
        Directory.CreateDirectory(_root);
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "networked",
            ["Quota:TtlSeconds"] = "600"
        }).Build();
    }

    [Fact]
    public async Task NetworkedProfileNeverStartsProviderProbeAndAcceptsHostObservationTime()
    {
        var service = NewService();
        var before = service.GetWithBackgroundRefresh();
        Assert.Contains("reporting host", Assert.Single(before.Snapshots).Error);
        await service.RefreshAsync("codex");
        var observed = _clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        service.IngestHostReading(Reading('a', 25, observed));
        var snapshot = Assert.Single(service.GetCached().Snapshots);
        Assert.Equal(observed, snapshot.FetchedAt);
        Assert.Equal("host /status", snapshot.Source);
        Assert.Null(snapshot.RawSample);
        Assert.Equal(25, Assert.Single(snapshot.Windows).UsedPct);
        Assert.NotNull(service.GetCachedFor("codex"));
    }

    [Fact]
    public void SeparateAccountsAreDisplayedSeparatelyAndNotMergedForAdmission()
    {
        var service = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        service.IngestHostReading(Reading('a', 18, now));
        service.IngestHostReading(Reading('b', 80, now));
        Assert.Equal(2, service.GetCached().Snapshots.Count);
        Assert.Null(service.GetCachedFor("codex"));
        Assert.Equal(new[] { 18d, 80d }, service.GetCached().Snapshots
            .SelectMany(snapshot => snapshot.Windows)
            .Select(window => window.UsedPct!.Value).Order().ToArray());
    }

    [Fact]
    public void ExpiredHostReadingIsExcludedFromAdmissionButRetainedForDisplay()
    {
        var service = NewService();
        service.IngestHostReading(Reading('a', 85, _clock.GetUtcNow().UtcDateTime.AddMinutes(-11)));
        Assert.Null(service.GetCachedFor("codex"));
        Assert.Single(service.GetCached().Snapshots);
    }

    [Fact]
    public void RepeatedSyncOfOneReadingCannotConfirmAnImplausibleDrop()
    {
        var service = NewService();
        var first = _clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        service.IngestHostReading(Reading('a', 90, first));
        var drop = Reading('a', 5, first.AddMinutes(1));
        service.IngestHostReading(drop);
        service.IngestHostReading(drop);
        Assert.True(Assert.Single(service.GetCached().Snapshots).Suspicious);
    }

    [Fact]
    public void WeeklyDropAfterAResetMinuteReadingIsAcceptedImmediately()
    {
        var service = NewService();
        var reset = new DateTime(2026, 12, 10, 7, 29, 0, DateTimeKind.Utc);
        var inResetMinute = reset.AddSeconds(37);
        var parsed = Assert.Single(AgentStudio.CliHosting.SubscriptionQuotaParser.ParseCodex(
            "Weekly limit: 12% left (resets 07:29)", inResetMinute, TimeZoneInfo.Utc));

        Ingest(85, reset.AddMinutes(-10).AddSeconds(24), reset);
        Ingest(88, inResetMinute, parsed.ResetAt);
        Ingest(5, reset.AddMinutes(10).AddSeconds(50), reset.AddDays(7));
        AssertCurrent(5, reset.AddMinutes(10).AddSeconds(50));
        Ingest(11, reset.AddMinutes(21).AddSeconds(3), reset.AddDays(7));
        AssertCurrent(11, reset.AddMinutes(21).AddSeconds(3));

        void Ingest(double used, DateTime observed, DateTime? resetAt)
        {
            _clock.SetUtcNow(observed);
            service.IngestHostReading(Reading('a', used, observed) with
            {
                Windows = [new HostQuotaWindowDto("Weekly", used, resetAt, null)]
            });
        }

        void AssertCurrent(double used, DateTime observed)
        {
            var snapshot = service.GetCachedFor("codex");
            Assert.NotNull(snapshot);
            Assert.False(snapshot.Suspicious);
            Assert.Equal(observed, snapshot.FetchedAt);
            var window = Assert.Single(snapshot.Windows);
            Assert.Equal(used, window.UsedPct);
            Assert.Equal(reset.AddDays(7), window.ResetAt);
        }
    }

    [Fact]
    public void FailedHostReportUpdatesFailureTimeWithoutChangingLastObservation()
    {
        var service = NewService();
        var observed = _clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        var failed = observed.AddMinutes(1);
        var reading = Reading('a', 25, observed);
        service.IngestHostReading(reading);
        service.IngestHostReading(reading with
        {
            Error = "No healthy host holds a codex sign-in.", ProbeFailedAt = failed
        });
        var snapshot = Assert.Single(service.GetCached().Snapshots);
        Assert.Equal(observed, snapshot.FetchedAt);
        Assert.Equal(failed, snapshot.ProbeFailedAt);
        Assert.Null(snapshot.Error);
        Assert.Contains("sign-in", snapshot.ProbeError);
    }

    [Fact]
    public void HistoryStoresTwoSubscriptionsAtTheSameObservationTime()
    {
        var history = new QuotaHistoryStore(_config, NullLogger<QuotaHistoryStore>.Instance, _clock);
        var service = new QuotaService(NullLogger<QuotaService>.Instance, [new NeverProbe()],
            _config, new QuotaCacheStore(_config, NullLogger<QuotaCacheStore>.Instance),
            history: history, clock: _clock);
        var now = _clock.GetUtcNow().UtcDateTime;
        service.IngestHostReading(Reading('a', 18, now));
        service.IngestHostReading(Reading('b', 80, now));
        Assert.Equal(2, history.Read("codex", now.AddMinutes(-1)).Count);
        var report = QuotaHistoryReport.Build("codex", 1,
            history.Read("codex", now.AddMinutes(-1)), now);
        Assert.Equal(2, report.Windows.Count);
        Assert.NotEqual(report.Windows[0].Label, report.Windows[1].Label);
    }

    [Fact]
    public void FailureRetainsOnlyItsOwnSubscriptionsLastGoodValuesAndZone()
    {
        var service = NewService();
        var observed = _clock.GetUtcNow().UtcDateTime;
        service.IngestHostReading(Reading('a', 30, observed) with { HostTimeZone = "Europe/Berlin" });
        service.IngestHostReading(Reading('b', 70, observed));
        _clock.Advance(TimeSpan.FromMinutes(2));
        service.IngestHostReading(Reading('a', 0, observed.AddMinutes(1)) with
        {
            Windows = [], Error = "A codex host quota probe failed.", ProbeFailedAt = observed.AddMinutes(1)
        });
        var report = service.GetCached();
        var failed = Assert.Single(report.Snapshots, s => s.SubscriptionKey == new string('a', 64));
        Assert.Equal(30, Assert.Single(failed.Windows).UsedPct);
        Assert.Equal("Europe/Berlin", failed.HostTimeZone);
        Assert.Equal(TimeSpan.FromMinutes(2), report.At - failed.FetchedAt);
        Assert.Null(failed.Error);
        Assert.Equal("A codex host quota probe failed.", failed.ProbeError);
        Assert.NotNull(failed.ProbeFailedAt);
        Assert.Equal(2, report.Snapshots.Count);
    }

    [Theory]
    [InlineData(-84, 84, 50)]
    [InlineData(-168, 0, 100)]
    [InlineData(1, 169, 0)]
    public void ReportCarriesElapsedWindowPercentage(double startHours, double resetHours, double expected)
    {
        var service = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        service.IngestHostReading(Reading('a', 30, now) with
        {
            Windows = [new("Weekly", 30, now.AddHours(resetHours), null)]
        });
        Assert.Equal(expected, Assert.Single(Assert.Single(service.GetCached().Snapshots).Windows).ElapsedPct);
        // Explicit anchors and unknown windows use the same response-time clock.
        var report = QuotaWindowProjection.WithElapsedPercent(new QuotaReport { At = now, Snapshots = [new() { Windows = [
            new() { Label = "custom", ResetAt = now.AddHours(resetHours), ObservedStartAt = now.AddHours(startHours) },
            new() { Label = "unknown" }
        ] }] });
        Assert.Equal(expected, report.Snapshots[0].Windows[0].ElapsedPct);
        Assert.Null(report.Snapshots[0].Windows[1].ElapsedPct);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(report,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(expected, json.GetProperty("snapshots")[0].GetProperty("windows")[0].GetProperty("elapsedPct").GetDouble());
    }

    [Theory]
    [InlineData(0, SelectionOutcome.Refused)]
    [InlineData(1, SelectionOutcome.Primary)]
    [InlineData(2, SelectionOutcome.Wait)]
    public void YesterdayFailureCannotBecomeProviderUnavailability(int successes, SelectionOutcome expected)
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        quota.IngestHostReading(Reading('c', 0, now.AddDays(-1)) with
        {
            Windows = [], Error = "A codex host quota probe failed.", ProbeFailedAt = now.AddDays(-1)
        });
        for (var i = 0; i < successes; i++)
            quota.IngestHostReading(Reading((char)('a' + i), 20 + i, now));

        var result = Select(quota);

        Assert.Equal(expected, result.Outcome);
        Assert.DoesNotContain("probe failed", result.Reason);
        Assert.Equal(successes + 1, quota.GetCached().Snapshots.Count);
        if (successes == 0)
        {
            Assert.Null(result.RetryAt);
            Assert.Contains("sign in", result.Reason);
            Assert.Contains("refresh", result.Reason);
        }
        else Assert.Null(result.RetryAt);
    }

    [Fact]
    public void RetryingAnExpiredFailureDoesNotRenewItsAuthority()
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        var failed = Reading('c', 0, now) with
        {
            Windows = [], Error = "A codex host quota probe failed.", ProbeFailedAt = now
        };
        quota.IngestHostReading(failed);
        _clock.Advance(TimeSpan.FromSeconds(600));
        var first = Select(quota);
        _clock.Advance(TimeSpan.FromMinutes(2));
        quota.IngestHostReading(failed);
        var retry = Select(quota);

        Assert.Equal(SelectionOutcome.Refused, first.Outcome);
        Assert.Equal(first.Outcome, retry.Outcome);
        Assert.Null(first.RetryAt);
        Assert.Null(retry.RetryAt);
        Assert.Equal(now, Assert.Single(quota.GetCached().Snapshots).ProbeFailedAt);
        quota.IngestHostReading(Reading('a', 20, _clock.GetUtcNow().UtcDateTime));
        Assert.Equal(SelectionOutcome.Primary, Select(quota).Outcome);
    }

    [Fact]
    public void ClaimingAnAbandonedSubscriptionDoesNotRefreshItsReading()
    {
        var coordinator = new HostQuotaCoordinator();
        var now = _clock.GetUtcNow().UtcDateTime;
        var key = new string('a', 64);
        var hosts = new HashSet<string> { "host-a" };
        var claim = coordinator.Claim("host-a", new("instance", "codex", key), now, true, hosts);
        Assert.True(coordinator.Report("host-a", new("instance", "codex", key, claim.ProbeId!,
            now, null, null, [new("Weekly", 85, null, null)], null), now, true));
        _clock.Advance(TimeSpan.FromSeconds(600));
        var later = _clock.GetUtcNow().UtcDateTime;
        Assert.True(coordinator.Claim("host-a", new("instance", "codex", key), later, true, hosts).Granted);
        var quota = NewService();
        quota.IngestHostReading(Assert.Single(coordinator.Readings()));

        Assert.Null(quota.GetCachedFor("codex"));
        Assert.Equal(SelectionOutcome.Refused, Select(quota).Outcome);
        Assert.Single(quota.GetCached().Snapshots);
    }

    [Fact]
    public void SubscriptionRefreshKeepsAdmissionEvidenceFreshEverySecondForAnHour()
    {
        var quota = NewService();
        var coordinator = new HostQuotaCoordinator();
        var subscription = new string('a', 64);
        var request = new HostQuotaClaimRequest("instance", "codex", subscription);
        var hosts = new HashSet<string> { "host-a" };
        var start = _clock.GetUtcNow().UtcDateTime;
        var initial = coordinator.Claim("host-a", request, start, true, hosts);
        Report(initial.ProbeId!, start);
        quota.IngestHostReading(Assert.Single(coordinator.Readings()));

        var nextClaim = start;
        (string ProbeId, DateTime CompletesAt)? activeProbe = null;
        for (var second = 0; second <= 3600; second++)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            if (activeProbe is { } probe && now == probe.CompletesAt)
            {
                Report(probe.ProbeId, now);
                activeProbe = null;
            }
            if (activeProbe is null && now >= nextClaim)
            {
                var claim = coordinator.Claim("host-a", request, now, true, hosts);
                if (claim.Granted)
                    activeProbe = (claim.ProbeId!, now.AddSeconds(15));
                else
                    nextClaim = Assert.IsType<DateTime>(claim.NextAt);
            }
            if (second % 30 == 14)
                quota.IngestHostReading(Assert.Single(coordinator.Readings()));

            var evidence = quota.GetRoutingEvidence("codex", subscription);
            Assert.True(evidence.Kind == QuotaRoutingEvidenceKind.CurrentAccount,
                $"Expected current quota evidence at {now:O}, got {evidence.Kind}.");
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        void Report(string probeId, DateTime at) => Assert.True(coordinator.Report("host-a",
            new("instance", "codex", subscription, probeId, at, null, "Plus",
                [new("Weekly", 85, null, null)], null), at, true));
    }

    [Fact]
    public void RoutingEvidenceExpiresAtTheOriginalObservationDeadline()
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        quota.IngestHostReading(Reading('a', 85, now));
        var evidence = quota.GetRoutingEvidence("codex");
        Assert.Equal(QuotaRoutingEvidenceKind.CurrentAccount, evidence.Kind);
        Assert.Equal(new string('a', 64), Assert.Single(evidence.Accounts).SubscriptionKey);
        _clock.Advance(TimeSpan.FromSeconds(599));
        Assert.Equal(QuotaRoutingEvidenceKind.CurrentAccount, quota.GetRoutingEvidence("codex").Kind);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, quota.GetRoutingEvidence("codex").Kind);
        quota.IngestHostReading(Reading('a', 85, now));
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, quota.GetRoutingEvidence("codex").Kind);
        Assert.Single(quota.GetCached().Snapshots);
        var restored = NewService();
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, restored.GetRoutingEvidence("codex").Kind);
        Assert.Single(restored.GetCached().Snapshots);
    }

    [Fact]
    public void FreshProbeFailureRemainsObservableWithoutProviderWideAuthority()
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        quota.IngestHostReading(Reading('c', 0, now) with
        {
            Windows = [], Error = "A codex host quota probe failed.", ProbeFailedAt = now
        });
        quota.IngestHostReading(Reading('a', 20, now));
        quota.IngestHostReading(Reading('b', 30, now));
        var evidence = quota.GetRoutingEvidence("codex");
        Assert.Equal(QuotaRoutingEvidenceKind.MultipleAccounts, evidence.Kind);
        Assert.Equal(2, evidence.Accounts.Count);
        Assert.All(evidence.Accounts, account => Assert.Null(account.Error));
        Assert.Null(evidence.Snapshot);
        Assert.Equal(SelectionRules.AccountQuota, Select(quota).Rule);
        Assert.NotNull(Assert.Single(quota.GetCached().Snapshots, account => account.Error is not null));
    }

    [Fact]
    public void Coding_uses_the_bound_account_and_keeps_the_short_step_reserve()
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        quota.IngestHostReading(Reading('a', 90, now));
        quota.IngestHostReading(Reading('b', 20, now));
        var shared = new SelectionAccountBinding("codex", new string('a', 64), "shared");
        var independent = new SelectionAccountBinding("codex", new string('b', 64), "independent");
        var primary = new SelectionPins("codex", ModelIds.Gpt62Sol, "high", SelectionPinMode.Hard);
        SelectionResult Plan(string host, SelectionAccountBinding account, string consumer = SelectionConsumers.Coding) =>
            Select(quota, request: new SelectionRequest
            {
                Consumer = consumer, IsExplicitPin = true, Host = new(host), Pins = primary, AccountBindings = [account]
            });

        foreach (var host in new[] { "host-a", "host-b" })
        {
            var wait = Plan(host, shared);
            Assert.Equal(SelectionOutcome.Wait, wait.Outcome);
            Assert.Equal(shared, wait.AccountQuota?.Binding);
            Assert.Equal(ModelIds.Gpt62Sol, wait.Route.Model);
        }
        Assert.True(Plan("host-a", shared, SelectionConsumers.ReviewAspect).ShouldLaunch);
        var selected = Plan("host-c", independent);
        Assert.True(selected.ShouldLaunch);
        Assert.Equal(independent, selected.AccountQuota?.Binding);
        Assert.Equal(now.AddMinutes(45), selected.AccountQuota?.ValidUntil);
        _clock.Advance(TimeSpan.FromMinutes(45));
        var stale = Plan("host-c", independent);
        Assert.Equal(SelectionOutcome.Wait, stale.Outcome);
        Assert.Equal(SelectionRules.AccountQuota, stale.Rule);
        Assert.Null(stale.AccountQuota?.ObservedAt);
    }

    [Fact]
    public void Strict_account_scope_does_not_borrow_provider_wide_or_other_account_readings()
    {
        var quota = NewService();
        var now = _clock.GetUtcNow().UtcDateTime;
        var fallback = ProviderAccountDigest.Create("codex", null);
        quota.IngestHostReading(Reading('a', 10, now) with { SubscriptionKey = fallback });
        var request = new SelectionRequest
        {
            IsExplicitPin = true, Pins = new("codex", ModelIds.Gpt62Sol, "high"),
            Continuation = new("codex", ModelIds.Gpt61Sol, "medium"), AccountBindings = []
        };
        foreach (var bindings in new IReadOnlyList<SelectionAccountBinding>[]
        {
            [],
            [new("codex", fallback, "invalid")],
            [new("codex", new string('b', 64), "missing")],
        })
        {
            var wait = Select(quota, request: request with { AccountBindings = bindings });
            Assert.Equal(SelectionOutcome.Wait, wait.Outcome);
            Assert.Equal(SelectionRules.AccountQuota, wait.Rule);
            Assert.Equal(new SelectionRoute("codex", ModelIds.Gpt61Sol, "medium"), wait.Route);
        }
    }

    [Theory]
    [InlineData(12d, 31d, 44, 46)]
    [InlineData(85d, 31d, 9, 11)]
    [InlineData(70d, 31d, 9, 11)]
    [InlineData(12d, null, 9, 11)]
    public void AFailedTryKeepsTheGoodReadingUntilItsOwnEnd(double week, double? fiveHours, int current, int missing)
    {
        var probes = new ClaudeProbes(this, week, fiveHours);
        probes.FailAt(8);

        AssertEvidence(9, QuotaRoutingEvidenceKind.CurrentAccount);
        AssertEvidence(current, QuotaRoutingEvidenceKind.CurrentAccount);
        AssertEvidence(missing, QuotaRoutingEvidenceKind.Missing);

        void AssertEvidence(int minute, QuotaRoutingEvidenceKind expected)
        {
            probes.MoveTo(minute);
            Assert.Equal(expected, probes.Quota.GetRoutingEvidence("claude").Kind);
            Assert.Equal(expected, probes.Quota.GetRoutingEvidence("claude", ClaudeProbes.Account).Kind);
        }
    }

    [Fact]
    public void TwoFailedTriesDoNotChangeTheGoodReading()
    {
        var probes = new ClaudeProbes(this, 12, 31);
        var good = Assert.Single(probes.Coordinator.Readings());
        var before = probes.Quota.GetRoutingEvidence("claude").Snapshot!;
        foreach (var minute in new[] { 8, 14 })
        {
            probes.FailAt(minute);
            var kept = Assert.Single(probes.Coordinator.Readings());
            Assert.Equal((good.ObservedAt, good.Error, good.HostId), (kept.ObservedAt, kept.Error, kept.HostId));
            Assert.Same(good.Windows, kept.Windows);
            Assert.Equal(probes.Start.AddMinutes(minute), kept.ProbeFailedAt);
            Assert.Equal("A claude host quota probe failed.", kept.ProbeError);
            var snapshot = probes.Quota.GetRoutingEvidence("claude").Snapshot!;
            Assert.Equal(before.FetchedAt, snapshot.FetchedAt);
            Assert.Equal(before.Windows, snapshot.Windows);
            Assert.Null(snapshot.Error);
            Assert.Equal(kept.ProbeFailedAt, snapshot.ProbeFailedAt);
        }
    }

    [Fact]
    public void AFailedTryWithoutAnEarlierReadingIsMissing()
    {
        var probes = new ClaudeProbes(this);
        probes.FailAt(0);
        Assert.NotNull(Assert.Single(probes.Coordinator.Readings()).Error);
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, probes.Quota.GetRoutingEvidence("claude").Kind);
    }

    [Fact]
    public async Task AReportedUsageLimitStopsTheProviderAtOnceAndOutlivesAFailedTryAndARestart()
    {
        var probes = new ClaudeProbes(this, 12, 31);
        probes.MoveTo(5);
        Assert.Equal(SelectionOutcome.Primary, SelectClaude(probes.Quota).Outcome);
        await probes.Quota.InvalidateForGroundTruthLimit("claude", "usage limit");
        AssertRefused(probes.Quota);

        probes.FailAt(8);
        AssertRefused(probes.Quota);
        var restarted = NewService();
        restarted.IngestHostReading(Assert.Single(probes.Coordinator.Readings()));
        AssertRefused(restarted);
        probes.MoveTo(11);
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, restarted.GetRoutingEvidence("claude").Kind);

        void AssertRefused(QuotaService quota)
        {
            Assert.True(quota.GetRoutingEvidence("claude").Snapshot!.Suspicious);
            Assert.False(SelectClaude(quota).ShouldLaunch);
        }
    }

    [Fact]
    public void AFailedTryAfterASuspiciousDropDoesNotConfirmTheDrop()
    {
        var service = NewService();
        var first = _clock.GetUtcNow().UtcDateTime.AddMinutes(-3);
        service.IngestHostReading(Reading('a', 90, first));
        var drop = Reading('a', 5, first.AddMinutes(1));
        service.IngestHostReading(drop);
        service.IngestHostReading(drop with { ProbeFailedAt = first.AddMinutes(2), ProbeError = "failed" });
        var snapshot = Assert.Single(service.GetCached().Snapshots);
        Assert.True(snapshot.Suspicious);
        Assert.Equal(90, Assert.Single(snapshot.Windows).UsedPct);
        Assert.Equal(first.AddMinutes(2), snapshot.ProbeFailedAt);
    }

    [Fact]
    public void RecoveryNamesTheLastReadingAndTheLastFailedTry()
    {
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 27, 2, 30, 0, TimeSpan.Zero));
        var probes = new ClaudeProbes(this, 12, 31);
        probes.FailAt(18);
        probes.MoveTo(46);
        var expired = Assert.Single(NewService(new NeverProbe("claude")).GetCached().Snapshots);
        Assert.Equal("A claude host quota probe failed.", expired.Error);
        Assert.Equal(probes.Start.AddMinutes(18), expired.ProbeFailedAt);
        Assert.Contains("The last Claude quota reading is from 02:30 UTC (week 12 %). The last try failed at 02:48 UTC on runner-01.",
            SelectClaude(probes.Quota).Reason);
    }

    [Fact]
    public void RecoveryWithoutAnyReadingNamesTheLastFailedTry()
    {
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 27, 2, 48, 0, TimeSpan.Zero));
        var probes = new ClaudeProbes(this);
        probes.FailAt(0);
        Assert.Contains("There is no Claude quota reading yet. The last try failed at 02:48 UTC on runner-01.",
            SelectClaude(probes.Quota).Reason);
    }

    private SelectionResult SelectClaude(QuotaService quota) => Select(quota, request: new SelectionRequest
    {
        Consumer = SelectionConsumers.OneShot("title"), IsExplicitPin = true,
        Pins = new SelectionPins("claude", "claude-opus-5-5", "low", SelectionPinMode.Hard)
    });

    /// <summary>Claude probes of runner-01, reported to the coordinator and synced into Studio.</summary>
    private sealed class ClaudeProbes
    {
        public static readonly string Account = new('a', 64);
        private static readonly HashSet<string> Hosts = ["runner-01"];
        private readonly HostQuotaIngestionTests _owner;

        public ClaudeProbes(HostQuotaIngestionTests owner, double? week = null, double? fiveHours = null)
        {
            _owner = owner;
            Start = owner._clock.GetUtcNow().UtcDateTime;
            Quota = owner.NewService();
            if (week is not null)
                Report([new("Current session (5h)", fiveHours, null, null), new("Weekly (all models)", week, null, null)], null);
        }

        public DateTime Start { get; }
        public HostQuotaCoordinator Coordinator { get; } = new();
        public QuotaService Quota { get; }

        public void MoveTo(int minute) => _owner._clock.SetUtcNow(new DateTimeOffset(Start.AddMinutes(minute)));

        public void FailAt(int minute)
        {
            MoveTo(minute);
            Report([], "Quota panel did not contain a parseable window.");
        }

        private void Report(IReadOnlyList<HostQuotaWindowDto> windows, string? error)
        {
            var now = _owner._clock.GetUtcNow().UtcDateTime;
            var claim = Coordinator.Claim("runner-01", new("instance", "claude", Account), now, true, Hosts);
            Assert.True(claim.Granted);
            Assert.True(Coordinator.Report("runner-01", new("instance", "claude", Account, claim.ProbeId!,
                now, null, null, windows, error), now, true));
            Quota.IngestHostReading(Assert.Single(Coordinator.Readings()));
        }
    }

    [Fact]
    public void MissingAccountEvidenceHasTheSameRecoveryForAHardPin()
    {
        var result = Select(NewService(), SelectionPinMode.Hard);
        Assert.Equal(SelectionOutcome.Refused, result.Outcome);
        Assert.Null(result.RetryAt);
        Assert.Contains("refresh", result.Reason);
    }

    [Fact]
    public void ARunReadingFromBeforeAFailedTryStillReplacesTheOlderGoodReading()
    {
        var coordinator = new HostQuotaCoordinator();
        var quota = NewService();
        var start = _clock.GetUtcNow().UtcDateTime;
        var request = new HostQuotaClaimRequest("instance", "codex", new string('a', 64));
        var hosts = new HashSet<string> { "host-a" };
        Report(start, 80, null);
        _clock.Advance(TimeSpan.FromMinutes(9));
        var failedAt = _clock.GetUtcNow().UtcDateTime;
        Report(failedAt, null, "Host quota probe failed.");
        var printedAt = failedAt.AddSeconds(-10);

        quota.IngestHostReading(coordinator.ObserveRun("host-a", "codex", request.SubscriptionKey, printedAt,
            [new("Weekly", 82, null, null)], failedAt)!);

        _clock.Advance(TimeSpan.FromMinutes(5));
        var snapshot = quota.GetRoutingEvidence("codex", request.SubscriptionKey).Snapshot!;
        Assert.Equal((printedAt, (DateTime?)failedAt), (snapshot.FetchedAt, snapshot.ProbeFailedAt));
        Assert.Equal(82, Assert.Single(snapshot.Windows).UsedPct);

        void Report(DateTime at, double? used, string? error)
        {
            var claim = coordinator.Claim("host-a", request, at, true, hosts);
            Assert.True(coordinator.Report("host-a", new("instance", "codex", request.SubscriptionKey, claim.ProbeId!,
                at, null, null, used is null ? [] : [new("Weekly", used, null, null)], error), at, true));
            quota.IngestHostReading(Assert.Single(coordinator.Readings()));
        }
    }

    [Fact]
    public void ALateRunReadingDoesNotReplaceANewerReadingLoadedFromDisk()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        NewService().IngestHostReading(Reading('a', 30, now));
        var restarted = NewService();

        restarted.IngestHostReading(Reading('a', 29, now.AddMinutes(-3)));

        var snapshot = Assert.Single(restarted.GetCached().Snapshots);
        Assert.Equal((now, false), (snapshot.FetchedAt, snapshot.Suspicious));
        Assert.Equal(30, Assert.Single(snapshot.Windows).UsedPct);
    }

    [Fact]
    public void ExplicitAccountSnapshotOverrideDoesNotUseProviderCacheEvidence()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var result = Select(NewService(), snapshotOverride: _ => new QuotaSnapshot
        {
            CliType = "codex", FetchedAt = now,
            SubscriptionKey = new string('a', 64),
            Windows = [new() { Label = "Weekly", UsedPct = 20 }]
        });
        Assert.Equal(SelectionOutcome.Primary, result.Outcome);
        Assert.Null(result.RetryAt);
    }

    [Fact]
    public void ProvidersWithoutHostSubscriptionQuotaDoNotRequireAccountEvidence()
    {
        var evidence = NewService().GetRoutingEvidence(CliTypes.Gemini);
        Assert.Equal(QuotaRoutingEvidenceKind.Unscoped, evidence.Kind);
        Assert.Null(evidence.Snapshot);
        Assert.Empty(evidence.Accounts);
    }

    private SelectionResult Select(QuotaService quota, SelectionPinMode pinMode = SelectionPinMode.Preference,
        Func<string?, QuotaSnapshot?>? snapshotOverride = null,
        SelectionRequest? request = null)
    {
        var service = new ModelSelectionService(quota,
            new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, _config),
            new CliQuotaFallbackService(_config, NullLogger<CliQuotaFallbackService>.Instance),
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, _config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _config),
            timeProvider: _clock);
        return service.Select(new ModelSelectionCall(request ?? new SelectionRequest
        {
            Consumer = SelectionConsumers.OneShot("title"),
            IsExplicitPin = true,
            Pins = new SelectionPins("codex", ModelIds.Gpt6Sol, "low", pinMode)
        }, "card-creation", Preview: true, SnapshotOverride: snapshotOverride)).Result;
    }

    private QuotaService NewService(IQuotaProbe? probe = null)
        => new(NullLogger<QuotaService>.Instance, [probe ?? new NeverProbe()], _config,
            new QuotaCacheStore(_config, NullLogger<QuotaCacheStore>.Instance), clock: _clock);

    private static HostQuotaReadingDto Reading(char key, double used, DateTime at)
        => new("codex", new string(key, 64), "host-a", at,
            "codex 0.150", "Plus", [new HostQuotaWindowDto("Weekly", used, null, null)], null);

    private sealed class NeverProbe(string cliType = "codex") : IQuotaProbe
    {
        public string CliType => cliType;
        public Task<QuotaSnapshot> ProbeAsync(CancellationToken ct)
            => throw new InvalidOperationException("Networked Studio started a provider CLI.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }
}
