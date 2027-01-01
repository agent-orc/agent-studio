using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4771: the docs-only view of the run-time report on fixture task
/// folders. A review settlement records whether its delivery is documentation
/// only (the <see cref="DocsOnlyDeliveryPolicy"/> path rule); the backfill
/// carries that class into the stored review breakdown; the view selects the
/// newest accepted docs-only cards and excludes a card whose accepted
/// delivery touched a non-docs path.
/// </summary>
public sealed class RunTimeDocsOnlyReportTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "run-time-docs-only-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void DocsOnlyView_MeasuresDocsDeliveriesAndExcludesACardThatTouchedCode()
    {
        var fixture = Setup();
        // AGT-10: docs only. AGT-11: the first round was docs only, the accepted
        // delivery added code. AGT-12: code. AGT-13: no change size recorded.
        SeedCard(fixture, "AGT-10", T0, docsOnly: [true]);
        SeedCard(fixture, "AGT-11", T0.AddHours(1), docsOnly: [true, false]);
        SeedCard(fixture, "AGT-12", T0.AddHours(2), docsOnly: [false]);
        SeedCard(fixture, "AGT-13", T0.AddHours(3), docsOnly: [null]);

        var backfill = fixture.Service.Backfill("Demo", "7d", T0.AddDays(1), recompute: false)!;
        Assert.Equal(5, backfill.ReviewsRecorded);
        Assert.Equal(4, backfill.IntegrationChecksRecorded);

        var report = fixture.Service.BuildDocsOnly("Demo", "all", T0.AddDays(1))!;

        Assert.Equal(4, report.CompletedCards);
        Assert.Equal(1, report.DocsOnlyCards);
        Assert.Equal(2, report.ExcludedCards);
        Assert.Equal(1, report.UnclassifiedCards);
        var row = Assert.Single(report.Rows);
        Assert.Equal("AGT-10", row.TaskKey);
        Assert.Equal(3, row.ChangedPaths);
        Assert.Equal(5 * 60, row.ReadySeconds);
        Assert.Equal((1, 15 * 60.0, 60.0, 300.0), (row.CodingRuns, row.CodingSeconds, row.CodingPreparationSeconds, row.CodingCheckSeconds));
        Assert.Equal((1, 2, 1), (row.Reviews, row.ReviewSteps, row.ReviewAspects));
        Assert.Equal(["gpt-5.4-mini"], row.ReviewModels);
        Assert.Equal(6 * 60, row.ReviewSeconds);
        Assert.Equal(60, row.ReviewCheckSeconds);
        Assert.Equal((1, 2 * 60.0), (row.IntegrationChecks, row.IntegrationSeconds));
        // Claimed at +5 min (first coding run), integrated at +35 min.
        Assert.Equal(30 * 60, row.ClaimToIntegratedSeconds);
        Assert.Equal(30 * 60, report.P50ClaimToIntegratedSeconds);
        Assert.Equal(0, report.CardsWithinTarget);

        Assert.Equal(2, report.LargestTimeSinks.Count);
        Assert.Equal(RunTimeDocsOnlyReport.Coding, report.LargestTimeSinks[0]);
        Assert.Equal(report.Stages.OrderByDescending(s => s.TotalSeconds).Select(s => s.Key), report.Stages.Select(s => s.Key));
        Assert.Equal(15 * 60, report.Stages.Single(s => s.Key == RunTimeDocsOnlyReport.Coding).P50Seconds);
    }

    [Fact]
    public void DocsOnlyView_TakesTheNewestCardsUpToTheLimitAndHonoursSince()
    {
        var fixture = Setup();
        SeedCard(fixture, "AGT-20", T0, docsOnly: [true]);
        SeedCard(fixture, "AGT-21", T0.AddHours(1), docsOnly: [true]);
        SeedCard(fixture, "AGT-22", T0.AddHours(2), docsOnly: [true]);
        fixture.Service.Backfill("Demo", "7d", T0.AddDays(1), recompute: false);

        var limited = fixture.Service.BuildDocsOnly("Demo", "all", T0.AddDays(1), limit: 2)!;
        Assert.Equal(3, limited.DocsOnlyCards);
        Assert.Equal(["AGT-22", "AGT-21"], limited.Rows.Select(r => r.TaskKey));

        // "After the deploy": only cards completed at or after the instant.
        // Completions: AGT-20 at +40 min, AGT-21 at +1 h 40 min, AGT-22 at +2 h 40 min.
        var after = fixture.Service.BuildDocsOnly("Demo", "all", T0.AddDays(1), completedSince: T0.AddHours(2))!;
        Assert.Equal(["AGT-22"], after.Rows.Select(r => r.TaskKey));
        Assert.Equal(1, after.CompletedCards);
    }

    [Fact, Trait("Category", "MachineBound")]
    public void Backfill_ClassifiesAnOlderSettlementFromItsStoredDiffAndRecomputeReplacesTheUnclassifiedBreakdown()
    {
        var (repo, baseSha, docsSha, codeSha) = Repository();

        // Settlements written before AGT-4771: a measured diff, no class.
        var fixture = Setup(repo);
        SeedCard(fixture, "AGT-30", T0, docsOnly: [null], legacy: (baseSha, docsSha));
        SeedCard(fixture, "AGT-31", T0.AddHours(1), docsOnly: [null], legacy: (baseSha, codeSha));
        // A review breakdown stored before AGT-4771 has no delivery scope.
        fixture.Store.Append(new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Review, AttemptId = "rev_AGT-30_0", TaskKey = "AGT-30", WatchPath = fixture.Watch,
            StartedAt = T0.AddMinutes(25), Finished = true, ComputedAt = T0,
        });

        var first = fixture.Service.Backfill("Demo", "7d", T0.AddDays(1), recompute: false)!;
        Assert.Equal(1, first.ReviewsRecorded);
        Assert.Null(fixture.Store.Read(null, T0.AddDays(1)).Single(r => r.AttemptId == "rev_AGT-30_0").DocsOnly);
        Assert.False(fixture.Store.Read(null, T0.AddDays(1)).Single(r => r.AttemptId == "rev_AGT-31_0").DocsOnly);

        var recomputed = fixture.Service.Backfill("Demo", "7d", T0.AddDays(1), recompute: true)!;
        Assert.Equal(1, recomputed.ReviewsRecorded);
        Assert.True(fixture.Store.Read(null, T0.AddDays(1)).Single(r => r.AttemptId == "rev_AGT-30_0").DocsOnly);

        var report = fixture.Service.BuildDocsOnly("Demo", "all", T0.AddDays(1))!;
        Assert.Equal(["AGT-30"], report.Rows.Select(r => r.TaskKey));
        Assert.Equal(1, report.ExcludedCards);
    }

    [Fact]
    public void ChangeSize_UsesFullDeliveryCountWithoutClassifyingShortenedPaths()
    {
        var fixture = Setup();
        var git = new GitService(NullLogger<GitService>.Instance, fixture.Scanner, new ConfigurationBuilder().Build());
        var report = RunTimeBreakdownTests.Report("Pass");
        report = report with { Workspace = report.Workspace with
        {
            DeliveryChangedPaths = ["README.md"],
            OriginalDeliveryChangedPathCount = 3673,
        }};
        var size = RemoteReviewChangeSizeMeter.Measure(git, null, report,
            new AgentStudio.Shared.ReviewSubjectDto("s", "r", "result", "run", "", "", [], T0), T0);
        Assert.Equal(RemoteReviewChangeSize.ReportPathsSource, size.Source);
        Assert.Equal(3673, size.ChangedPathCount);
        Assert.Null(size.DocsOnly);
    }

    [Fact, Trait("Category", "MachineBound")]
    public void ChangeSize_RecordsTheDocsOnlyClassOfTheMeasuredDiff()
    {
        var (repo, baseSha, docsSha, codeSha) = Repository();
        var fixture = Setup(repo);
        var git = new GitService(NullLogger<GitService>.Instance, fixture.Scanner, new ConfigurationBuilder().Build());
        var report = RunTimeBreakdownTests.Report("Pass");
        report = report with { Workspace = report.Workspace with { MergeBaseSha = baseSha } };
        RemoteReviewChangeSize Measure(string result) => RemoteReviewChangeSizeMeter.Measure(git, repo, report,
            new AgentStudio.Shared.ReviewSubjectDto("s", "r", result, "run", "", "", [], T0), T0);

        var docs = Measure(docsSha);
        Assert.Equal(RemoteReviewChangeSize.GitMergeBaseSource, docs.Source);
        Assert.Equal((1, true), (docs.ChangedPathCount!.Value, docs.DocsOnly!.Value));
        // The code commit sits on top of the docs commit: one docs and one code path.
        var code = Measure(codeSha);
        Assert.Equal((2, false), (code.ChangedPathCount!.Value, code.DocsOnly!.Value));
    }

    // ---- fixture ----

    private sealed record Fixture(string Watch, TaskScannerService Scanner, RunTimeStore Store, ProjectRunTimeService Service);

    private Fixture Setup(string? repository = null)
    {
        var watch = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(watch);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Demo",
            ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = watch,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var store = new RunTimeStore(Path.Combine(_root, "run-time"));
        var meter = repository is null ? null
            : new RemoteReviewChangeSizeMeter(new GitService(NullLogger<GitService>.Instance, scanner, config),
                _ => repository, NullLogger<RemoteReviewChangeSizeMeter>.Instance);
        var recorder = new RunTimeRecorder(store, scanner, NullLogger<RunTimeRecorder>.Instance,
            time: new FixedTime(T0.AddDays(1)), changeSizes: meter);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var cycleTime = new ProjectCycleTimeService(scanner, timeline,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<ProjectCycleTimeService>.Instance, runTime: store);
        return new Fixture(watch, scanner, store, new ProjectRunTimeService(store, scanner, recorder, cycleTime: cycleTime));
    }

    /// <summary>
    /// A card created at <paramref name="start"/>: Ready for 5 minutes, a
    /// 15-minute coding run, one review settlement per entry of
    /// <paramref name="docsOnly"/> (its delivery class, null for none), a
    /// 2-minute integration check ending at +35 minutes, completed at +40.
    /// </summary>
    private static void SeedCard(Fixture fixture, string key, DateTime start, bool?[] docsOnly,
        (string Base, string Result)? legacy = null)
    {
        var folder = Path.Combine(fixture.Watch, TaskStates.Completed, key);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex",
            createdAt = start, enteredLaneAt = start.AddMinutes(40),
        }, Json));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        timeline.Append(folder, new TimelineEvent
            { Ts = start, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = TaskStates.Ready } });
        timeline.Append(folder, Lane(start.AddMinutes(5), TaskStates.Ready, TaskStates.Progress));
        timeline.Append(folder, Lane(start.AddMinutes(20), TaskStates.Progress, TaskStates.AutoReview));
        timeline.Append(folder, Lane(start.AddMinutes(40), TaskStates.AutoReview, TaskStates.Completed));

        fixture.Store.Append(new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Coding, AttemptId = "run_" + key, TaskKey = key, WatchPath = fixture.Watch,
            StartedAt = start.AddMinutes(5), FinishedAt = start.AddMinutes(20), Finished = true, WallSeconds = 900,
            HasCommandEvents = true, PreparationSeconds = 60,
            Categories = new Dictionary<string, double> { [RunTimeCategories.Build] = 300, [RunTimeCategories.Model] = 600 },
            ComputedAt = T0,
        });

        for (var round = 0; round < docsOnly.Length; round++)
        {
            var reviewStart = start.AddMinutes(round == docsOnly.Length - 1 ? 25 : 21);
            var report = RunTimeBreakdownTests.Report("Pass",
                RunTimeBreakdownTests.Command("lint", "verification", "tool", "sh", ["-lc", "npm run lint"],
                    reviewStart, reviewStart.AddMinutes(1), 0),
                RunTimeBreakdownTests.Command("requirement-fit", "aspect", "agent-aspect", "codex", [],
                    reviewStart.AddMinutes(1), reviewStart.AddMinutes(6), 0, model: "gpt-5.4-mini"));
            var attemptId = $"rev_{key}_{round}";
            RemoteReviewSettlementJournal.Write(folder, new RemoteReviewSettlementEntry
            {
                AttemptId = attemptId, TaskKey = key, IdempotencyKey = "key",
                ReportSha256 = RemoteReviewSettlementJournal.Hash(report), Report = report,
                ReceivedAtUtc = reviewStart.AddMinutes(6),
                ChangeSize = legacy is { } diff
                    ? new RemoteReviewChangeSize
                    {
                        Source = RemoteReviewChangeSize.GitMergeBaseSource, ChangedPathCount = 1,
                        BaseRef = diff.Base, ResultSha = diff.Result, MeasuredAtUtc = reviewStart,
                    }
                    : docsOnly[round] is { } docs
                        ? new RemoteReviewChangeSize
                        {
                            Source = RemoteReviewChangeSize.GitMergeBaseSource, ChangedPathCount = docs ? 3 : 4,
                            MeasuredAtUtc = reviewStart, DocsOnly = docs,
                        }
                        : null,
            });
        }

        File.WriteAllText(Path.Combine(folder, PipelineExecutionLog.FileName), JsonSerializer.Serialize(new PipelineExecutionRecord
        {
            JobId = key, StartedAt = start,
            Steps =
            [
                new PipelineStepExecution
                {
                    StepId = PipelineCatalogue.MergeIntoDevelopStepId, Status = PipelineStepStatus.Passed,
                    StartedAt = start.AddMinutes(33), CompletedAt = start.AddMinutes(35), DurationMs = 120_000,
                },
            ],
        }, Json));
    }

    /// <summary>A repository with a base commit, a docs commit on top and a code commit on top of that.</summary>
    private (string Repo, string Base, string Docs, string Code) Repository()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.email", "test@example.invalid");
        Git(repo, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(repo, "README.md"), "base\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "base");
        var baseSha = Git(repo, "rev-parse", "HEAD");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "guide.md"), "guide\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "docs");
        var docsSha = Git(repo, "rev-parse", "HEAD");
        Directory.CreateDirectory(Path.Combine(repo, "backend"));
        File.WriteAllText(Path.Combine(repo, "backend", "Thing.cs"), "class Thing {}\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "code");
        var codeSha = Git(repo, "rev-parse", "HEAD");
        return (repo, baseSha, docsSha, codeSha);
    }

    private static TimelineEvent Lane(DateTime at, string from, string to) => new()
    {
        Ts = at, Kind = TimelineEventKinds.LaneChanged, Actor = "system",
        Details = new Dictionary<string, string> { ["from"] = from, ["to"] = to },
    };

    private static string Git(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
