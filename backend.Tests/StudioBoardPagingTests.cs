using System.Net;
using System.Text;
using System.Text.Json;

using AgentStudio.Shared;
using AgentStudio.Tasks;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class StudioBoardPagingTests(StudioBoardPagingTests.PagingHost host, ITestOutputHelper output)
    : IClassFixture<StudioBoardPagingTests.PagingHost>
{
    [Fact]
    public async Task StudioBoard_BoundsTwoThousandCompletedCardsAndPagesLargeLanes()
    {
        using var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        const int completed = PagingHost.CompletedCount;
        const string url = "/api/v1/studio/board?includeLegacyReviewLane=false";
        var first = await BoardConditionalReadTests.GetAsync(client, url);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        var bytes = Encoding.UTF8.GetByteCount(first.Body);
        output.WriteLine($"Initial Studio board: {bytes} bytes");
        Assert.True(bytes < 600_000, $"The Studio board response was {bytes:N0} bytes.");
        using var initial = JsonDocument.Parse(first.Body);
        var root = initial.RootElement;
        Assert.Equal(completed, root.GetProperty("laneTotals").GetProperty("completed").GetInt32());
        Assert.Equal(101, root.GetProperty("laneTotals").GetProperty("backlog").GetInt32());
        Assert.Equal(20, root.GetProperty("backlog").GetArrayLength());
        Assert.Equal(100, root.GetProperty("ready").GetArrayLength());
        var initialCards = root.GetProperty("completed");
        Assert.Equal(20, initialCards.GetArrayLength());
        Assert.Equal("completed-1999", initialCards[0].GetProperty("id").GetString());
        Assert.Equal("completed-1980", initialCards[19].GetProperty("id").GetString());

        var expanded = await BoardConditionalReadTests.GetAsync(client, url + "&expand=completed:1,backlog:1", first.ETag);
        Assert.Equal(HttpStatusCode.OK, expanded.Status);
        Assert.NotEqual(first.ETag, expanded.ETag);
        using var next = JsonDocument.Parse(expanded.Body);
        var expandedCards = next.RootElement.GetProperty("completed");
        Assert.Equal(70, expandedCards.GetArrayLength());
        Assert.Equal(70, next.RootElement.GetProperty("backlog").GetArrayLength());
        Assert.Equal("completed-1930", expandedCards[69].GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotModified, (await BoardConditionalReadTests.GetAsync(client, url + "&expand=backlog:1,completed:1", expanded.ETag)).Status);

        var reference = root.GetProperty("laneReferences").GetProperty("completed")[200];
        var identity = Uri.EscapeDataString($"{reference.GetProperty("projectName").GetString()}::{reference.GetProperty("key").GetString()}");
        using var lookup = JsonDocument.Parse((await BoardConditionalReadTests.GetAsync(client, url + "&card=" + identity)).Body);
        Assert.Equal("completed-1799", Assert.Single(lookup.RootElement.GetProperty("completed").EnumerateArray())
            .GetProperty("id").GetString());
        Assert.Equal(0, lookup.RootElement.GetProperty("ready").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await BoardConditionalReadTests.GetAsync(client, url + "&expand=completed:-1")).Status);
    }

    public sealed class PagingHost() : BoardTestHost("studio-board-paging-", ProjectName)
    {
        private const string ProjectName = "studio-board-paging";
        public const int CompletedCount = 2_000;

        protected override IEnumerable<KeyValuePair<string, string?>> Settings() => BoardConditionalReadTests.ClockSettings;

        protected override void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton(provider => new TaskIndexCache(
                provider.GetRequiredService<TaskScannerService>(),
                provider.GetRequiredService<ILogger<TaskIndexCache>>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerateCards,
                timeProvider: provider.GetRequiredService<TimeProvider>()));
        }

        private List<TaskInfo> GenerateCards()
        {
            var watchPath = WatchPath(ProjectName);
            var baseline = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            List<TaskInfo> Lane(string state, string prefix, int count) => Enumerable.Range(0, count).Select(index =>
            {
                var id = $"{prefix}-{index:D4}";
                var at = baseline.AddMinutes(index);
                return new TaskInfo
                {
                    Id = id, TaskKey = $"{watchPath}::{id}", Key = $"{prefix}-{index + 10_000}",
                    Title = $"Generated board card {id}", State = state, Order = index, Agent = "codex",
                    CreatedAt = baseline, EnteredLaneAt = at, LastActivity = at,
                    WatchPath = watchPath, ProjectName = ProjectName, FolderPath = Path.Combine(watchPath, state, id),
                };
            }).ToList();

            return [
                .. Lane(TaskStates.Completed, "completed", CompletedCount),
                .. Lane(TaskStates.Backlog, "backlog", 101),
                .. Lane(TaskStates.Ready, "ready", 100),
            ];
        }
    }
}
