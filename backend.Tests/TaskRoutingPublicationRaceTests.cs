using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3723: a routing write whose folder version moves during its folder
/// read (the watcher echo of the write itself, or a refresh prune) must still
/// publish the durable card, and the next routing write must build on it.
/// The fake clock keeps the 250 ms watcher worker from repairing the facts,
/// so every assertion sees only what the routing write itself published.
/// </summary>
[Collection(CodexDetectedDefaultCollection.Name)]
public sealed class TaskRoutingPublicationRaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "task-routing-race-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void WatcherEventDuringRoutingRead_StillPublishesTheWrite()
    {
        var fixture = CreateFixture("""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,"thinkingLevel":"high"}
            """);
        File.WriteAllText(fixture.TaskPath,
            """{"id":"routing","title":"Routing","state":"2-ready","order":10,"thinkingLevel":"medium"}""");
        var reads = 0;

        fixture.Cache.PublishRoutingFromFolder(fixture.Folder, () =>
        {
            if (Interlocked.Increment(ref reads) == 1) fixture.Cache.NotifyCoreFileChanged(fixture.TaskPath);
            return fixture.Scanner.ScanJobFolder(fixture.Folder, fixture.Entry, TaskStates.Ready, bypassMemo: true);
        });

        Assert.Equal("medium", Assert.Single(fixture.Scanner.ScanAllJobs()).ThinkingLevel);
        Assert.Equal("medium", Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live).ThinkingLevel);
        Assert.Equal("medium", fixture.Cache.GetCore("routing", fixture.WatchPath).Record?.ThinkingLevel);
        Assert.Equal("medium", fixture.Cache.GetDetailFacts("routing", fixture.WatchPath).Info?.ThinkingLevel);
        Assert.True(fixture.Cache.IsCurrentTaskJson(fixture.TaskPath));
        Assert.Equal(1, fixture.Scans);
    }

    [Fact]
    public void CliTypeThenModelWrite_WithWatcherEventDuringTheRead_KeepsBothAndTheClaimSeesThem()
    {
        var fixture = CreateFixture($$"""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,
             "agent":"claude","cliType":"claude","model":"{{ModelIds.ClaudeOpus55}}","thinkingLevel":"high"}
            """);
        var mutations = Mutations(fixture);

        // The raw watcher event of the cli-type write's own task.json rename
        // arrives while its routing publication reads the folder.
        fixture.Scanner.RaiseWatcherEventOnNextRead();
        Assert.True(mutations.SetJobCliType("routing", CliTypes.Codex, fixture.WatchPath));
        Assert.Equal(0, fixture.Scanner.PendingWatcherEvents);
        var claimAfterCli = Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live);
        Assert.Equal(CliTypes.Codex, claimAfterCli.CliType);

        Assert.True(mutations.SetJobModel("routing", ModelIds.Gpt6Sol, fixture.WatchPath));

        using (var persisted = JsonDocument.Parse(File.ReadAllText(fixture.TaskPath)))
        {
            Assert.Equal(CliTypes.Codex, persisted.RootElement.GetProperty("cliType").GetString());
            Assert.Equal(ModelIds.Gpt6Sol, persisted.RootElement.GetProperty("model").GetString());
        }
        var claim = Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live);
        Assert.Equal(CliTypes.Codex, claim.CliType);
        Assert.Equal(ModelIds.Gpt6Sol, claim.Model);
        var core = fixture.Cache.GetCore("routing", fixture.WatchPath).Record;
        Assert.Equal(CliTypes.Codex, core?.CliType);
        Assert.Equal(ModelIds.Gpt6Sol, core?.Model);
        Assert.Equal(1, fixture.Scans);
    }

    [Fact]
    public void ThinkingLevelWriteAfterAnUnpublishedCliWrite_ReadsTheFolder()
    {
        var fixture = CreateFixture($$"""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,
             "agent":"claude","cliType":"claude","model":"{{ModelIds.ClaudeOpus55}}","thinkingLevel":"high"}
            """);
        var mutations = Mutations(fixture);
        // A durable write the resident fact has not absorbed yet, as an
        // operator script or a skipped publication leaves it.
        File.WriteAllText(fixture.TaskPath, $$"""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,
             "agent":"codex","cliType":"codex","model":"{{ModelIds.Gpt6Sol}}","thinkingLevel":"high"}
            """);
        Assert.Equal(CliTypes.Claude, fixture.Cache.GetDetailFacts("routing", fixture.WatchPath).Info?.CliType);

        Assert.True(mutations.SetJobModel("routing", ModelIds.Gpt6Sol, fixture.WatchPath));
        Assert.True(mutations.SetJobThinkingLevel("routing", "medium", fixture.WatchPath));

        using var persisted = JsonDocument.Parse(File.ReadAllText(fixture.TaskPath));
        Assert.Equal(CliTypes.Codex, persisted.RootElement.GetProperty("cliType").GetString());
        Assert.Equal(ModelIds.Gpt6Sol, persisted.RootElement.GetProperty("model").GetString());
        Assert.Equal("medium", persisted.RootElement.GetProperty("thinkingLevel").GetString());
        var claim = Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live);
        Assert.Equal(CliTypes.Codex, claim.CliType);
        Assert.Equal(ModelIds.Gpt6Sol, claim.Model);
        Assert.Equal("medium", claim.ThinkingLevel);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public void Fable52ThinkingLevelWrite_PersistsExplicitLevel(string level)
    {
        var fixture = CreateFixture("""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,
             "cliType":"claude","model":"claude-fable-5-2","modelExplicit":true}
            """);
        Assert.True(Mutations(fixture).SetJobThinkingLevel("routing", level, fixture.WatchPath));
        using var persisted = JsonDocument.Parse(File.ReadAllText(fixture.TaskPath));
        Assert.Equal(level, persisted.RootElement.GetProperty("thinkingLevel").GetString());
        var claim = Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live);
        Assert.Equal(level, claim.ThinkingLevel);
        Assert.True(claim.ThinkingLevelExplicit);
        Assert.Equal(ModelIds.ClaudeFable52, claim.Model);
    }

    [Fact]
    public void ClaimBetweenPreviewAndApply_RefusesAllCardRouteWriters()
    {
        var fixture = CreateFixture("""
            {"id":"routing","key":"TST-41","title":"Routing","state":"2-ready","order":10,
             "agent":"claude","cliType":"claude","model":"claude-opus-5-5","thinkingLevel":"high","pinMode":"hard"}
            """);
        var authority = new AttemptAuthorityService(fixture.Config, NullLogger<AttemptAuthorityService>.Instance);
        var mutations = Mutations(fixture, authority);
        var snapshot = Assert.IsType<CardRouteSnapshot>(mutations.PreviewCardRoute("routing", fixture.WatchPath));
        var request = Request(snapshot);
        var oldBytes = File.ReadAllText(fixture.TaskPath);

        Assert.Equal("host-route-unsupported", mutations.WriteCardRoute("routing", fixture.WatchPath,
            request, "apply", Clock, hostSupported: () => false).Status);
        Assert.Equal(oldBytes, File.ReadAllText(fixture.TaskPath));

        var lease = authority.AcquireRun("TST-41", "project", null, "runner", "host", 60, "claim-between");
        Assert.True(lease.Accepted);
        Assert.Equal("card-claimed", mutations.WriteCardRoute("routing", fixture.WatchPath,
            request, "apply", Clock).Status);
        Assert.False(mutations.SetJobCliType("routing", "codex", fixture.WatchPath));
        Assert.False(mutations.SetJobModel("routing", ModelIds.Gpt6Sol, fixture.WatchPath));
        Assert.False(mutations.SetJobThinkingLevel("routing", "medium", fixture.WatchPath));
        Assert.Equal(oldBytes, File.ReadAllText(fixture.TaskPath));
    }

    [Fact]
    public void ScopedCardUndo_RestoresRawTupleAndRejectsAnInterveningEdit()
    {
        var fixture = CreateFixture("""
            {"id":"routing","title":"Routing","state":"2-ready","order":10,
             "agent":"claude","cliType":"claude","model":"claude-opus-5-5","thinkingLevel":"high",
             "modelExplicit":false,"pinMode":"hard","sessionName":"previous",
             "nextRoundRouteSetAt":"2026-11-28T11:00:00Z",
             "remoteDispatchRejection":{"code":"host-capability-missing","capability":"model-acceptance:claude:claude-opus-5-5"}}
            """);
        var mutations = Mutations(fixture);
        var snapshot = Assert.IsType<CardRouteSnapshot>(mutations.PreviewCardRoute("routing", fixture.WatchPath));
        var request = Request(snapshot);
        var next = mutations.WriteCardRoute("routing", fixture.WatchPath, request, "apply", Clock);
        Assert.Equal("applied", next.Status);
        Assert.Equal("codex", fixture.Scanner.FindJob("routing", fixture.WatchPath)?.CliType);
        Assert.Null(fixture.Scanner.FindJob("routing", fixture.WatchPath)?.NextRoundRouteSetAt);
        Assert.Null(fixture.Scanner.FindJob("routing", fixture.WatchPath)?.RemoteDispatchRejection);
        Assert.Equal(next, mutations.WriteCardRoute("routing", fixture.WatchPath, request, "apply", Clock));
        Assert.Equal("applied", mutations.WriteCardRoute("routing", fixture.WatchPath, request, "undo", Clock).Status);
        var restored = Assert.IsType<CardRouteSnapshot>(mutations.PreviewCardRoute("routing", fixture.WatchPath));
        Assert.Equal(snapshot.Tuple.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value.GetRawText())),
            restored.Tuple.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value.GetRawText())));

        var later = Request(restored);
        Assert.Equal("applied", mutations.WriteCardRoute("routing", fixture.WatchPath, later, "apply", Clock).Status);
        Assert.True(mutations.SetJobThinkingLevel("routing", "high", fixture.WatchPath));
        Assert.Equal("target-changed", mutations.WriteCardRoute("routing", fixture.WatchPath, later, "undo",
            Clock).Status);
    }

    /// <summary>AGT-4746: the operator's card route is one fenced write, recorded on the timeline.</summary>
    [Fact]
    public void OperatorRoute_WritesTheWholeRouteAsAHardPin_AndRecordsItOnTheTimeline()
    {
        var fixture = CreateFixture($$"""
            {"id":"routing","key":"TST-41","title":"Routing","state":"2-ready","order":10,
             "agent":"codex","cliType":"codex","model":"{{ModelIds.Gpt6Sol}}","thinkingLevel":"medium",
             "pinMode":"preference","sessionName":"previous"}
            """);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = Mutations(fixture, timeline: timeline);

        var write = mutations.SetJobRoute("routing", CliTypes.Claude, ModelIds.ClaudeOpus55, "high", "hard",
            fixture.WatchPath, "service-account:operator");

        Assert.Equal(CardRouteWriteStatus.Applied, write.Status);
        Assert.Equal(new CardRouteValue(CliTypes.Codex, ModelIds.Gpt6Sol, "medium", "preference"), write.From);
        Assert.Equal(new CardRouteValue(CliTypes.Claude, ModelIds.ClaudeOpus55, "high", "hard"), write.To);
        using (var persisted = JsonDocument.Parse(File.ReadAllText(fixture.TaskPath)))
        {
            var root = persisted.RootElement;
            Assert.Equal(CliTypes.Claude, root.GetProperty("cliType").GetString());
            Assert.Equal(CliTypes.Claude, root.GetProperty("agent").GetString());
            Assert.Equal(ModelIds.ClaudeOpus55, root.GetProperty("model").GetString());
            Assert.Equal("high", root.GetProperty("thinkingLevel").GetString());
            Assert.Equal("hard", root.GetProperty("pinMode").GetString());
            var chosenAt = root.GetProperty("nextRoundRouteSetAt").GetDateTime();
            Assert.Equal(DateTimeKind.Utc, chosenAt.Kind);
            Assert.Equal(chosenAt, fixture.Scanner.FindPublishedJob("routing", fixture.WatchPath)?.NextRoundRouteSetAt);
            Assert.True(root.GetProperty("modelExplicit").GetBoolean());
            Assert.Equal("", root.GetProperty("sessionName").GetString());
        }
        var claim = Assert.Single(fixture.Scanner.GetLiveSnapshotWithReferenceIndex().Live);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeOpus55, "high", "hard"), (claim.CliType, claim.Model, claim.ThinkingLevel, claim.PinMode));
        var recorded = Assert.Single(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.RouteChanged);
        Assert.Equal("service-account:operator", recorded.Actor);
        Assert.Equal(CliTypes.Codex, recorded.Details!["fromCliType"]);
        Assert.Equal(ModelIds.ClaudeOpus55, recorded.Details["toModel"]);
        Assert.Equal("preference", recorded.Details["fromPinMode"]);
        Assert.Equal("hard", recorded.Details["toPinMode"]);
    }

    [Fact]
    public void Failed_route_write_withdraws_its_fresh_reason_and_a_retry_publishes_one_complete_choice()
    {
        var fixture = CreateFixture($$"""
            {"id":"routing","key":"TST-41","title":"Routing","state":"2-ready","order":10,
             "agent":"codex","cliType":"codex","model":"{{ModelIds.Gpt6Sol}}","thinkingLevel":"medium",
             "sessionName":"existing"}
            """);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var writer = new RefuseFirstRouteWrite(fixture.Folder);
        var mutations = Mutations(fixture, timeline: timeline, writer: writer);
        CardRouteWrite Apply() => mutations.SetJobRoute("routing", CliTypes.Claude, ModelIds.ClaudeOpus55,
            "high", "preference", fixture.WatchPath);
        var original = File.ReadAllText(fixture.TaskPath);

        Assert.Equal(CardRouteWriteStatus.Refused, Apply().Status);
        Assert.True(writer.SawFreshReason);
        Assert.Equal(original, File.ReadAllText(fixture.TaskPath));
        Assert.Null(SessionContinuationLedgerStore.PeekFreshReason(fixture.Folder));
        Assert.DoesNotContain(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.RouteChanged);

        Assert.Equal(CardRouteWriteStatus.Applied, Apply().Status);
        var published = fixture.Scanner.FindPublishedJob("routing", fixture.WatchPath)!;
        Assert.NotNull(published.NextRoundRouteSetAt);
        Assert.Equal(ModelIds.ClaudeOpus55, published.Model);
        Assert.Equal(SessionContinuationLedgerStore.RouteProviderChangedReason,
            SessionContinuationLedgerStore.PeekFreshReason(fixture.Folder));
        Assert.Single(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.RouteChanged);

        Assert.True(mutations.SetJobThinkingLevel("routing", "high", fixture.WatchPath));
        Assert.Equal(published.NextRoundRouteSetAt,
            fixture.Scanner.FindPublishedJob("routing", fixture.WatchPath)?.NextRoundRouteSetAt);
        Assert.True(mutations.SetJobThinkingLevel("routing", "medium", fixture.WatchPath));
        Assert.Null(fixture.Scanner.FindPublishedJob("routing", fixture.WatchPath)?.NextRoundRouteSetAt);
    }

    private sealed class RefuseFirstRouteWrite(string folder) : IAtomicJsonFileWriter
    {
        public bool SawFreshReason { get; private set; }

        public void Write(string path, string content)
        {
            if (!SawFreshReason)
            {
                SawFreshReason = SessionContinuationLedgerStore.PeekFreshReason(folder)
                    == SessionContinuationLedgerStore.RouteProviderChangedReason;
                throw new IOException("Injected route publication failure.");
            }
            new AtomicJsonFileWriter().ReplaceExisting(path, content);
        }
    }

    [Fact]
    public void OperatorRoute_RefusesARunningCardAndLeavesItUntouched()
    {
        var fixture = CreateFixture("""
            {"id":"routing","key":"TST-41","title":"Routing","state":"2-ready","order":10,
             "agent":"codex","cliType":"codex","model":"gpt-6-sol","thinkingLevel":"medium"}
            """);
        var authority = new AttemptAuthorityService(fixture.Config, NullLogger<AttemptAuthorityService>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = Mutations(fixture, authority, timeline);
        Assert.True(authority.AcquireRun("TST-41", "project", null, "runner", "host", 60, "running").Accepted);
        var bytes = File.ReadAllText(fixture.TaskPath);

        Assert.Equal(CardRouteWriteStatus.Running, mutations.SetJobRoute("routing", CliTypes.Claude, ModelIds.ClaudeOpus55,
            "high", "hard", fixture.WatchPath).Status);
        Assert.Equal(bytes, File.ReadAllText(fixture.TaskPath));
        Assert.DoesNotContain(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.RouteChanged);
        Assert.Equal(CardRouteWriteStatus.NotFound, mutations.SetJobRoute("missing", CliTypes.Claude, null, null, "hard",
            fixture.WatchPath).Status);
    }

    /// <summary>AGT-5633: only a route on another provider than the last session starts the next run fresh.</summary>
    [Fact]
    public void OperatorRoute_SavesAFreshReasonOnlyWhileTheRouteLeavesTheSessionsProvider()
    {
        var fixture = CreateFixture($$"""
            {"id":"routing","key":"TST-41","title":"Routing","state":"2-ready","order":10,
             "agent":"codex","cliType":"codex","model":"{{ModelIds.Gpt6Sol}}","thinkingLevel":"medium"}
            """);
        SessionContinuationLedgerStore.Append(fixture.Folder, new SessionContinuationLedgerEntry(
            "run-1", "TST-41", CliTypes.Codex, "repo", "/worktree", "branch", null, null, null, null, "session-1",
            "fresh-run", null, false, 0, null, null, null, null, null, Clock.GetUtcNow().UtcDateTime,
            Model: ModelIds.Gpt6Sol, ThinkingLevel: "medium"));
        var mutations = Mutations(fixture);
        string? Reason() => SessionContinuationLedgerStore.PeekFreshReason(fixture.Folder);
        void Route(string cli, string model) => Assert.Equal(CardRouteWriteStatus.Applied, mutations.SetJobRoute(
            "routing", cli, model, "high", "preference", fixture.WatchPath).Status);

        Route(CliTypes.Codex, ModelIds.Gpt62Sol);
        Assert.Null(Reason());
        var changed = fixture.Scanner.FindPublishedJob("routing", fixture.WatchPath)!;
        Assert.Null(CodingSelectionCalls.ContinuationFor(changed));
        Assert.Null(CodingSelectionCalls.PreviousSession(changed, fixture.Folder));
        Route(CliTypes.Claude, ModelIds.ClaudeOpus55);
        Assert.Equal("route-provider-changed", Reason());
        // The session is still the Codex one, so a second Claude route stays fresh.
        Route(CliTypes.Claude, ModelIds.ClaudeSonnet55);
        Assert.Equal("route-provider-changed", Reason());
        Route(CliTypes.Codex, ModelIds.Gpt6Sol);
        Assert.Null(Reason());

        SessionContinuationLedgerStore.SaveFreshReason(fixture.Folder, "semantic-conflict");
        Route(CliTypes.Claude, ModelIds.ClaudeOpus55);
        Route(CliTypes.Codex, ModelIds.Gpt6Sol);
        Assert.Equal("semantic-conflict", Reason());
    }

    [Fact]
    public void PromptAppend_AddsTheSectionOnce_AndRecordsTheBriefChange()
    {
        var fixture = CreateFixture("""{"id":"routing","title":"Routing","state":"2-ready","order":10}""");
        File.WriteAllText(Path.Combine(fixture.Folder, "prompt.md"), "# Task\n\nFix the parser.\n");
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = Mutations(fixture, timeline: timeline);
        const string section = "\r\n## Addendum: Windows\r\n\r\nRun the contract on Windows 11.\r\n";

        var first = mutations.AppendPromptSection("routing", section, fixture.WatchPath, "service-account:operator");
        Assert.Equal(new PromptAppendResult(PromptAppendStatus.Appended, "## Addendum: Windows"), first);
        var prompt = File.ReadAllText(Path.Combine(fixture.Folder, "prompt.md"));
        Assert.Equal("# Task\n\nFix the parser.\n\n## Addendum: Windows\n\nRun the contract on Windows 11.\n", prompt);
        Assert.Single(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.BriefChanged
            && row.Actor == "service-account:operator");

        Assert.Equal(PromptAppendStatus.AlreadyPresent,
            mutations.AppendPromptSection("routing", "## Addendum: Windows\nOther text.", fixture.WatchPath).Status);
        Assert.Equal(prompt, File.ReadAllText(Path.Combine(fixture.Folder, "prompt.md")));
        Assert.Single(timeline.ReadAll(fixture.Folder), row => row.Kind == TimelineEventKinds.BriefChanged);
        // A heading that only contains the marker is not the section.
        Assert.Equal(PromptAppendStatus.Appended,
            mutations.AppendPromptSection("routing", "## Addendum", fixture.WatchPath).Status);
        Assert.Throws<ArgumentException>(() => mutations.AppendPromptSection("routing", " \n ", fixture.WatchPath));
    }

    private static readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

    private static ConfirmedRouteRequest Request(CardRouteSnapshot card) => new(Guid.NewGuid(),
        new("workspace", "project"), "card", "routing", new("codex", ModelIds.Gpt6Sol, "medium", "preference"),
        new("runner", "host", "Host", []), card, null, null, "operator", Clock.GetUtcNow().AddMinutes(10));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private Fixture CreateFixture(string taskJson)
    {
        var watchPath = Path.Combine(_root, "project");
        var folder = Path.Combine(watchPath, TaskStates.Ready, "routing");
        Directory.CreateDirectory(folder);
        var taskPath = Path.Combine(folder, "task.json");
        File.WriteAllText(taskPath, taskJson);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "project",
            ["WatchPaths:0:Path"] = watchPath,
            ["WatchPaths:0:RootPath"] = watchPath,
            ["TaskIndexCache:SafetyTtlSeconds"] = "3600",
        }).Build();
        var scanner = new WatcherRaceScanner(config);
        var fixture = new Fixture(config, scanner, watchPath, folder, taskPath);
        fixture.Cache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config, () =>
        {
            fixture.Scans++;
            return scanner.ScanAllJobsRaw();
        }, timeProvider: new FakeTimeProvider());
        scanner.Cache = fixture.Cache;
        scanner.SetIndexCache(fixture.Cache);
        Assert.Single(scanner.ScanAllJobs());
        Assert.Equal(1, fixture.Scans);
        return fixture;
    }

    private static TaskMutationService Mutations(Fixture fixture, AttemptAuthorityService? authority = null,
        TimelineLog? timeline = null, IAtomicJsonFileWriter? writer = null) => new(fixture.Scanner,
        new ClientIdentityStore(fixture.Config, NullLogger<ClientIdentityStore>.Instance),
        new ProjectRegistry(fixture.Config, NullLogger<ProjectRegistry>.Instance),
        new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
        NullLogger<TaskMutationService>.Instance, timeline: timeline, routingAuthority: authority, fileWriter: writer);

    private sealed class Fixture(IConfiguration config, WatcherRaceScanner scanner,
        string watchPath, string folder, string taskPath)
    {
        public IConfiguration Config { get; } = config;
        public WatcherRaceScanner Scanner { get; } = scanner;
        public TaskIndexCache Cache { get; set; } = null!;
        public string WatchPath { get; } = watchPath;
        public string Folder { get; } = folder;
        public string TaskPath { get; } = taskPath;
        public WatchPathEntry Entry => new() { Name = "project", Path = WatchPath };
        public int Scans { get; set; }
    }

    /// <summary>Delivers a task.json watcher event in the middle of the next folder read.</summary>
    private sealed class WatcherRaceScanner(IConfiguration config)
        : TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config))
    {
        private int _pending;
        public TaskIndexCache? Cache { get; set; }
        public int PendingWatcherEvents => Volatile.Read(ref _pending);

        public void RaiseWatcherEventOnNextRead() => Interlocked.Exchange(ref _pending, 1);

        public override TaskInfo? ScanJobFolder(string jobDir, WatchPathEntry entry, string state,
            bool bypassMemo = false)
        {
            if (Interlocked.Exchange(ref _pending, 0) == 1)
                Cache!.NotifyCoreFileChanged(Path.Combine(jobDir, "task.json"));
            return base.ScanJobFolder(jobDir, entry, state, bypassMemo);
        }
    }
}
