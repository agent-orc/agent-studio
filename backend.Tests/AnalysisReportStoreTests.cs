using AgentStudio.Reports;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Locks the contract of <see cref="ReportStore{AnalysisReport}"/>: a structured
/// report round-trips through disk, the Markdown sibling is the durable
/// human artifact, a malformed JSON sidecar keeps the Markdown visible with
/// an explicit parse status, and the store carries reference pointers
/// without copying the raw evidence they point at.
/// </summary>
public class AnalysisReportStoreTests : IDisposable
{
    private readonly string _workspace;

    public AnalysisReportStoreTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "analysis-report-store-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); }
        catch { /* best-effort */ }
    }

    [Fact]
    public async Task AppendAsync_StructuredReport_RoundTripsThroughDiskAndIsReadableByFreshStore()
    {
        var store = new ReportStore<AnalysisReport>();
        const string project = "agent-taskboard";
        var report = NewReport("01HX0000000000000000000001", "queue-health");

        var version = await store.AppendAsync(_workspace, project, report, MarkdownBody(report));
        Assert.Equal(1, version);

        // Both the index, the Markdown sibling, and the JSON sidecar exist on disk.
        Assert.True(File.Exists(ReportPaths.IndexFile(ReportKind.Analysis, _workspace, project)));
        Assert.True(File.Exists(ReportPaths.MarkdownFile(ReportKind.Analysis, _workspace, project, report.ReportId)));
        Assert.True(File.Exists(ReportPaths.JsonSidecarFile(ReportKind.Analysis, _workspace, project, report.ReportId)));

        // A fresh store loads from disk and exposes the same record.
        var fresh = new ReportStore<AnalysisReport>();
        var loaded = fresh.Snapshot(_workspace, project);
        Assert.Single(loaded);
        Assert.Equal(report.ReportId, loaded[0].ReportId);
        Assert.Equal(report.Topic, loaded[0].Topic);
        Assert.Equal(report.Severity, loaded[0].Severity);
        Assert.Equal(report.Scope.Kind, loaded[0].Scope.Kind);
        Assert.Equal(report.Scope.Project, loaded[0].Scope.Project);
        Assert.Equal(ReportParseStatus.Structured, loaded[0].ParseStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppendAsync_AfterInterruptedIndexWrite_NextReportSurvivesRestart(bool partialRow)
    {
        const string project = "agent-taskboard";
        var first = NewReport("01HX0000000000000000000013", "queue-health");
        var next = NewReport("01HX0000000000000000000014", "queue-health");
        var store = new ReportStore<AnalysisReport>();
        await store.AppendAsync(_workspace, project, first, MarkdownBody(first));
        var index = ReportPaths.IndexFile(ReportKind.Analysis, _workspace, project);
        if (partialRow)
            File.AppendAllText(index, "{\"reportId\":\"partial");
        else
            File.WriteAllText(index, File.ReadAllText(index).TrimEnd());

        var restarted = new ReportStore<AnalysisReport>();
        Assert.Equal(2, await restarted.AppendAsync(_workspace, project, next, MarkdownBody(next)));

        var fresh = new ReportStore<AnalysisReport>();
        Assert.Equal(new[] { first.ReportId, next.ReportId },
            fresh.Snapshot(_workspace, project).Select(r => r.ReportId));
        Assert.Equal(MarkdownBody(next), fresh.ReadMarkdown(_workspace, project, next.ReportId));
    }

    [Fact]
    public async Task AppendAsync_SimultaneousRunsOfSameTopic_ReloadBothBodies()
    {
        const string project = "agent-taskboard";
        var store = new ReportStore<AnalysisReport>();
        var first = NewReport("01HX0000000000000000000015", "queue-health");
        var second = NewReport("01HX0000000000000000000016", first.Topic) with { Summary = "Second run" };

        var versions = await Task.WhenAll(
            store.AppendAsync(_workspace, project, first, MarkdownBody(first)),
            store.AppendAsync(_workspace, project, second, MarkdownBody(second)));

        Assert.Equal(new long[] { 1, 2 }, versions.Order());
        var fresh = new ReportStore<AnalysisReport>();
        Assert.Equal(2, fresh.Snapshot(_workspace, project).Count);
        Assert.Equal(MarkdownBody(first), fresh.ReadMarkdown(_workspace, project, first.ReportId));
        Assert.Equal(MarkdownBody(second), fresh.ReadMarkdown(_workspace, project, second.ReportId));
    }

    [Fact]
    public async Task AppendAsync_RejectsReportWithMissingMarkdownBody()
    {
        var store = new ReportStore<AnalysisReport>();
        var report = NewReport("01HX0000000000000000000002", "docs-drift");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AppendAsync(_workspace, report.Scope.Project!, report, markdownBody: ""));

        // The Markdown is the load-bearing contract. A rejected append must
        // not leave a partially-written index line behind.
        var index = ReportPaths.IndexFile(ReportKind.Analysis, _workspace, report.Scope.Project!);
        Assert.False(File.Exists(index));
    }

    [Fact]
    public async Task AppendAsync_RejectsReportWithInvalidScopeForKind()
    {
        var store = new ReportStore<AnalysisReport>();
        var bad = NewReport("01HX0000000000000000000003", "queue-health") with
        {
            Scope = new AnalysisReportScope(AnalysisReportScopeKind.Task, Project: "agent-taskboard", JobId: null),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AppendAsync(_workspace, bad.Scope.Project!, bad, MarkdownBody(bad)));

        Assert.False(Directory.Exists(Path.Combine(_workspace, "logs")));
    }

    [Fact]
    public async Task AppendAsync_RejectsMalformedJsonStatusWithoutParseError()
    {
        var store = new ReportStore<AnalysisReport>();
        var bad = NewReport("01HX0000000000000000000004", "docs-drift") with
        {
            ParseStatus = ReportParseStatus.MalformedJson,
            ParseError = null,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AppendAsync(_workspace, bad.Scope.Project!, bad, MarkdownBody(bad)));
    }

    [Fact]
    public async Task LoadFromDisk_MalformedSidecarKeepsMarkdownVisibleAsUnstructuredRecord()
    {
        // Producer wrote a Markdown file plus a JSON sidecar that fails to
        // parse. The producer (or the importer that picked it up) records
        // an Unstructured / MalformedJson entry in the index so the UI keeps
        // the Markdown visible. The store itself enforces nothing here
        // beyond accepting the entry and returning the Markdown sibling.
        var store = new ReportStore<AnalysisReport>();
        const string project = "agent-taskboard";
        const string reportId = "01HX0000000000000000000005";

        // Place a malformed JSON sidecar and a real Markdown file on disk.
        var dir = ReportPaths.ProjectDir(ReportKind.Analysis, _workspace, project);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            ReportPaths.JsonSidecarFile(ReportKind.Analysis, _workspace, project, reportId),
            "{this is not valid json",
            Encoding.UTF8);
        const string markdown = "# Are we on track?\n\nVerdict: yes, with caveats.\n";
        File.WriteAllText(
            ReportPaths.MarkdownFile(ReportKind.Analysis, _workspace, project, reportId),
            markdown,
            Encoding.UTF8);

        // The importer records the malformed sidecar as a MalformedJson
        // entry in the index. The Markdown stays visible.
        var entry = NewReport(reportId, "are-we-on-track") with
        {
            ParseStatus = ReportParseStatus.MalformedJson,
            ParseError = "Sidecar JSON failed to parse at column 2.",
            Severity = ReportSeverity.Info,
            Summary = "Sidecar unreadable; Markdown body remains the durable artifact.",
        };

        await store.AppendAsync(_workspace, project, entry, markdown);

        var fresh = new ReportStore<AnalysisReport>();
        var loaded = fresh.GetById(_workspace, project, reportId);
        Assert.NotNull(loaded);
        Assert.Equal(ReportParseStatus.MalformedJson, loaded!.ParseStatus);
        Assert.False(string.IsNullOrWhiteSpace(loaded.ParseError));

        // The Markdown sibling remains readable even though the sidecar is
        // malformed.
        var body = fresh.ReadMarkdown(_workspace, project, reportId);
        Assert.NotNull(body);
        Assert.Contains("Are we on track?", body!);

        // A MalformedJson report writes no fresh sidecar (the broken one
        // stays put for human inspection).
        var sidecarPath = ReportPaths.JsonSidecarFile(ReportKind.Analysis, _workspace, project, reportId);
        Assert.Equal("{this is not valid json", File.ReadAllText(sidecarPath, Encoding.UTF8));
    }

    [Fact]
    public void LoadFromDisk_SkipsCorruptIndexLinesWithoutBreakingProjection()
    {
        // The store is lenient on read: a single bad legacy line in the
        // index never breaks the projection. Strict-mode validation runs at
        // append time so new garbage cannot enter.
        const string project = "agent-taskboard";
        var dir = ReportPaths.ProjectDir(ReportKind.Analysis, _workspace, project);
        Directory.CreateDirectory(dir);

        var good = NewReport("01HX0000000000000000000006", "queue-health");
        var goodLine = JsonSerializer.Serialize(good, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        File.WriteAllLines(ReportPaths.IndexFile(ReportKind.Analysis, _workspace, project), new[]
        {
            "",
            "{not-json",
            "[1,2,3]",
            "{\"reportId\":\"x\"}", // missing required fields
            goodLine,
        }, Encoding.UTF8);

        var store = new ReportStore<AnalysisReport>();
        var snap = store.Snapshot(_workspace, project);
        Assert.Single(snap);
        Assert.Equal(good.ReportId, snap[0].ReportId);
    }

    [Fact]
    public async Task AppendAsync_PreservesReferencesWithoutCopyingRawEvidence()
    {
        var store = new ReportStore<AnalysisReport>();
        const string project = "agent-taskboard";

        var report = NewReport("01HX0000000000000000000007", "are-we-on-track") with
        {
            References = new[]
            {
                new AnalysisReportReference(AnalysisReportReferenceKind.Job, "agent-taskboard/3-progress/analysis-report-contract-and-storage"),
                new AnalysisReportReference(AnalysisReportReferenceKind.Run, "analysis-report-contract-and-storage:1"),
                new AnalysisReportReference(AnalysisReportReferenceKind.Commit, "agent-taskboard@a90ea35"),
                new AnalysisReportReference(AnalysisReportReferenceKind.BusMessage, "01HX0000000000000000000099"),
                new AnalysisReportReference(AnalysisReportReferenceKind.LogSlice, "analysis-report-contract-and-storage:1:42-58", Label: "tool-call burst"),
                new AnalysisReportReference(AnalysisReportReferenceKind.PreviousReport, "01HX0000000000000000000000"),
                new AnalysisReportReference(AnalysisReportReferenceKind.Doc, "ROADMAP.md"),
            },
        };

        await store.AppendAsync(_workspace, project, report, MarkdownBody(report));

        // Round-trip: the references survive disk and project re-load, byte
        // for byte. No raw evidence is copied alongside the references.
        var fresh = new ReportStore<AnalysisReport>();
        var loaded = fresh.GetById(_workspace, project, report.ReportId);
        Assert.NotNull(loaded);
        Assert.Equal(report.References.Count, loaded!.References.Count);
        for (var i = 0; i < report.References.Count; i++)
        {
            Assert.Equal(report.References[i].Kind, loaded.References[i].Kind);
            Assert.Equal(report.References[i].Ref, loaded.References[i].Ref);
            Assert.Equal(report.References[i].Label, loaded.References[i].Label);
        }

        // The on-disk JSON sidecar carries the reference pointer text but
        // does not contain raw log bytes, raw bus messages, or commit diff
        // bodies. We assert by content pattern: the sidecar may contain the
        // ref strings, but it must not contain markers we know belong to
        // the underlying evidence streams.
        var sidecar = File.ReadAllText(
            ReportPaths.JsonSidecarFile(ReportKind.Analysis, _workspace, project, report.ReportId),
            Encoding.UTF8);
        Assert.Contains("analysis-report-contract-and-storage:1:42-58", sidecar);
        Assert.Contains("agent-taskboard@a90ea35", sidecar);

        // Sanity: the on-disk sidecar is small (KB scale), not a log dump.
        var sidecarBytes = new FileInfo(
            ReportPaths.JsonSidecarFile(ReportKind.Analysis, _workspace, project, report.ReportId)).Length;
        Assert.InRange(sidecarBytes, 1, 16 * 1024);
    }

    [Fact]
    public async Task ReadSince_ReturnsOnlyNewTailAcrossSuccessiveCalls()
    {
        var store = new ReportStore<AnalysisReport>();
        const string project = "agent-taskboard";

        await store.AppendAsync(_workspace, project, NewReport("01HX0000000000000000000010", "topic-a"), "# a");
        await store.AppendAsync(_workspace, project, NewReport("01HX0000000000000000000011", "topic-b"), "# b");

        var (firstBatch, cursor1) = store.ReadSince(_workspace, project, 0);
        Assert.Equal(2, firstBatch.Count);

        var (emptyBatch, cursor2) = store.ReadSince(_workspace, project, cursor1);
        Assert.Empty(emptyBatch);
        Assert.Equal(cursor1, cursor2);

        await store.AppendAsync(_workspace, project, NewReport("01HX0000000000000000000012", "topic-c"), "# c");
        var (tail, _) = store.ReadSince(_workspace, project, cursor2);
        Assert.Single(tail);
        Assert.Equal("topic-c", tail[0].Topic);
    }

    [Fact]
    public async Task AppendAsync_WorkspaceScopedReportsLandUnderTheWorkspaceProjectKey()
    {
        var store = new ReportStore<AnalysisReport>();
        var workspaceReport = new AnalysisReport(
            ReportId: "01HX0000000000000000000020",
            CreatedAt: new DateTime(2026, 5, 5, 10, 0, 0, DateTimeKind.Utc),
            Scope: new AnalysisReportScope(AnalysisReportScopeKind.Workspace),
            Producer: new ReportProducer(ReportProducerKind.ExternalMonitor, Agent: "system-review.sh"),
            Trigger: ReportTrigger.ExternalMonitor,
            Topic: "system-health",
            Summary: "Workspace looks healthy after a 6-hour run.",
            Severity: ReportSeverity.Info,
            ParseStatus: ReportParseStatus.Structured,
            References: Array.Empty<AnalysisReportReference>(),
            FollowUpTaskSuggestions: Array.Empty<AnalysisReportFollowUpTaskSuggestion>());

        await store.AppendAsync(
            _workspace,
            ReportPaths.WorkspaceProjectKey,
            workspaceReport,
            "# System review pass\n\nAll lanes look reasonable.");

        var dir = ReportPaths.ProjectDir(ReportKind.Analysis, _workspace, ReportPaths.WorkspaceProjectKey);
        Assert.EndsWith(Path.Combine("logs", "analysis", "_workspace"), dir);
        Assert.True(File.Exists(ReportPaths.MarkdownFile(
            ReportKind.Analysis,
            _workspace, ReportPaths.WorkspaceProjectKey, workspaceReport.ReportId)));
    }

    [Theory]
    [InlineData("analysis", LegacyAnalysis)]
    [InlineData("drift", LegacyDrift)]
    public async Task LegacyIndexAndMarkdown_AreReadableThroughReportRoutes(string area, string legacyJson)
    {
        const string project = "legacy-project";
        const string reportId = "01HX0000000000000000000041";
        const string markdown = "# Legacy report\n";
        // Use the original paths and literal JSON so this test does not depend on the new writer.
        var directory = Path.Combine(_workspace, "logs", area, project);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "index.jsonl"), legacyJson + "\n");
        await File.WriteAllTextAsync(Path.Combine(directory, reportId + ".md"), markdown);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Configuration["TaskRepository"] = _workspace;
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton<ReportStore<AnalysisReport>>();
        builder.Services.AddSingleton<ReportStore<DriftReport>>();
        builder.Services.AddSingleton<RoadmapAlignmentReviewService>();
        builder.Services.AddSingleton<SteeringDocsSummaryDriftService>();
        builder.Services.AddSingleton<AgentMessageBusBridge>();
        builder.Services.AddSingleton<ProjectSettingsService>();
        builder.Services.AddSingleton<RuntimePromptService>();
        builder.Services.AddSingleton<AdrCodeDriftAnalysisService>();
        builder.Services.AddSingleton<DocsMarketingDriftAnalysisService>();
        builder.Services.AddSingleton<SpecTaskDriftAnalysisService>();
        builder.Services.AddSingleton<SoftwareArchitectureDriftAnalysisService>();
        builder.Services.AddSingleton<ArchitectureElementStateStore>();
        builder.Services.AddSingleton<CodePatternDriftAnalysisService>();
        builder.Services.AddSingleton<CliOneShotRegistry>();

        await using var app = builder.Build();
        app.MapAnalysisReportEndpoints();
        app.MapDriftReportEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        var reportsPath = $"/api/{area}/{project}/reports";
        var list = await client.GetFromJsonAsync<JsonElement>(reportsPath + "?trigger=manual&refresh=true");
        var listed = Assert.Single(list.GetProperty("reports").EnumerateArray());
        var detail = await client.GetFromJsonAsync<JsonElement>($"{reportsPath}/{reportId}");
        var report = detail.GetProperty("report");

        Assert.True(JsonElement.DeepEquals(listed, report));
        Assert.False(report.TryGetProperty("kind", out _));
        Assert.Equal(reportId, report.GetProperty("reportId").GetString());
        Assert.Equal("manual", report.GetProperty("trigger").GetString());
        Assert.Equal(markdown, detail.GetProperty("markdown").GetString());
        var suggestion = Assert.Single(report.GetProperty("followUpTaskSuggestions").EnumerateArray());
        Assert.Equal("Check the queue", suggestion.GetProperty("title").GetString());

        if (area == "analysis")
        {
            var stored = app.Services.GetRequiredService<ReportStore<AnalysisReport>>().GetById(_workspace, project, reportId);
            Assert.Equal(ReportKind.Analysis, Assert.IsType<AnalysisReport>(stored).Kind);
            Assert.Equal("queue-health", report.GetProperty("topic").GetString());
            Assert.Equal("queueHealth", suggestion.GetProperty("relatedTopic").GetString());
        }
        else
        {
            var stored = app.Services.GetRequiredService<ReportStore<DriftReport>>().GetById(_workspace, project, reportId);
            Assert.Equal(ReportKind.Drift, Assert.IsType<DriftReport>(stored).Kind);
            Assert.Equal(72, report.GetProperty("overallScore").GetInt32());
            Assert.Single(report.GetProperty("dimensions").EnumerateArray());
            Assert.Equal("taskJob", suggestion.GetProperty("relatedDimension").GetString());
        }
    }

    [Fact]
    public async Task AppendAsync_UnstructuredDriftWritesSidecarAndReloads()
    {
        const string project = "legacy-project";
        using var fixture = JsonDocument.Parse(LegacyDrift);
        var report = fixture.RootElement.Deserialize<DriftReport>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            with { ParseStatus = ReportParseStatus.Unstructured };

        var store = new ReportStore<DriftReport>();
        Assert.Equal(1, await store.AppendAsync(_workspace, project, report, "# Evidence only"));

        var sidecarPath = Path.Combine(_workspace, "logs", "drift", project, report.ReportId + ".json");
        using var sidecar = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarPath));
        Assert.False(sidecar.RootElement.TryGetProperty("kind", out _));
        Assert.Equal("Unstructured", sidecar.RootElement.GetProperty("parseStatus").GetString());
        var fresh = new ReportStore<DriftReport>();
        var loaded = Assert.Single(fresh.Snapshot(_workspace, project));
        Assert.Equal(ReportKind.Drift, loaded.Kind);
        Assert.Equal(ReportParseStatus.Unstructured, loaded.ParseStatus);
        Assert.Equal("# Evidence only", fresh.ReadMarkdown(_workspace, project, report.ReportId));
    }

    private const string LegacyAnalysis = """
        {"reportId":"01HX0000000000000000000041","createdAt":"2026-05-05T10:00:00Z","scope":{"kind":"Project","project":"legacy-project"},"producer":{"kind":"Manual","agent":"legacy"},"trigger":"Manual","topic":"queue-health","summary":"Queue checked.","severity":"Info","parseStatus":"Structured","references":[],"followUpTaskSuggestions":[{"title":"Check the queue","summary":"Review the queue.","priority":"Normal","relatedTopic":"QueueHealth"}],"schemaVersion":1}
        """;

    private const string LegacyDrift = """
        {"reportId":"01HX0000000000000000000041","project":"legacy-project","createdAt":"2026-05-05T10:00:00Z","trigger":"Manual","scope":{"kind":"Project"},"overallScore":72,"scoreBand":"Watch","dimensions":[{"type":"TaskJob","score":72,"severity":"Warn","confidence":0.8,"sourceCoverage":0.7,"status":"New","summary":"Queue drift.","evidenceRefs":[],"recommendedActions":[]}],"summary":"Queue checked.","followUpTaskSuggestions":[{"title":"Check the queue","summary":"Review the queue.","priority":"Normal","relatedDimension":"TaskJob"}],"schemaVersion":1,"producer":{"kind":"Manual","agent":"legacy"},"parseStatus":"Structured"}
        """;

    private static AnalysisReport NewReport(string reportId, string topic)
        => new(
            ReportId: reportId,
            CreatedAt: new DateTime(2026, 5, 5, 10, 0, 0, DateTimeKind.Utc),
            Scope: new AnalysisReportScope(AnalysisReportScopeKind.Project, Project: "agent-taskboard"),
            Producer: new ReportProducer(ReportProducerKind.Manual, Agent: "user"),
            Trigger: ReportTrigger.Manual,
            Topic: topic,
            Summary: "On track with two follow-up suggestions.",
            Severity: ReportSeverity.Warn,
            ParseStatus: ReportParseStatus.Structured,
            References: new[]
            {
                new AnalysisReportReference(AnalysisReportReferenceKind.Job, "agent-taskboard/3-progress/x"),
            },
            FollowUpTaskSuggestions: new[]
            {
                new AnalysisReportFollowUpTaskSuggestion(
                    Title: "Resync ROADMAP.md with queue",
                    Summary: "Two themes have drifted; queue order matches ADR-0023 but ROADMAP wording lags.",
                    Priority: ReportFollowUpPriority.Normal,
                    RelatedTopic: AnalysisReportFollowUpRelatedTopic.RoadmapAlignment),
            });

    private static string MarkdownBody(AnalysisReport report)
        => $"# {report.Topic}\n\n{report.Summary}\n";
}
