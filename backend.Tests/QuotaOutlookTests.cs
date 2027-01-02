using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

public sealed class QuotaOutlookTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private static QuotaSnapshot Snapshot(string cli, double used, DateTime? reset) => new()
    {
        CliType = cli, FetchedAt = Now,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used, ResetAt = reset }]
    };

    [Fact]
    public void December_fixture_reports_remaining_points_and_reset()
    {
        var rows = QuotaOutlook.Compute([
            Snapshot("claude", 95, Now.AddHours(2)),
            Snapshot("codex", 12, new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc))
        ], new Caps(), 10, Now, Ttl);
        Assert.Equal(0d, rows[0].HeadroomPoints);
        Assert.Equal(2d, rows[0].HoursToReset);
        Assert.Equal(85, rows[0].CodingCapPct);
        Assert.Equal(0d, rows[0].UnusedAtResetPoints);
        Assert.Equal(83d, rows[1].HeadroomPoints);
        // The shared projection policy rejects the early-window extrapolation.
        Assert.Null(rows[1].ProjectedAtResetPct);
        Assert.NotNull(rows[1].ProjectionWarning);

        var laterWindow = Assert.Single(QuotaOutlook.Compute(
            [Snapshot("codex", 20, Now.AddDays(1))], new Caps(), 10, Now, Ttl));
        Assert.Equal(20d * 7 / 6, laterWindow.ProjectedAtResetPct!.Value, precision: 6);
        Assert.Equal(95 - 20d * 7 / 6, laterWindow.UnusedAtResetPoints!.Value, precision: 6);
    }

    [Theory]
    [InlineData(20, 44, "fresh")]
    [InlineData(20, 46, "stale")]
    [InlineData(85, 11, "stale")]
    public void Much_quota_left_keeps_a_reading_fresh_for_45_minutes(double used, int age, string evidence)
        => Assert.Equal(evidence, Assert.Single(QuotaOutlook.Compute(
            [Snapshot("claude", used, Now.AddDays(1))], new Caps(), 10, Now.AddMinutes(age), Ttl)).Evidence);

    [Fact]
    public void Untrusted_or_incomplete_readings_have_no_projection()
    {
        var fresh = Snapshot("claude", 20, Now.AddDays(1));
        var rows = QuotaOutlook.Compute([
            fresh with { SubscriptionKey = "stale", FetchedAt = Now.AddHours(-1) },
            fresh with { SubscriptionKey = "suspect", Suspicious = true },
            Snapshot("codex", 20, null),
            fresh with { SubscriptionKey = "missing", Windows = [new QuotaWindow { Label = "Weekly" }] }
        ], new Caps(), 10, Now, Ttl);
        Assert.Equal(new[] { "stale", "suspicious", "fresh", "missing" }, rows.Select(r => r.Evidence));
        Assert.All(rows, row =>
        {
            Assert.Null(row.ProjectedAtResetPct);
            Assert.Null(row.UnusedAtResetPoints);
            Assert.NotNull(row.ProjectionWarning);
        });
        Assert.Null(rows[2].HoursToReset);
    }

    [Theory]
    [InlineData("Weekly", 144.5, 14)] // 14 percent of the week has passed.
    [InlineData("Weekly", 166, 1)]
    [InlineData("5-hour", 4, 19)]
    public void Confirmed_reading_of_a_young_window_is_fresh_without_a_projection(string label, double hoursToReset, double used)
    {
        var reset = Now.AddHours(hoursToReset);
        var length = label == "Weekly" ? TimeSpan.FromDays(7) : TimeSpan.FromHours(5);
        var row = Assert.Single(QuotaOutlook.Compute([Snapshot("codex", used, reset) with
        {
            Windows = [new QuotaWindow { Label = label, UsedPct = used, ResetAt = reset, ObservedStartAt = reset - length }]
        }], new Caps(), 10, Now, Ttl));

        Assert.Equal("fresh", row.Evidence);
        Assert.Null(row.ProjectedAtResetPct);
        Assert.Null(row.UnusedAtResetPoints);
        Assert.Equal("Too early in the window for a projection.", row.ProjectionWarning);
        Assert.Equal(95 - used, row.HeadroomPoints);
        Assert.Equal(reset, row.ResetAt);
        Assert.Equal(hoursToReset, row.HoursToReset!.Value, precision: 6);
    }

    [Fact]
    public void Unconfirmed_reading_of_a_young_window_stays_suspicious()
    {
        var young = Snapshot("codex", 14, Now.AddHours(144.5));
        var window = young.Windows[0];
        var rows = QuotaOutlook.Compute([
            young with { SubscriptionKey = "moved", Windows = [window with { ProjectionSuspiciousReason = "Weekly resetAt moved" }] },
            young with { SubscriptionKey = "conflict", Windows = [window with { ObservedStartAt = Now.AddHours(-30) }] },
            young with { SubscriptionKey = "drop", Suspicious = true, SuspiciousReason = "Unconfirmed drop" }
        ], new Caps(), 10, Now, Ttl);

        Assert.All(rows, row => Assert.Equal("suspicious", row.Evidence));
        Assert.All(rows, row => Assert.Null(row.ProjectedAtResetPct));
        Assert.Equal(["Weekly resetAt moved", "Weekly resetAt conflicts with the observed window start", "Unconfirmed drop"],
            rows.Select(row => row.ProjectionWarning));
    }

    [Fact]
    public void Median_requires_ten_isolated_finished_runs()
    {
        var points = new List<QuotaHistoryPoint>();
        var runs = new List<(RunRecord Run, bool Coding)>();
        var used = 0d;
        for (var i = 0; i < 10; i++)
        {
            var start = Now.AddHours(i - 11);
            points.Add(new(start.AddMinutes(-1), "Weekly", used, Now.AddDays(1)));
            used += i + 1;
            points.Add(new(start.AddMinutes(6), "Weekly", used, Now.AddDays(1)));
            runs.Add((new RunRecord { StartedAt = start, EndedAt = start.AddMinutes(5) }, true));
        }
        Assert.Equal(5.5, QuotaOutlookHistory.Median(points, runs, Now.AddDays(-14), Now, Ttl));
        Assert.Null(QuotaOutlookHistory.Median(points, runs.Take(9).ToArray(), Now.AddDays(-14), Now, Ttl));
        runs.Add((runs[0].Run, false));
        Assert.Null(QuotaOutlookHistory.Median(points, runs, Now.AddDays(-14), Now, Ttl));
    }

    [Fact]
    public async Task Endpoint_returns_cached_outlook_without_starting_probe()
    {
        var root = Path.Combine(Path.GetTempPath(), "quota-outlook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = root, ["Security:Profile"] = "local",
                ["Quota:Mode"] = "live", ["ATP_WORKTREE_TEST_BACKEND"] = "0"
            }).Build();
            var cache = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
            cache.Write([Snapshot("claude", 95, Now.AddHours(2)) with { FetchedAt = Now.AddHours(-1) }]);
            var probe = new CountingProbe();
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                builder.UseEnvironment("Test").ConfigureAppConfiguration((_, settings) =>
                    settings.AddConfiguration(config)).ConfigureTestServices(services =>
                {
                    services.RemoveAll<QuotaService>();
                    services.AddSingleton(new QuotaService(NullLogger<QuotaService>.Instance,
                        [probe], config, cache, clock: new FakeTimeProvider(Now)));
                }));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            using var response = await client.GetAsync("/api/cli/quota/outlook");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var row = Assert.Single(json.RootElement.EnumerateArray());
            Assert.Equal(0, row.GetProperty("headroomPoints").GetDouble());
            Assert.Equal(2, row.GetProperty("hoursToReset").GetDouble());
            Assert.Equal("stale", row.GetProperty("evidence").GetString());
            // A stale cache would schedule a background probe through the ordinary quota GET.
            Assert.NotSame(probe.Started.Task, await Task.WhenAny(probe.Started.Task, Task.Delay(250)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Caps : IQuotaCapTable
    {
        public int GetCap(string cliType, string windowLabel) => QuotaCapDefaults.CapPct;
    }

    private sealed class CountingProbe : IQuotaProbe
    {
        public string CliType => "claude";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<QuotaSnapshot> ProbeAsync(CancellationToken ct)
        {
            Started.TrySetResult();
            return Task.FromResult(Snapshot(CliType, 95, Now.AddHours(2)));
        }
    }
}
