using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.TaskServer.Tests;

public sealed class HostQuotaCoordinatorTests
{
    private const string AccountOne = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string AccountTwo = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly DateTime Now = new(2026, 11, 1, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FailedProbeKeepsItsSubscriptionsLastGoodReadingAndHostZone()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a" };
        var first = coordinator.Claim("host-a", new("i-a", "codex", AccountOne), Now, true, hosts);
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, first.ProbeId!,
            Now, "0.150.0", "Plus", [new("Weekly", 30, Now.AddDays(1), "9:49 PM on 27 Nov")],
            null, "Europe/Berlin"), Now, true));
        var later = Now.AddMinutes(11);
        var next = coordinator.Claim("host-a", new("i-a", "codex", AccountOne), later, true, hosts);
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, next.ProbeId!,
            later, null, null, [], "Host quota probe failed.", "UTC"), later, true));
        var reading = Assert.Single(coordinator.Readings());
        Assert.Equal("Europe/Berlin", reading.HostTimeZone);
        Assert.Equal(Now, reading.ObservedAt);
        Assert.Equal(later, reading.ProbeFailedAt);
        Assert.Equal(30, Assert.Single(reading.Windows).UsedPct);
        Assert.Null(reading.Error);
        Assert.Equal("A codex host quota probe failed.", reading.ProbeError);
        Assert.Equal("host-a", reading.ProbeFailedHostId);
    }

    [Fact]
    public void ChangedAccountDiscardsItsOutstandingProbeAndReleasesItsLease()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a", "host-b" };
        var fallback = ProviderAccountDigest.Create("codex", null);
        var request = new HostQuotaClaimRequest("i-a", "codex", fallback);
        var claim = coordinator.Claim("host-a", request, Now, true, hosts, AccountOne);
        Assert.True(claim.Granted);
        Assert.False(coordinator.Report("host-a", new("i-a", "codex", fallback, claim.ProbeId!,
            Now, null, null, [new("Weekly", 30, null, null)], null), Now, true, fallback));
        Assert.Empty(coordinator.Readings());
        Assert.True(coordinator.Claim("host-b", request with { InstanceId = "i-b" }, Now, true,
            hosts, AccountOne).Granted);
    }

    [Fact]
    public void FiveHealthyHostsShareOneProbePerRefresh()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = Enumerable.Range(1, 5).Select(i => "host-" + i).ToHashSet();
        var claims = hosts.Select(host => (Host: host, Claim: coordinator.Claim(host,
            new("instance-" + host, "codex", AccountOne), Now, true, hosts))).ToArray();
        var granted = Assert.Single(claims, item => item.Claim.Granted);
        Assert.All(claims.Where(item => !item.Claim.Granted), item => Assert.Null(item.Claim.ProbeId));
        Assert.True(coordinator.Report(granted.Host, new(
            "instance-" + granted.Host, "codex", AccountOne, granted.Claim.ProbeId!,
            Now.AddSeconds(20), null, "Plus", [new("Weekly", 18, null, null)], null),
            Now.AddSeconds(20), true));
        Assert.All(hosts, host => Assert.False(coordinator.Claim(host,
            new("instance-" + host, "codex", AccountOne), Now.AddMinutes(7), true, hosts).Granted));
        Assert.Single(coordinator.Readings());
        Assert.True(coordinator.Claim("host-2", new("instance-host-2", "codex", AccountOne),
            Now.AddMinutes(11), true, hosts).Granted);
    }

    [Fact]
    public void RefreshClaimOpensAtExactly450Seconds()
    {
        var (coordinator, request, hosts) = SeedReading();
        var opensAt = Now.AddSeconds(450);

        var early = coordinator.Claim("host-a", request, opensAt.AddSeconds(-1), true, hosts);
        Assert.False(early.Granted);
        Assert.Equal("Subscription reading is fresh.", early.Reason);
        Assert.Equal(opensAt, early.NextAt);
        Assert.NotNull(early.Reading);

        Assert.True(coordinator.Claim("host-a", request, opensAt, true, hosts).Granted);
    }

    [Fact]
    public void AdmissionKeepsTheOldReadingWhileAnEarlyProbeHoldsTheLease()
    {
        var (coordinator, request, hosts) = SeedReading();
        var start = Now.AddSeconds(520);
        Assert.True(coordinator.Claim("host-a", request, start, true, hosts).Granted);

        var beforeExpiry = Now.AddSeconds(599);
        var other = coordinator.Claim("host-b", request with { InstanceId = "i-b" }, beforeExpiry, true, hosts);
        Assert.False(other.Granted);
        Assert.Equal("Another host is probing this subscription.", other.Reason);
        Assert.Equal(start.AddSeconds(90), other.NextAt);

        var reading = Assert.Single(coordinator.Readings());
        Assert.Equal(Now, reading.ObservedAt);
        Assert.True(HostQuotaCoordinator.IsFreshForAdmission(reading.ObservedAt, reading.Error,
            beforeExpiry, TimeSpan.FromSeconds(600)));
        Assert.False(HostQuotaCoordinator.IsFreshForAdmission(reading.ObservedAt, reading.Error,
            beforeExpiry.AddSeconds(1), TimeSpan.FromSeconds(600)));
    }

    private static (HostQuotaCoordinator Coordinator, HostQuotaClaimRequest Request, HashSet<string> Hosts) SeedReading()
    {
        var coordinator = new HostQuotaCoordinator();
        var request = new HostQuotaClaimRequest("i-a", "codex", AccountOne);
        var hosts = new HashSet<string> { "host-a", "host-b" };
        var initial = coordinator.Claim("host-a", request, Now, true, hosts);
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, initial.ProbeId!,
            Now, null, null, [new("Weekly", 18, null, null)], null), Now, true));
        return (coordinator, request, hosts);
    }

    [Fact]
    public void AnotherHostTakesOverAfterOwnerStopsOrSignInFails()
    {
        var coordinator = new HostQuotaCoordinator();
        var both = new HashSet<string> { "host-a", "host-b" };
        var initial = coordinator.Claim("host-a", new("instance-a", "claude", AccountOne), Now, true, both);
        Assert.True(initial.Granted);
        Assert.True(coordinator.Claim("host-b", new("instance-b", "claude", AccountOne),
            Now.AddSeconds(5), true, new HashSet<string> { "host-b" }).Granted);

        var failed = new HostQuotaCoordinator();
        var first = failed.Claim("host-a", new("instance-a", "claude", AccountOne), Now, true, both);
        Assert.True(failed.Report("host-a", new("instance-a", "claude", AccountOne,
            first.ProbeId!, Now.AddSeconds(4), null, null, [], "Sign-in failed"),
            Now.AddSeconds(4), true));
        Assert.False(failed.Claim("host-a", new("instance-a", "claude", AccountOne),
            Now.AddSeconds(5), true, both).Granted);
        Assert.True(failed.Claim("host-b", new("instance-b", "claude", AccountOne),
            Now.AddSeconds(5), true, both).Granted);
    }

    [Fact]
    public void SeparateAccountDigestsNeverShareAProbeOrReading()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a", "host-b" };
        var first = coordinator.Claim("host-a", new("i-a", "codex", AccountOne), Now, true, hosts);
        var second = coordinator.Claim("host-b", new("i-b", "codex", AccountTwo), Now, true, hosts);
        Assert.True(first.Granted);
        Assert.True(second.Granted);
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne,
            first.ProbeId!, Now, null, "Plus", [new("Weekly", 18, null, null)], null), Now, true));
        Assert.True(coordinator.Report("host-b", new("i-b", "codex", AccountTwo,
            second.ProbeId!, Now, null, "Pro", [new("Weekly", 80, null, null)], null), Now, true));
        Assert.Equal(2, coordinator.Readings().Count);
        Assert.Equal(18, coordinator.Readings().Single(r => r.SubscriptionKey == AccountOne).Windows[0].UsedPct);
        Assert.Equal(80, coordinator.Readings().Single(r => r.SubscriptionKey == AccountTwo).Windows[0].UsedPct);
    }

    [Fact]
    public void HostWithoutProviderCapabilityCannotClaimOrReport()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a" };
        Assert.False(coordinator.Claim("host-a", new("i-a", "claude", AccountOne),
            Now, false, hosts).Granted);
        var claim = coordinator.Claim("host-a", new("i-a", "claude", AccountOne),
            Now, true, hosts);
        Assert.False(coordinator.Report("host-a", new("i-a", "claude", AccountOne,
            claim.ProbeId!, Now, null, null, [new("Weekly", 20, null, null)], null),
            Now, false));
        Assert.Empty(coordinator.Readings());
    }

    [Fact]
    public void ReportRejectsClearEmailInParsedFields()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a" };
        var claim = coordinator.Claim("host-a", new("i-a", "codex", AccountOne),
            Now, true, hosts);
        var email = "person" + "@" + "example.test";
        Assert.False(coordinator.Report("host-a", new("i-a", "codex", AccountOne,
            claim.ProbeId!, Now, null, email, [new("Weekly", 18, null, null)], null),
            Now, true));
        Assert.Empty(coordinator.Readings());
    }

    [Fact]
    public void ReportAcceptsIanaTimezoneInResetLabel()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a" };
        var claim = coordinator.Claim("host-a", new("i-a", "claude", AccountOne), Now, true, hosts);
        Assert.True(coordinator.Report("host-a", new("i-a", "claude", AccountOne,
            claim.ProbeId!, Now, null, null,
            [new("Current session (5h)", 25, null, "3:40am (America/New_York)")], null),
            Now, true));
        Assert.Single(coordinator.Readings());
    }

    [Theory]
    [InlineData(new[] { 12d, 31d }, 600, false, 2700)]
    [InlineData(new[] { 69.9d }, 600, false, 2700)]
    [InlineData(new[] { 70d }, 600, false, 600)]
    [InlineData(new[] { 12d, 85d }, 600, false, 600)]
    [InlineData(new[] { 12d, double.NaN }, 600, false, 600)]
    [InlineData(new double[0], 600, false, 600)]
    [InlineData(new[] { 12d }, 600, true, 600)]
    [InlineData(new[] { 12d }, 3600, false, 3600)]
    public void AdmissionTimeDependsOnEveryWindow(double[] used, int ttlSeconds, bool suspicious, int expectedSeconds)
        => Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), HostQuotaCoordinator.AdmissionTtl(
            used.Select(value => (double?)value), TimeSpan.FromSeconds(ttlSeconds), suspicious));

    [Fact]
    public void AWindowWithoutAPercentageKeepsTheConfiguredTime()
        => Assert.Equal(TimeSpan.FromSeconds(600),
            HostQuotaCoordinator.AdmissionTtl([12, null], TimeSpan.FromSeconds(600)));

    [Fact]
    public void ReadingTextNamesTheWeekFirstAndKeepsUnknownValuesVisible()
    {
        HostQuotaWindowDto[] windows = [new("Current session (5h)", null, null, null),
            new("Spark Weekly", 3, null, null), new("Weekly (Fable)", 7.5, null, null), new("Weekly (all models)", 12, null, null)];
        Assert.Equal("week (Fable) 7.5 %, week 12 %, five hours unknown, Spark Weekly 3 %", HostQuotaText.Windows(windows));
        Assert.Equal("week 12 %", HostQuotaText.Headline(windows));
        Assert.Equal("five hours unknown", HostQuotaText.Headline([windows[0]]));
    }

    [Fact]
    public void ANewerRunReadingReplacesTheStoredOneAndDelaysTheNextProbe()
    {
        var (coordinator, request, hosts) = SeedReading();
        var at = Now.AddMinutes(5);

        Assert.NotNull(Observe(coordinator, "host-b", at, 21, at.AddSeconds(3)));

        var reading = Assert.Single(coordinator.Readings());
        Assert.Equal((at, "host-b", 21d), (reading.ObservedAt, reading.HostId, Assert.Single(reading.Windows).UsedPct));
        var claim = coordinator.Claim("host-a", request, at.AddSeconds(449), true, hosts);
        Assert.Equal((false, "Subscription reading is fresh.", (DateTime?)at.AddSeconds(450)),
            (claim.Granted, claim.Reason, claim.NextAt));
        Assert.True(coordinator.Claim("host-a", request, at.AddSeconds(450), true, hosts).Granted);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(60, 721)]
    [InlineData(121, 60)]
    public void ARunReadingThatIsNotNewerOrOutsideTheTimeLimitsIsIgnored(int observedSeconds, int nowSeconds)
    {
        var (coordinator, _, _) = SeedReading();
        Assert.Null(Observe(coordinator, "host-a", Now.AddSeconds(observedSeconds), 50, Now.AddSeconds(nowSeconds)));
        Assert.Equal(18, Assert.Single(Assert.Single(coordinator.Readings()).Windows).UsedPct);
    }

    [Theory]
    [InlineData(-600, true)]
    [InlineData(-660, false)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void ARunReadingCountsFromTenMinutesPastToOneMinuteAhead(int seconds, bool accepted)
        => Assert.Equal(accepted, Observe(new(), "host-a", Now.AddSeconds(seconds), 20, Now) is not null);

    [Theory]
    [InlineData("owner@example.test", 20)]
    [InlineData("Weekly", -1)]
    [InlineData("Weekly", 1001)]
    public void ARunReadingPassesTheChecksOfAReport(string label, double used)
    {
        var coordinator = new HostQuotaCoordinator();
        Assert.Null(coordinator.ObserveRun("host-a", "codex", AccountOne, Now, [new(label, used, null, null)], Now));
        Assert.Null(coordinator.ObserveRun("host-a", "codex", AccountOne, Now, [], Now));
        Assert.Empty(coordinator.Readings());
    }

    [Theory]
    [InlineData(10, 21)]
    [InlineData(30, 25)]
    public void ARunningLeaseCanStillReportAndTheNewestReadingStays(int reportSeconds, double expected)
    {
        var (coordinator, request, hosts) = SeedReading();
        var start = Now.AddSeconds(460);
        var claim = coordinator.Claim("host-a", request, start, true, hosts);
        Assert.NotNull(Observe(coordinator, "host-b", start.AddSeconds(20), 21, start.AddSeconds(20)));

        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, claim.ProbeId!,
            start.AddSeconds(reportSeconds), null, null, [new("Weekly", 25, null, null)], null),
            start.AddSeconds(30), true));

        Assert.Equal(expected, Assert.Single(Assert.Single(coordinator.Readings()).Windows).UsedPct);
    }

    [Fact]
    public void AFailedProbeBeforeARunReadingDoesNotMarkIt()
    {
        var (coordinator, request, hosts) = SeedReading();
        var start = Now.AddSeconds(460);
        var claim = coordinator.Claim("host-a", request, start, true, hosts);
        Observe(coordinator, "host-b", start.AddSeconds(20), 21, start.AddSeconds(20));

        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, claim.ProbeId!,
            start.AddSeconds(10), null, null, [], "Host quota probe failed."), start.AddSeconds(30), true));

        Assert.Null(Assert.Single(coordinator.Readings()).ProbeFailedAt);
    }

    [Theory]
    [InlineData("host-a", "1.0")]
    [InlineData("host-b", null)]
    public void ARunReadingKeepsThePlanAndOnlyItsOwnHostsVersion(string runner, string? version)
    {
        var coordinator = new HostQuotaCoordinator();
        var claim = coordinator.Claim("host-a", new("i-a", "codex", AccountOne), Now, true, new HashSet<string> { "host-a" });
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, claim.ProbeId!, Now, "1.0", "Plus",
            [new("Weekly", 18, null, null)], null), Now, true));

        var reading = Observe(coordinator, runner, Now.AddSeconds(5), 20, Now.AddSeconds(5))!;

        Assert.Equal(("Plus", version), (reading.Plan, reading.CliVersion));
    }

    [Fact]
    public void ARunReadingReplacesAFailureWithoutAGoodReadingAndKeepsTheLaterFailedTry()
    {
        var coordinator = new HostQuotaCoordinator();
        var claim = coordinator.Claim("host-a", new("i-a", "codex", AccountOne), Now, true, new HashSet<string> { "host-a" });
        Assert.True(coordinator.Report("host-a", new("i-a", "codex", AccountOne, claim.ProbeId!, Now, null, null,
            [], "Host quota probe failed."), Now, true));

        var reading = Observe(coordinator, "host-b", Now.AddSeconds(-5), 20, Now)!;

        Assert.Null(reading.Error);
        Assert.Equal((Now, "host-a"), (reading.ProbeFailedAt, reading.ProbeFailedHostId));
    }

    [Fact]
    public void TheLastClaimKeyFollowsTheRunnerAndProvider()
    {
        var coordinator = new HostQuotaCoordinator();
        var hosts = new HashSet<string> { "host-a" };
        Assert.Null(coordinator.LastClaimKey("host-a", "claude"));
        coordinator.Claim("host-a", new("i-a", "claude", AccountOne), Now, true, hosts);
        coordinator.Claim("host-a", new("i-a", "claude", AccountTwo), Now, false, hosts);
        coordinator.Claim("host-a", new("i-a", "claude", "invalid"), Now, true, hosts);
        Assert.Equal(AccountTwo, coordinator.LastClaimKey("host-a", "claude"));
        Assert.Null(coordinator.LastClaimKey("host-a", "codex"));
        Assert.Null(coordinator.LastClaimKey("host-b", "claude"));
    }

    private static HostQuotaReadingDto? Observe(HostQuotaCoordinator coordinator, string runner, DateTime at,
        double used, DateTime now)
        => coordinator.ObserveRun(runner, "codex", AccountOne, at, [new("Weekly", used, null, null)], now);
}
