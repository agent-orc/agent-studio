using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The fold receives the fixed fixture time and reads all history.
public sealed class ProjectTokenSummaryMeasurementTests
{
    [Fact]
    public void ArchiveInclusiveSummary_PreservesProjectAndWorkspaceTotals()
    {
        var root = Path.Combine(Path.GetTempPath(), "token-summary-measure-" + Guid.NewGuid().ToString("N"));
        var watchPath = Path.Combine(root, "project");
        Directory.CreateDirectory(watchPath);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = root,
                ["WatchPaths:0:Name"] = "Studio",
                ["WatchPaths:0:Path"] = watchPath,
            }).Build();
            var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
            var project = registry.EnsureProjectForStorage(watchPath, "Studio", "ws-default");
            var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
            var stats = new JobStatsMetadataCache(scanner, config, NullLogger<JobStatsMetadataCache>.Instance);
            var store = new AgentMessageBusStore();
            var ledger = new ProjectTokenLedger(store, config, new ProjectTokenReceiptReader());
            var service = new TokenAggregationService(new BusAggregationCache(store), config, ledger, stats,
                new BusAdHocUsageReader(store, config), new TokenSummaryCacheStore(config, NullLogger<TokenSummaryCacheStore>.Instance),
                TokenTestServices.Pricing(), workspaceBus: store, projects: registry, scanner: scanner);
            var day = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
            var busPath = AgentMessageBusPaths.DayFile(root, null, day);
            Directory.CreateDirectory(Path.GetDirectoryName(busPath)!);
            using (var bus = File.CreateText(busPath))
            {
                for (var index = 0; index < 4500; index++)
                {
                    var id = $"AGT-{index}";
                    var state = index < 4000 ? TaskStates.Archive : TaskStates.Completed;
                    var folder = Path.Combine(watchPath, state, id);
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
                    {
                        id, state, title = "Card " + index,
                        tokenSummary = new { totalTokens = 120, inputTokens = 100, outputTokens = 20,
                            entries = new[] { new { ts = day.AddSeconds(index), model = "claude-sonnet-5",
                                participantId = "agent:test", inputTokens = 100, outputTokens = 20 } } },
                    }));
                    // Attribute one workspace call to each of the last 3,500 cards.
                    if (index < 1000) continue;
                    bus.WriteLine(JsonSerializer.Serialize(new AgentMessage
                    {
                        Id = $"bus-{index}", CreatedAt = day.AddSeconds(index + 4500), ParticipantId = "support:adhoc",
                        Role = "actor", Kind = "token-usage", Tags = ["project:" + project.Id], JobId = id,
                        Tokens = new AgentMessageTokens(10, 5, Model: "claude-sonnet-5"),
                    }, AgentMessageBusStore.SerializerOptions));
                }
            }
            var result = service.ProjectSummary(project.DisplayName, watchPath, day.AddHours(3));
            Assert.Equal(4500 * 120 + 3500 * 15, result.LifetimeTotalTokens);
            Assert.Equal(8000, result.LifetimeCalls);
            Assert.Equal(4500 * 120, result.LifetimeJobTokens);
            Assert.Equal(3500 * 15, result.LifetimeSupportingTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
