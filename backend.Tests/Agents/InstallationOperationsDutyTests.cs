using AgentStudio.Management;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: historic snapshots and comparisons use explicit UTC intervals.
public sealed class InstallationOperationsDutyTests
{
    private static readonly DateTime Start = new(2026, 11, 23, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void DisconnectedExecutorRemainsExpectedWhileProofOfRetirementRemovesFutureIntervals()
    {
        var hosts = new WardenHosts(Start.AddMinutes(2), true, true,
            [new("host", [Executor("stale")])], [], new(), 90, 65536, 10);
        var first = Receipt(hosts);
        var retired = hosts with
        {
            ObservedAtUtc = Start.AddMinutes(15),
            Hosts = [new("host", [Executor("stale") with { Retired = true }])],
        };
        var period = new MeasurementPeriod(Start, Start.AddMinutes(30), Start.AddMinutes(30));
        var input = InstallationOperationsDuty.HostInput(period, [first], retired, Start);
        var result = InstallationMeasurements.Evaluate(InstallationMeasurements.HostCoverage, period, period.EndUtc, input);

        Assert.Equal(1, result.Denominator);
        Assert.Equal(1, result.Sample);
        Assert.Equal(0m, result.Value);
        Assert.Equal("missed", result.Status);
    }

    [Fact]
    public void MissingIntervalIsUnknownAndStaleCapabilityWithFreshHeartbeatRemainsAMeasuredMiss()
    {
        var period = new MeasurementPeriod(Start, Start.AddMinutes(30), Start.AddMinutes(30));
        var data = new WardenHosts(Start.AddMinutes(16), true, true,
            [new("host", [Executor("fresh") with { Capability = "stale" }])], [], new(), 90, 65536, 10);
        var input = InstallationOperationsDuty.HostInput(period, [], data, Start);
        Assert.Equal(2, input.Population);
        Assert.Equal(1, input.Sample);
        Assert.Equal(0m, input.Value);
        Assert.False(input.SourceComplete);
    }

    [Fact]
    public void MissingRegisteredExecutorLeavesHostIntervalUnknown()
    {
        var first = new WardenHosts(Start.AddMinutes(2), true, true,
            [new("host", [Executor("fresh"), Executor("fresh") with { Id = "review" }])],
            [], new(), 90, 65536, 10);
        var partial = first with
        {
            ObservedAtUtc = Start.AddMinutes(17),
            Hosts = [new("host", [Executor("fresh")])],
        };
        var period = new MeasurementPeriod(Start, Start.AddMinutes(30), Start.AddMinutes(30));
        var input = InstallationOperationsDuty.HostInput(period, [Receipt(first)], partial, Start);
        var result = InstallationMeasurements.Evaluate(InstallationMeasurements.HostCoverage, period, period.EndUtc, input);

        Assert.Equal(2, result.Denominator);
        Assert.Equal(1, result.Numerator);
        Assert.Equal(1, result.Sample);
        Assert.Equal(1, result.Missing);
        Assert.Equal("unknown", result.Status);
    }

    [Fact]
    public void OnlySuccessfulIsolatedDataAndKeyRecoveryClosesDrillProof()
    {
        var copy = new BackupAssuranceProof("copy", "archive", "off-host-copy", Start, true, false, false, false);
        var partialDrill = copy with { Id = "partial", Kind = "isolated-restore", Isolated = true, DataRecovered = true };

        var missing = InstallationOperationsSources.LastProof(new(true, [copy, partialDrill]),
            Start.AddDays(1), "isolated-restore", 720);
        var unavailable = InstallationOperationsSources.LastProof(new(false, [copy, partialDrill]),
            Start.AddDays(1), "isolated-restore", 720);
        Assert.Equal("none", missing.State);
        Assert.Equal("unknown", unavailable.State);
        Assert.Null(missing.VerifiedAtUtc);

        var complete = partialDrill with { Id = "complete", KeysRecovered = true };
        var cutoff = Start.AddDays(31);
        var old = InstallationOperationsSources.LastProof(new(true, [copy, complete]), cutoff, "isolated-restore", 720);
        var data = new WardenSecurityBackup(cutoff, true, true,
            [new("critical", "critical", "Security officer", Start, Start.AddDays(1), true)],
            0, 0, missing, old, Start, Start, 12, new(0, 0, 0, false));
        var goals = InstallationOperationsDuty.SecurityGoals(MeasurementPeriod.DayEnding(cutoff), cutoff, data);
        Assert.Equal("missed", goals[0].Status);
        Assert.Equal(1m, goals[0].Value);
        Assert.Equal("missed", goals[1].Status);
        Assert.Equal(31m, goals[1].Value);
        Assert.Equal("unknown", InstallationOperationsDuty.SecurityGoals(MeasurementPeriod.DayEnding(cutoff), cutoff,
            data with { RestoreDrill = unavailable })[1].Status);
    }

    [Fact]
    public void HandoffUsesOneEpisodePerHostAndSurvivesAnUnavailableRead()
    {
        var row = Executor("stale") with { Disk = "critical", Memory = "pressure" };
        var start = new WardenHosts(Start, true, true, [new("host", [row])],
            [new("host", "lease-private", "coding", Start, null, null, "lease-expired")], new(), 90, 65536, 10);
        var open = InstallationOperationsDuty.HostHandoffs(start, []);
        var handoff = Assert.Single(open);
        var fact = InstallationWardenHandoffs.Project(handoff);
        Assert.Null(fact.Project);
        Assert.DoesNotContain("lease-private", fact.Reason);
        Assert.Contains("disk pressure", fact.Reason);
        Assert.Contains("memory pressure", fact.Reason);

        var missing = InstallationOperationsDuty.HostHandoffs(start with { RegistryRead = false, Hosts = [], Stalls = [] }, open);
        Assert.Equal(handoff, Assert.Single(missing));
        var healthy = start with { Hosts = [new("host", [Executor("fresh")])], Stalls = [] };
        Assert.Empty(InstallationOperationsDuty.HostHandoffs(healthy, missing));
        var recurrence = Assert.Single(InstallationOperationsDuty.HostHandoffs(start with { ObservedAtUtc = Start.AddHours(1) }, []));
        Assert.NotEqual(fact.Key, InstallationWardenHandoffs.Project(recurrence).Key);
        Assert.Empty(OperatorAttention.Project([fact], new(false, _ => true)).Items);
        Assert.False(Assert.Single(OperatorAttention.Project([fact], OperatorDecisionReader.Everything).Items).IsDecision);
    }

    private static WardenExecutor Executor(string heartbeat) => new(
        "executor", Start.AddDays(-1), false, Start, heartbeat, "fresh", Start, Start.AddMinutes(10),
        "healthy", [], Start, 40, 0, "healthy", 0.2, 1, false);

    private static TeamMemberOccurrenceReceipt Receipt(WardenHosts facts)
    {
        var period = new MeasurementPeriod(Start, Start.AddMinutes(15), Start);
        return new("receipt", "scope", "operations-warden", "operations-warden", "1", Start, facts.ObservedAtUtc,
            "completed", "fact-only", [], null)
        {
            InstallationDuty = new("hosts", "principal", period, "interval", "covered", [], period.EndUtc, [], [])
            { Hosts = facts },
        };
    }
}
