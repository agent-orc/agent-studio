using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Locks in the Files-tab contract (F48): supported Markdown and HTML files
/// directly in the job root are surfaced with a kind classification (prompt /
/// aspect / note / other), status.md is excluded (it has its own Protocol
/// tab), and the sort order is prompt-first, then aspects alphabetical, then
/// notes, then everything else. Subfolder files are ignored.
/// </summary>
public class TaskScannerArtifactsTests : IDisposable
{
    private readonly string _watchPath;

    public TaskScannerArtifactsTests()
    {
        _watchPath = Path.Combine(Path.GetTempPath(), "agent-taskboard-tests-" + Guid.NewGuid().ToString("N"));
        foreach (var state in TaskStates.All)
        {
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_watchPath, recursive: true); } catch { /* best-effort */ }
    }

    private TaskScannerService BuildScanner(FileGenerationIndex? fileGenerationIndex = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "test",
                ["WatchPaths:0:Path"] = _watchPath
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        return new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary, fileGenerationIndex);
    }

    private string WriteJobRoot(string slug, string state = "2-ready")
    {
        var dir = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug}\",\"state\":\"{state}\",\"order\":1,\"agent\":\"copilot\"}}");
        return dir;
    }

    [Theory]
    [InlineData(TaskStates.Archive, "archive-manifest.json", false)]
    [InlineData(TaskStates.AutoReview, "lifecycle.json", false)]
    [InlineData(TaskStates.Progress, "steer-pending.json", false)]
    [InlineData(TaskStates.Ready, "pending-intent.json", false)]
    [InlineData(TaskStates.Ready, "pending-intent.json", true)]
    public void ScanAllJobsRaw_AccountsForSuccessfulBoundedSidecarReads(
        string state, string sidecar, bool oversized)
    {
        var folder = WriteJobRoot("with-sidecar", state);
        TaskJsonFile.UpdateFieldOrThrow(folder, "ownerClientId", DefaultClientIdentity.Id);
        var sidecarPath = Path.Combine(folder, sidecar);
        var contents = oversized
            ? new string('x', BoundedFileRead.EvidenceTextBytes + 1)
            : """{"note":"café"}""";
        File.WriteAllText(sidecarPath, contents, System.Text.Encoding.Unicode);
        var scanner = BuildScanner();
        var work = new TaskIndexWork();

        using (work.Begin("scan"))
            Assert.Single(scanner.ScanAllJobsRaw());

        var totals = work.Snapshot()["scan"];
        Assert.Equal(oversized ? 1 : 2, totals.Reads);
        var taskBytes = new FileInfo(Path.Combine(folder, "task.json")).Length;
        Assert.Equal(taskBytes + (oversized ? 0 : new FileInfo(sidecarPath).Length), totals.Bytes);
    }

    [Fact]
    public void ListArtifacts_OnlyPromptMd_ReturnsSingleEntryClassifiedAsPrompt()
    {
        var dir = WriteJobRoot("only-prompt");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "# task\n\nplease do the thing.");

        var response = BuildScanner().ListArtifacts("only-prompt", _watchPath);

        Assert.NotNull(response);
        Assert.Single(response!.Files);
        Assert.Equal("prompt.md", response.Files[0].Name);
        Assert.Equal(TaskArtifactKind.Prompt, response.Files[0].Kind);
        Assert.Null(response.Files[0].AspectName);
        Assert.True(response.Files[0].SizeBytes > 0);
    }

    [Fact]
    public void ListArtifacts_ExcludesStatusMd()
    {
        var dir = WriteJobRoot("with-status");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "x");
        File.WriteAllText(Path.Combine(dir, "status.md"), "should not appear");

        var response = BuildScanner().ListArtifacts("with-status", _watchPath);

        Assert.NotNull(response);
        Assert.DoesNotContain(response!.Files, f => string.Equals(f.Name, "status.md", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ListArtifacts_MultiFile_SortsPromptFirstThenAspectsThenNotesThenOther()
    {
        var dir = WriteJobRoot("multi-file");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "p");
        File.WriteAllText(Path.Combine(dir, "aspect-requirement-fit.md"), "rf");
        File.WriteAllText(Path.Combine(dir, "aspect-code-quality.md"), "cq");
        File.WriteAllText(Path.Combine(dir, "code-review-2026-06-09T12-00-00Z.md"), "cr");
        File.WriteAllText(Path.Combine(dir, "REVIEW_NOTE.md"), "rn");
        File.WriteAllText(Path.Combine(dir, "ANOTHER_NOTES.md"), "an");
        File.WriteAllText(Path.Combine(dir, "follow-up-plan.md"), "fu");
        File.WriteAllText(Path.Combine(dir, "interactive-report.HTML"), "<button>switch</button>");

        var response = BuildScanner().ListArtifacts("multi-file", _watchPath);

        Assert.NotNull(response);
        var names = response!.Files.Select(f => f.Name).ToArray();
        Assert.Equal(new[]
        {
            "prompt.md",
            "aspect-code-quality.md",
            "aspect-requirement-fit.md",
            "code-review-2026-06-09T12-00-00Z.md",
            "ANOTHER_NOTES.md",
            "REVIEW_NOTE.md",
            "follow-up-plan.md",
            "interactive-report.HTML",
        }, names);

        var aspect = response.Files.First(f => f.Name == "aspect-code-quality.md");
        Assert.Equal(TaskArtifactKind.Aspect, aspect.Kind);
        Assert.Equal("code-quality", aspect.AspectName);

        var note = response.Files.First(f => f.Name == "REVIEW_NOTE.md");
        Assert.Equal(TaskArtifactKind.Note, note.Kind);

        var codeReview = response.Files.First(f => f.Name == "code-review-2026-06-09T12-00-00Z.md");
        Assert.Equal(TaskArtifactKind.CodeReview, codeReview.Kind);

        var other = response.Files.First(f => f.Name == "follow-up-plan.md");
        Assert.Equal(TaskArtifactKind.Other, other.Kind);

        var html = response.Files.First(f => f.Name == "interactive-report.HTML");
        Assert.Equal(TaskArtifactKind.Other, html.Kind);
    }

    [Fact]
    public void ListArtifacts_IgnoresFilesInSubfolders()
    {
        var dir = WriteJobRoot("nested-md");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "p");

        var logs = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "deep-note.md"), "nope");

        var results = Path.Combine(dir, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(Path.Combine(results, "harvest.md"), "nope");

        var response = BuildScanner().ListArtifacts("nested-md", _watchPath);

        Assert.NotNull(response);
        Assert.Single(response!.Files);
        Assert.Equal("prompt.md", response.Files[0].Name);
    }

    [Fact]
    public void ListArtifacts_UnknownJob_ReturnsNull()
    {
        var response = BuildScanner().ListArtifacts("does-not-exist", _watchPath);
        Assert.Null(response);
    }

    [Fact]
    public void ReadJobFile_AllowsSupportedDocumentsInJobRoot_ButRejectsPathTraversal()
    {
        var dir = WriteJobRoot("read-aspect");
        File.WriteAllText(Path.Combine(dir, "aspect-code-quality.md"), "verdict: ok");
        File.WriteAllText(Path.Combine(dir, "exploration.htm"), "<button>switch</button>");

        // The refused files must exist: the reader also returns null for a missing file.
        var outsideJobRoot = Path.Combine(dir, "..", "escape.md");
        var inSubfolder = Path.Combine(dir, "logs", "inner.md");
        var unsupportedType = Path.Combine(dir, "not-markdown.txt");
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(outsideJobRoot, "outside the job root");
        File.WriteAllText(inSubfolder, "inside a subfolder");
        File.WriteAllText(unsupportedType, "unsupported file type");

        var scanner = BuildScanner();

        Assert.Equal("verdict: ok", scanner.ReadJobFile("read-aspect", "aspect-code-quality.md", _watchPath));
        Assert.Equal("<button>switch</button>", scanner.ReadJobFile("read-aspect", "exploration.htm", _watchPath));

        Assert.True(File.Exists(outsideJobRoot));
        Assert.True(File.Exists(inSubfolder));
        Assert.True(File.Exists(unsupportedType));
        Assert.Null(scanner.ReadJobFile("read-aspect", "../escape.md", _watchPath));
        Assert.Null(scanner.ReadJobFile("read-aspect", "logs/inner.md", _watchPath));
        Assert.Null(scanner.ReadJobFile("read-aspect", "not-markdown.txt", _watchPath));
    }

    [Fact]
    public void ListArtifacts_MergesGenerationMetadataFromSidecar()
    {
        var dir = WriteJobRoot("generated-aspect");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "p");
        File.WriteAllText(Path.Combine(dir, "aspect-code-quality.md"), "cq");
        var started = new DateTime(2026, 6, 9, 10, 0, 0, DateTimeKind.Utc);
        var index = new FileGenerationIndex(NullLogger<FileGenerationIndex>.Instance);
        index.Upsert(dir, new FileGenerationMeta
        {
            File = "aspect-code-quality.md",
            Kind = "aspect",
            Model = "claude-haiku-4-5",
            Cli = "claude",
            TokensIn = 100,
            TokensOut = 25,
            TokensTotal = 125,
            StartedAt = started,
            EndedAt = started.AddSeconds(2),
            DurationMs = 2_000,
            StepId = "aspect-code-quality",
        });

        var response = BuildScanner(index).ListArtifacts("generated-aspect", _watchPath);

        var aspect = Assert.Single(response!.Files, f => f.Name == "aspect-code-quality.md");
        Assert.NotNull(aspect.Generation);
        Assert.Equal("claude-haiku-4-5", aspect.Generation!.Model);
        Assert.Equal(125, aspect.Generation.TokensTotal);
        Assert.Equal("aspect-code-quality", aspect.Generation.StepId);
    }

    [Fact]
    public void GetJobDetail_MergesStatusGenerationMetadataFromSidecar()
    {
        var dir = WriteJobRoot("generated-status");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "p");
        File.WriteAllText(Path.Combine(dir, "status.md"), "# Status\n");
        var index = new FileGenerationIndex(NullLogger<FileGenerationIndex>.Instance);
        index.Upsert(dir, new FileGenerationMeta
        {
            File = "status.md",
            Kind = "status",
            Model = "claude-haiku-4-5",
            Cli = "claude",
            TokensIn = 42,
            TokensOut = 12,
            TokensTotal = 54,
            DurationMs = 1_250,
            StepId = "summary-generation",
        });

        var detail = BuildScanner(index).GetJobDetail("generated-status", _watchPath);

        Assert.NotNull(detail);
        Assert.NotNull(detail!.StatusGeneration);
        Assert.Equal("status.md", detail.StatusGeneration!.File);
        Assert.Equal(54, detail.StatusGeneration.TokensTotal);
    }
}
