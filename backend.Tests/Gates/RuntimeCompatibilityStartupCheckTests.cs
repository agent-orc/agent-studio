using AgentStudio.Bus;
using AgentStudio.Pipeline;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RuntimeCompatibilityStartupCheckTests : IDisposable
{
    private readonly TempWorkspace _work = new("runtime-compatibility-startup");

    public void Dispose() => _work.Dispose();

    [Fact]
    public async Task Missing_relative_or_catalogless_artifact_root_warns_once_and_names_the_setting()
    {
        var empty = _work.Directory("empty-artifacts");
        var catalogDirectory = _work.Directory("directory-catalog");
        Directory.CreateDirectory(Path.Combine(catalogDirectory, "catalog.json"));
        foreach (var (root, problem) in new (string?, string)[]
                 {
                     (null, "is not set"),
                     ("  ", "is not set"),
                     ("runtime-compatibility", "not an absolute path"),
                     (empty, "no readable catalog.json"),
                     (catalogDirectory, "no readable catalog.json"),
                 })
        {
            var (messages, warnings) = await RunAsync(root);
            var advisory = Assert.Single(messages);
            Assert.Equal("advisory", advisory.Kind);
            Assert.Equal("runtime_compatibility_unavailable", advisory.Topic);
            Assert.Contains(RuntimeCompatibilityStartupCheck.Setting, advisory.Summary);
            Assert.Contains(problem, advisory.Summary);
            var warning = Assert.Single(warnings);
            Assert.Contains(RuntimeCompatibilityStartupCheck.Setting, warning);
        }
    }

    [Fact]
    public async Task Readable_catalog_raises_nothing()
    {
        var root = _work.Directory("artifacts");
        File.WriteAllText(Path.Combine(root, "catalog.json"), "[]");

        var (messages, warnings) = await RunAsync(root);

        Assert.Empty(messages);
        Assert.Empty(warnings);
    }

    private async Task<(IReadOnlyList<AgentMessage> Messages, IReadOnlyList<string> Warnings)> RunAsync(string? root)
    {
        var workspace = _work.Directory("workspace-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = workspace,
            [RuntimeCompatibilityStartupCheck.Setting] = root,
        }).Build();
        var store = new AgentMessageBusStore();
        var bus = new AgentMessageBusBridge(store, configuration, NullLogger<AgentMessageBusBridge>.Instance);
        var logger = new RecordingLogger();
        using var check = new RuntimeCompatibilityStartupCheck(configuration, bus, logger);

        await check.StartAsync(CancellationToken.None);
        await check.ExecuteTask!;
        await check.StopAsync(CancellationToken.None);

        return (store.Query(workspace, null, new AgentMessageQuery()), logger.Warnings);
    }

    private sealed class RecordingLogger : ILogger<RuntimeCompatibilityStartupCheck>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
