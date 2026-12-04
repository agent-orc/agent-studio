using AgentStudio.Deploy;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ResultPushReplayTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 11, 29, 19, 27, 12, DateTimeKind.Utc);
    private const string Project = "Fleet project";
    private readonly string _path = Path.Combine(Path.GetTempPath(), "result-push-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Deploy_68_replay_shows_each_delivery_and_one_incident_until_exact_resolution()
    {
        var journal = new ResultPushJournal();
        var health = Health(journal);
        var first = Receipt("4413", Start, rejected: true);
        var second = Receipt("4426", Start.AddMinutes(7), rejected: true);
        var third = Receipt("4376", Start.AddMinutes(20).AddSeconds(8), rejected: true);

        journal.Record(_path, "AGT-4413", first, cursor: 1);
        var alert = Assert.Single(health.Snapshot(Project, Start)!.Alerts);
        Assert.Equal(first, alert.ResultPush);
        Assert.Contains("Deploy 68", alert.Detail);
        Assert.NotNull(alert.DeliveryId);

        for (var index = 0; index < 7; index++)
        {
            var at = Start.AddMinutes(index * 3 + 1);
            journal.Record(_path, $"AGT-pass-{index}", Receipt($"pass-{index}", at), cursor: index + 2);
        }
        Assert.Single(health.ResultPushEntries(Project, _path));
        journal.Record(_path, "AGT-4426", second, cursor: 9);
        var incident = Assert.Single(health.ResultPushEntries(Project, _path),
            entry => entry.Topic == ResultPushJournal.IncidentKind);
        Assert.Equal(second.AtUtc, incident.Ts);

        journal.Record(_path, "AGT-4376", third, cursor: 10);
        journal = new ResultPushJournal();
        health = Health(journal);
        journal.Record(_path, "AGT-4413", first, cursor: 1);
        journal.Record(_path, "AGT-4426", second);
        Assert.Equal(10, journal.Cursor(_path));
        var feed = health.ResultPushEntries(Project, _path).ToArray();
        Assert.Equal(4, feed.Length);
        var grouped = Assert.Single(feed, entry => entry.Topic == ResultPushJournal.IncidentKind);
        Assert.Equal(incident.IncidentId, grouped.IncidentId);
        Assert.Contains("3 affected attempts, 3 unresolved deliveries", grouped.Reasoning);

        var verified = first with
        {
            AtUtc = Start.AddMinutes(21), Custody = ResultPushCustody.IntendedRefVerified,
            Refusal = null, ExitCode = null,
        };
        journal.Record(_path, "AGT-4413", verified with { LocalSha = new string('b', 40) });
        journal.Record(_path, "AGT-4413", verified with { Remote = "mirror.test/owner/repo" });
        Assert.Equal(4, health.Snapshot(Project, verified.AtUtc)!.Alerts.Count);
        journal.Record(_path, "AGT-4413", verified);
        Assert.Equal(3, health.Snapshot(Project, verified.AtUtc)!.Alerts.Count);

        var pending = journal.Project(_path).Deliveries.Where(delivery => delivery.IsOpen).ToArray();
        Assert.Equal(2, pending.Length);
        foreach (var delivery in pending)
            Assert.True(journal.DisposeDelivery(_path, delivery.Id, "operator", "Retained work archived.",
                Start.AddMinutes(22)));
        health = Health(new ResultPushJournal());
        Assert.Empty(health.Snapshot(Project, Start.AddMinutes(23))!.Alerts);
        var closed = Assert.Single(health.ResultPushEntries(Project, _path),
            entry => entry.Topic == ResultPushJournal.IncidentKind);
        Assert.Equal(incident.IncidentId, closed.IncidentId);
        Assert.Equal(OrchestratorLogKinds.Observation, closed.Kind);
    }

    [Fact]
    public void Dispositions_resolve_ahead_of_clock_rejections_and_close_the_incident_on_replay()
    {
        var journal = new ResultPushJournal();
        var first = Receipt("one", Start.AddMinutes(1), rejected: true);
        var second = Receipt("two", Start.AddMinutes(2), rejected: true);
        journal.Record(_path, "one", first);
        journal.Record(_path, "two", second);
        var before = journal.Project(_path);
        var incident = Assert.Single(before.Incidents);
        foreach (var delivery in before.Deliveries)
            Assert.True(journal.DisposeDelivery(_path, delivery.Id, "operator", "Archived.", Start));

        journal = new ResultPushJournal();
        var after = journal.Project(_path);
        Assert.Collection(after.Deliveries,
            delivery => Assert.Equal(first.AtUtc, delivery.ResolvedAtUtc),
            delivery => Assert.Equal(second.AtUtc, delivery.ResolvedAtUtc));
        var closed = Assert.Single(after.Incidents);
        Assert.Equal(incident.Id, closed.Id);
        Assert.Equal(second.AtUtc, closed.ClosedAtUtc);
        Assert.True(journal.DisposeDelivery(_path, before.Deliveries[0].Id, "operator", "Retry.", Start));
        Assert.Equal("Disposition by operator. Archived.", journal.Project(_path).Deliveries[0].Resolution);
    }

    [Fact]
    public void Later_verification_with_an_earlier_timestamp_resolves_only_the_matching_delivery()
    {
        var journal = new ResultPushJournal();
        var first = Receipt("one", Start.AddMinutes(1), rejected: true);
        var second = Receipt("two", Start.AddMinutes(2), rejected: true);
        var earlierVerification = Receipt("two", Start.AddMinutes(-1));
        journal.Record(_path, "two", earlierVerification, cursor: 1);
        journal.Record(_path, "one", first, cursor: 2);
        journal.Record(_path, "two", second, cursor: 3);
        journal.Record(_path, "two", earlierVerification, cursor: 4);
        journal.Record(_path, "one", Receipt("one", Start), cursor: 5);

        var replayed = new ResultPushJournal().Project(_path);
        Assert.Equal(first.AtUtc, replayed.Deliveries.Single(delivery => delivery.TaskKey == "one").ResolvedAtUtc);
        Assert.True(replayed.Deliveries.Single(delivery => delivery.TaskKey == "two").IsOpen);
        var incident = Assert.Single(replayed.Incidents);
        Assert.Null(incident.ClosedAtUtc);

        journal.Record(_path, "two", Receipt("two", Start), cursor: 6);
        replayed = new ResultPushJournal().Project(_path);
        Assert.All(replayed.Deliveries, delivery => Assert.False(delivery.IsOpen));
        var closed = Assert.Single(replayed.Incidents);
        Assert.Equal(incident.Id, closed.Id);
        Assert.Equal(second.AtUtc, closed.ClosedAtUtc);
    }

    [Fact]
    public void Distinct_attempts_must_share_the_repository_and_remote_within_ten_minutes()
    {
        var journal = new ResultPushJournal();
        var first = Receipt("one", Start, rejected: true);
        journal.Record(_path, "one", first);
        journal.Record(_path, "one", first with { Ref = first.Ref + "-second", AtUtc = Start.AddSeconds(2) });
        journal.Record(_path, "two", Receipt("two", Start.AddMinutes(1), rejected: true) with { Remote = "mirror.test/owner/repo" });
        journal.Record(_path, "three", Receipt("three", Start.AddMinutes(2), rejected: true) with { Repository = "git.test/owner/other" });
        journal.Record(_path, "four", Receipt("four", Start.AddMinutes(11), rejected: true));
        Assert.Empty(journal.Project(_path).Incidents);

        journal.Record(_path, "five", Receipt("five", Start.AddMinutes(21), rejected: true));
        var incident = Assert.Single(journal.Project(_path).Incidents);
        Assert.Equal(Start.AddMinutes(21), incident.OpenedAtUtc);
    }

    private static ResultPushReceipt Receipt(string attempt, DateTime at, bool rejected = false) =>
        new(attempt, "git.test/owner/repo", "git.test/owner/repo", $"refs/heads/runner/{attempt}",
            new string('a', 40), at,
            rejected ? ResultPushCustody.LocalWorktreeRetained : ResultPushCustody.IntendedRefVerified,
            rejected ? ResultPushRefusal.RemoteRejected : null, rejected ? 1 : null);

    private PipelineHealthService Health(ResultPushJournal journal)
    {
        Directory.CreateDirectory(_path);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _path,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _path,
        }).Build();
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var deploy = new DeployStore(configuration);
        deploy.SaveDeployments(Project, [
            new DeploymentRecord
            {
                Id = "deployment-68", JobId = "Deploy 68", ReleaseId = "release-68", EnvironmentId = "stage",
                State = DeploymentStates.Succeeded, Trigger = "operator", DeployStep = DeployStepNames.StartContainer,
                FinishedAtUtc = Start.AddMinutes(-35),
            },
        ]);
        return new PipelineHealthService(new PipelineHealthDetector(), scanner,
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            new OrchestratorLog(NullLogger<OrchestratorLog>.Instance),
            NullLogger<PipelineHealthService>.Instance,
            resultPushes: journal, configuration: configuration, deployments: deploy);
    }

    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }
}
