using System.Diagnostics;
using AgentStudio.Tags;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AutoTaggingOrchestrationTests
{
    private WikiContentCache? _diskWikiCache;

    [Fact, Trait("Category", "MachineBound")]
    public async Task ProductionSizeUnchangedAutomaticCycle()
    {
        const int deferred = 358;
        const int cards = 3869;
        var body = new string('p', 7318);
        var failures = new Dictionary<string, AutoTagFailure>();
        var tracked = new List<string>();
        var seen = new List<string>();
        for (var index = 0; index < cards; index++)
        {
            var id = $"card-{index:D4}";
            var folder = Path.Combine(Watch(), index < 2000 ? TaskStates.Backlog : TaskStates.Archive, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), TagMaintenancePolicy.Encode(new { id, title = id }));
            File.WriteAllText(Path.Combine(folder, "prompt.md"), body);
            seen.Add("card:" + id);
            if (index >= deferred) continue;
            var key = "card:" + id;
            tracked.Add(key);
            var item = new TagMaintenanceItem(Project, "card", id, id, [], body, true);
            failures[Project + ":" + key] = new(AutoTagCallPolicy.ContentFingerprint(item), _clock.GetUtcNow());
        }
        var docs = Path.Combine(Watch(), "docs");
        for (var index = 0; index < 111; index++)
        {
            var id = $"dossier-{index:D3}";
            var folder = Path.Combine(docs, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Dossier</h1>" + body);
            File.WriteAllText(Path.Combine(folder, "workbench.json"), TagMaintenancePolicy.Encode(new
            {
                schemaVersion = 1, id, title = id, summary = "Dossier context",
                entrypoint = "index.html", status = "active", updatedAt = _clock.GetUtcNow().UtcDateTime,
            }));
            seen.Add("dossier:" + id);
        }
        for (var index = 0; index < 843; index++)
        {
            var id = $"page-{index:D3}.md";
            File.WriteAllText(Path.Combine(docs, id), "# Wiki page\n\n" + body);
            seen.Add("wiki:" + id);
        }
        Git("add", "docs");
        Git("commit", "-q", "-m", "test: seed document inventory");

        var statePath = Path.Combine(_root, "auto-tag");
        Directory.CreateDirectory(statePath);
        File.WriteAllText(Path.Combine(statePath, "call-state.json"),
            TagMaintenancePolicy.Encode(new AutoTagCallState([], failures)));
        var projectKey = TagMaintenancePolicy.Fingerprint(Project);
        File.WriteAllText(Path.Combine(statePath, projectKey + ".observed.json"),
            TagMaintenancePolicy.Encode(new { seen, tracked, baselined = new[] { "card", "wiki", "dossier" } }));
        using var indexCache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config);
        _scanner.SetIndexCache(indexCache);
        indexCache.ForceRefresh();
        Assert.Equal(cards, _scanner.ScanAllJobsWithArchive().Count);
        var service = NewDiskService(out var workspace);
        _settings.SetAutoTag(Project, true);
        var worker = new AutoTagCreationWorker(service, _scanner, NullLogger<AutoTagCreationWorker>.Instance);
        await worker.ScanOnceAsync(default);
        Assert.Equal(deferred, service.ReadReport(Project)?.Deferred);
        Assert.Empty(_classifier.Calls);

        var reads = new List<string>();
        workspace.OnAutoTagContentRead = reads.Add;
        var fills = _diskWikiCache!.GetStats().Fills;
        var measurementPath = Environment.GetEnvironmentVariable("AUTO_TAG_MEASUREMENT_PATH");
        for (var index = 0; index < (measurementPath == null ? 1 : 3); index++)
        {
            var started = Stopwatch.GetTimestamp();
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            await worker.ScanOnceAsync(default);
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            if (measurementPath != null)
                File.AppendAllText(measurementPath,
                    $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms, {bytes} bytes, {reads.Count} content reads\n");
            Assert.Empty(reads);
            Assert.Equal(fills, _diskWikiCache.GetStats().Fills);
        }
        Assert.Equal(deferred, service.ReadReport(Project)?.Deferred);
        Assert.Empty(_classifier.Calls);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task AutomaticScanReadsEditedAndExpiredItemsAndSkipsRepeatedDenials()
    {
        var service = NewDiskService(out var workspace);
        var reads = new List<string>();
        workspace.OnAutoTagContentRead = reads.Add;
        var logger = new CycleLogger();
        var worker = new AutoTagCreationWorker(service, _scanner, logger);
        _settings.SetAutoTag(Project, true);
        await worker.ScanOnceAsync(default);

        AddCard("edited");
        AddDossier("expires");
        AddWiki("quarantined.md");
        AddWiki("untouched.md");
        PublishWikiChanges();
        _classifier.FailureFor = id => id.EndsWith(".md", StringComparison.Ordinal)
            ? AutoTagOutcome.OutputTokenLimit : AutoTagOutcome.TransientFailure;
        await worker.ScanOnceAsync(default);
        Assert.Equal(["card", "dossier", "wiki", "wiki"], reads);
        Assert.Equal(4, _classifier.Calls.Count);
        Assert.Equal(4, service.ReadReport(Project)?.Failed);

        reads.Clear();
        _classifier.FailureFor = null;
        _classifier.ConfidenceFor = _ => 0.6;
        await worker.ScanOnceAsync(default);
        Assert.Empty(reads);
        Assert.Equal(4, _classifier.Calls.Count);
        Assert.Equal(4, service.ReadReport(Project)?.Deferred);
        Assert.Contains("deferred=4 backoff=2 quarantined=2", logger.Messages[^1]);

        File.WriteAllText(Path.Combine(_scanner.FindJob("edited", Watch())!.FolderPath, "prompt.md"),
            "A revised card prompt.");
        File.AppendAllText(Path.Combine(Watch(), "docs", "quarantined.md"), "\nA revised wiki page.");
        PublishWikiChanges();
        await worker.ScanOnceAsync(default);

        Assert.Equal(["card", "wiki"], reads);
        Assert.Equal(["edited", "quarantined.md"], service.Read(Project).Select(item => item.Id));
        Assert.Contains("deferred=2 backoff=1 quarantined=1", logger.Messages[^1]);

        reads.Clear();
        _clock.Advance(AutoTagCallPolicy.FailureDelay);
        await worker.ScanOnceAsync(default);

        Assert.Equal(["dossier"], reads);
        Assert.Equal("expires", Assert.Single(service.ReadReport(Project)!.Items).Id);
        Assert.Contains("deferred=1 backoff=0 quarantined=1", logger.Messages[^1]);

        // A quarantine stays specific to its original effective route.
        reads.Clear();
        _classifier.Fallback = new("codex", "mini", "low");
        await worker.ScanOnceAsync(default);
        Assert.Equal(["wiki"], reads);
        Assert.Equal("untouched.md", Assert.Single(service.ReadReport(Project)!.Items).Id);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task AutomaticInventoryAndFullCaptureProduceTheSameStoredFiles()
    {
        using var baseline = new AutoTaggingOrchestrationTests();
        var incremental = await ClassifyArrivals(useInventory: true);
        var full = await baseline.ClassifyArrivals(useInventory: false);

        Assert.Equal(4, incremental.Count);
        Assert.Equal(full.Keys.Order(), incremental.Keys.Order());
        foreach (var (name, bytes) in full)
            Assert.Equal(bytes, incremental[name]);
    }

    private async Task<Dictionary<string, byte[]>> ClassifyArrivals(bool useInventory)
    {
        var service = NewDiskService(out var workspace, useInventory);
        _classifier.ConfidenceFor = item => item.Kind == "card" ? 0.95 : 0.6;
        await service.ScanAsync(Project, default);
        AddCard("new-card");
        AddDossier("new-dossier");
        AddWiki("new-page.md");
        PublishWikiChanges();

        var report = await service.ScanAsync(Project, default);
        Assert.Null(report.InventoryError);
        Assert.Equal(["new-card", "new-dossier", "new-page.md"], report.Items.Select(item => item.Id));
        Assert.Equal(["tagged", "tags-proposed", "tags-proposed"], report.Items.Select(item => item.Status));
        return Directory.GetFiles(Path.Combine(_root, "auto-tag"), "*.json")
            .Where(path => Path.GetFileName(path) != "call-state.json")
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);
    }

    private void PublishWikiChanges() =>
        _docs.InvalidateWikiContent(Project, WikiContentCache.InvalidationSource.Watcher);

    private sealed class FullCaptureWorkspace(TagMaintenanceWorkspace workspace) : ITagMaintenanceWorkspace
    {
        public IReadOnlyList<string> Projects() => workspace.Projects();
        public TagMaintenanceSnapshot Capture(string project) => workspace.CaptureForClassification(project);
        public string CreateCard(string project, TagMaintenanceDecision decision) => workspace.CreateCard(project, decision);
        public string Read(TagMaintenanceChange change) => workspace.Read(change);
        public bool Write(TagMaintenanceChange change, string? taggingStatus = null) => workspace.Write(change, taggingStatus);
    }

    private sealed class CycleLogger : ILogger<AutoTagCreationWorker>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private AutoTaggingService NewDiskService(out TagMaintenanceWorkspace workspace, bool useInventory = true)
    {
        var tags = new TagRegistryService(NullLogger<TagRegistryService>.Instance, _config);
        var areas = new AreaRegistryService(tags, _settings);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _config);
        var mutations = new ManagedRepositoryMutationService(git, _settings, _pushQueue);
        var glossaries = new AreaGlossaryService(areas, _scanner, _registry, mutations,
            NullLogger<AreaGlossaryService>.Instance);
        var catalogue = new WorkbenchCatalogueService(_scanner, _registry, git);
        _docs.SetWorkbenchCatalogue(catalogue);
        _diskWikiCache = new WikiContentCache(_docs, NullLogger<WikiContentCache>.Instance);
        _docs.SetWikiContentCache(_diskWikiCache);
        workspace = new(_scanner, _mutations, tags, areas, glossaries, catalogue,
            new WorkbenchTagService(catalogue, areas, git), _docs, _registry, mutations);
        return new(useInventory ? workspace : new FullCaptureWorkspace(workspace), _classifier, _settings, _scanner, areas,
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, _config), _config, _clock);
    }
}
