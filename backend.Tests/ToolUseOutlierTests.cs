using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ToolUseOutlierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero));
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Theory]
    [InlineData(0, 0.10)]
    [InlineData(1, 0.30)]
    [InlineData(2, 0.15)]
    [InlineData(3, 0.85)]
    public void Strict_thresholds_require_twenty_attempts_and_use_unrounded_shares(int index, double threshold)
    {
        IReadOnlyList<ToolUseShare> Evaluate(int attempts, double value)
        {
            var shares = new double[4];
            shares[index] = value;
            return ToolUseOutlierPolicy.Crossings(attempts,
                ToolUseOutlierPolicy.Measures(shares[0], shares[1], shares[2], shares[3]));
        }

        Assert.Empty(Evaluate(20, threshold - 0.01));
        Assert.Empty(Evaluate(20, threshold));
        Assert.Empty(Evaluate(19, threshold + 0.01));
        var crossed = Assert.Single(Evaluate(20, threshold + 0.00001));
        Assert.Equal(threshold, crossed.Threshold);
        Assert.Equal(threshold + 0.00001, crossed.Value);
    }

    [Fact]
    public void Calibration_ends_after_fourteen_full_days_and_each_warden_has_two_alarm_slots()
    {
        Assert.True(ToolUseOutlierPolicy.RecordingOnly(Now, Now.AddDays(14).AddTicks(-1)));
        Assert.False(ToolUseOutlierPolicy.RecordingOnly(Now, Now.AddDays(14)));
        Assert.True(ToolUseOutlierPolicy.MayAdmit(0));
        Assert.True(ToolUseOutlierPolicy.MayAdmit(1));
        Assert.False(ToolUseOutlierPolicy.MayAdmit(2));
        Assert.False(ToolUseOutlierPolicy.MayAdmit(3));
    }

    private ToolUseDigest Row(int index, string project = "/project") => new()
    {
        TaskKey = "AGT-1", AttemptId = $"run-{index}", WatchPath = project,
        StartedAt = Now.AddMinutes(-10), ComputedAt = Now,
        Calls = [new("shell", 10, 2)], FailedCalls = [new("failed", "shell", 2)],
        CheckCalls = 10, TimeoutReruns = [new("build", 2, 2)],
        StatusCommands = new(10, 0, 4),
        WallSecondsByClass = new Dictionary<string, double> { ["shell"] = 100 }, CheckWallSeconds = 90,
    };

    [Fact]
    public void Each_append_uses_recent_distinct_attempts_of_one_project_and_replays_once()
    {
        var store = new ToolUseDigestStore(_root, _clock);
        store.AppendMany(Enumerable.Range(1, 19).Select(i => Row(i)).ToArray());
        store.Append(Row(20, "/other"));
        store.Append(Row(21) with { StartedAt = Now.AddHours(-24) });
        store.Append(Row(19));
        Assert.Empty(store.Outliers(Now.Date, Now));

        var twentieth = Row(22);
        store.Append(twentieth);
        var restarted = new ToolUseDigestStore(_root, _clock);
        restarted.Append(twentieth);
        restarted.Append(twentieth with { ComputedAt = Now.AddMinutes(-1) });
        var events = restarted.Outliers(Now.Date, Now);
        Assert.Equal(4, events.Count);
        Assert.All(events, row =>
        {
            Assert.Equal("tool-use.outlier", row.Type);
            Assert.Equal("/project", row.Project);
            Assert.Equal(20, row.Attempts);
            Assert.True(row.Calibration);
            Assert.True(row.Value > row.Threshold);
        });
        Assert.Equal(new[] { 0.2, 0.4, 0.2, 0.9 }, events.Select(row => row.Value));
    }

    [Fact]
    public void Replay_after_utc_midnight_keeps_the_original_calibration_crossings()
    {
        var store = new ToolUseDigestStore(_root, _clock);
        var start = Now;
        store.AppendMany(Enumerable.Range(1, 20).Select(i => Row(i)).ToArray());
        var twentieth = Row(20);

        _clock.Advance(TimeSpan.FromHours(16));
        var restarted = new ToolUseDigestStore(_root, _clock);
        restarted.Append(twentieth);

        var events = restarted.Outliers(start, Now);
        Assert.Equal(4, events.Count);
        Assert.All(events, row => Assert.Equal(start, row.At));
        Assert.Empty(restarted.Outliers(Now.Date, Now));
    }

    [Fact]
    public void Blocked_publication_allows_other_projects_and_backfills_and_preserves_each_sample()
    {
        var store = new ToolUseDigestStore(_root, _clock);
        store.AppendMany(Enumerable.Range(1, 19).Select(i => Row(i)).ToArray());
        var path = Path.Combine(_root, "outliers", "2027-01-04.json");
        Directory.CreateDirectory(path);
        Assert.ThrowsAny<IOException>(() => store.Append(Row(20)));

        var restarted = new ToolUseDigestStore(_root, _clock);
        restarted.AppendMany([Row(21, "/other"), Row(22) with { StartedAt = Now.AddDays(-3) }]);
        Assert.ThrowsAny<IOException>(() => restarted.AppendMany([Row(23), Row(24, "/other")]));
        Assert.Equal(24, restarted.Read(null, Now).Count);

        Directory.Delete(path);
        var recovered = new ToolUseDigestStore(_root, _clock);
        var events = recovered.Outliers(Now.Date, Now);
        Assert.Equal(4, events.Count(row => row.Attempts == 20));
        Assert.Equal(4, events.Count(row => row.Attempts == 21));
        Assert.Equal(8, recovered.Outliers(Now.Date, Now).Count);
    }

    [Fact]
    public void Earlier_damaged_day_allows_today_to_be_read_and_recovers_once_after_restart()
    {
        var store = new ToolUseDigestStore(_root, _clock);
        var firstDay = Now;
        var path = Path.Combine(_root, "outliers", FormattableString.Invariant($"{firstDay:yyyy-MM-dd}.json"));
        File.WriteAllText(path, "[");
        store.AppendMany(Enumerable.Range(1, 19).Select(i => Row(i)).ToArray());
        Assert.Throws<JsonException>(() => store.Append(Row(20)));

        // Publication checks the preceding UTC day for replays.
        _clock.Advance(TimeSpan.FromDays(2));
        store.AppendMany(Enumerable.Range(21, 20).Select(i => Row(i)).ToArray());
        var today = new ToolUseDigestStore(_root, _clock).Outliers(Now.Date, Now);
        Assert.Equal(4, today.Count);
        Assert.All(today, row => Assert.Equal(Now, row.At));
        Assert.Throws<JsonException>(() => store.Outliers(firstDay, Now));

        File.WriteAllText(path, "[]");
        var restarted = new ToolUseDigestStore(_root, _clock);
        var recovered = restarted.Outliers(firstDay, Now);
        Assert.Equal(4, recovered.Count(row => row.At == firstDay));
        Assert.Equal(8, restarted.Outliers(firstDay, Now).Count);
    }

    [Fact]
    public void Failed_publication_recovers_the_stored_digest_once_after_restart()
    {
        var store = new ToolUseDigestStore(_root, _clock);
        store.AppendMany(Enumerable.Range(1, 19).Select(i => Row(i)).ToArray());
        var path = Path.Combine(_root, "outliers", "2027-01-04.json");
        Directory.CreateDirectory(path);
        Assert.ThrowsAny<IOException>(() => store.Append(Row(20)));
        Assert.ThrowsAny<IOException>(() => store.Outliers(Now.Date, Now));
        Directory.Delete(path);
        var recovered = new ToolUseDigestStore(_root, _clock);
        Assert.Equal(4, recovered.Outliers(Now.Date, Now).Count);
        Assert.Equal(4, recovered.Outliers(Now.Date, Now).Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
