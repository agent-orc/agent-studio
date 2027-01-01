using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DepartmentReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 3, "department-status-invalid")]
    [InlineData("unknown", 3, "department-status-invalid")]
    [InlineData("good", 0, "department-figures-invalid")]
    [InlineData("good", 2, "department-figures-invalid")]
    [InlineData("good", 6, "department-figures-invalid")]
    [InlineData("watch", 3, null)]
    [InlineData("bad", 5, null)]
    public void Department_completion_requires_status_and_three_to_five_figures(string? status, int count,
        string? error)
    {
        var descriptor = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor;
        var activation = new TeamMemberActivationV1("quality-lead", "catalogue", "active", 1,
            descriptor.Revision, "digest", descriptor, new(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.UtcDateTime, "owner", Now.UtcDateTime, null, null, []);
        var grounds = new TeamMemberGroundsV1(1, "key", "quality-lead", "quality-lead", "main",
            descriptor.Revision, "digest", [], []) { ReportTemplate = DepartmentReport.Template };
        var figures = Figures(5).Select(figure =>
            new TeamMemberFigureDraft(figure.Name, figure.Value, figure.Unit, figure.Source)).ToArray();
        var response = new TeamMemberOccurrenceResponseV1([])
        {
            Status = status, StatusReason = "Checks are stable.",
            Figures = count == 0 ? null : Enumerable.Range(0, count).Select(i =>
                figures[0] with { Name = "figure-" + i }).ToArray(),
        };

        Assert.Equal(error, TeamMemberOutputValidator.Validate(response, grounds, activation, [], [], [], Now.UtcDateTime));
        Assert.Equal("department-status-invalid", TeamMemberOutputValidator.Validate(
            response with { Status = "good", StatusReason = null }, grounds, activation, [], [], [], Now.UtcDateTime));
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(8, 8)]
    public void Weekly_trend_uses_the_nearest_prior_sample_for_the_same_figure(int priorDay, int expectedDay)
    {
        var store = new TeamMemberReportStore((string?)null);
        Assert.All(store.SaveCompleted("main", Report("first", "one", Now.AddDays(-12), 1)).Figures!,
            figure => Assert.Null(figure.Trend));
        store.SaveCompleted("main", Report("nearest", "one", Now.AddDays(-priorDay), 3));
        store.SaveCompleted("main", Report("later", "one", Now.AddDays(-5), 10));
        store.SaveCompleted("main", Report("other-team-member", "two", Now.AddDays(-7), 12));
        var report = store.SaveCompleted("main", Report("current", "one", Now, 5));
        Assert.All(report.Figures!, figure => Assert.Equal(
            new TeamMemberFigureTrend("up", 3, Now.AddDays(-expectedDay)), figure.Trend));

        Assert.Equal(report, store.SaveCompleted("main", Report("current", "one", Now, 25)));
        Assert.Equal(4, store.ReadSeries("main", "one", new("Latency", null, Now.AddDays(-20), Now)).Points.Count);
    }

    [Fact]
    public void Old_values_survive_restart_and_range_limit_is_applied_after_granularity()
    {
        var clock = new FakeTimeProvider(Now);
        var directory = Directory.CreateTempSubdirectory("department-figures-");
        try
        {
            var store = new TeamMemberReportStore(directory.FullName);
            store.SaveCompleted("main", Report("old", "one", clock.GetUtcNow(), 1));
            clock.Advance(TimeSpan.FromDays(450));
            var reopened = new TeamMemberReportStore(directory.FullName);
            var old = reopened.ReadSeries("main", "one",
                new("Latency", null, clock.GetUtcNow().AddDays(-451), clock.GetUtcNow()));
            Assert.Equal(Now, Assert.Single(old.Points).At);
            Assert.Equal("case:checks", Assert.IsType<TeamMemberFigure>(old.Points[0].Data).Source);

            var many = new TeamMemberReportStore((string?)null);
            for (var index = 0; index < 510; index++)
                many.SaveCompleted("main", Report("run-" + index, "one", Now.AddHours(index), index));
            var query = new TeamMemberHistoryQuery("Latency", null, Now, clock.GetUtcNow());
            var raw = many.ReadSeries("main", "one", query);
            Assert.True(raw.Truncated);
            Assert.Equal(500, raw.Points.Count);
            Assert.Equal(Now.AddHours(10), raw.Points[0].At);
            var coarse = many.ReadSeries("main", "one", query with { Granularity = "day" });
            Assert.False(coarse.Truncated);
            Assert.Equal(22, coarse.Points.Count);
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static TeamMemberReportRecordV1 Report(string key, string instanceId, DateTimeOffset at, double value) =>
        new("report-" + key, instanceId, "quality-lead", key, DepartmentReport.Template, "published", "completed",
            at.UtcDateTime, [], ["case:checks"], [], 0, 1)
        {
            InstanceId = instanceId, Status = "good", StatusReason = "Checks are stable.", Figures = Figures(value),
        };

    private static TeamMemberFigure[] Figures(double value) =>
        new[] { "Latency", "Probes", "Failures" }.Select(name => new TeamMemberFigure(name, value, "count", "case:checks", null)).ToArray();
}
