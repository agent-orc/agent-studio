using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunner;
using AgentStudio.Integration;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

[Collection(HostProcessReapCollection.Name)]
public sealed class PostMergeRunIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-integration-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Dedicated_read_only_container_runs_a_suite_and_reaps_its_detached_child()
    {
        PlatformGate.LinuxOnly("uses a read-only cgroup v2 mount");
        Skip.If(!File.ReadLines("/proc/self/mountinfo").Any(line =>
            line.Contains(" /sys/fs/cgroup ro,", StringComparison.Ordinal))
            || TestCommandEnvelope.MemoryLimitBytes("/sys/fs/cgroup") is not > 0, "Requires a finite read-only container.");
        var container = Assert.IsType<PostMergeContainer>(PostMergeContainer.Detect(delegated: false, dedicated: true));
        const string suite = """
            test "$TEST_ENVELOPE_CGROUP" = container && test -d "$HOME" && test -d "$TMPDIR" || exit 1
            node -e '
              const read = require("node:fs").readFileSync
              const assert = require("node:assert")
              require("node:test")("finite cgroup", () => {
                assert(Number(read("/sys/fs/cgroup/memory.max")) > 0)
                const journal = JSON.parse(read(".post-merge-journal.json"))
                assert(journal.inFlight)
                assert.equal(journal.containerCommandId.replaceAll("-", ""), process.env.SharedCompilationId)
              })
            ' || exit 1
            setsid env -i sh -c 'echo $$ > child.pid; exec /bin/sleep 120' </dev/null >/dev/null 2>&1 &
            for attempt in 1 2 3 4 5 6 7 8 9 10; do
              [ -s child.pid ] && break
              sleep 0.1
            done
            test -s child.pid
            """;
        var fixture = DurableFixture(routine: suite, suiteOnly: true);
        var checkout = Path.Combine(_root, "durable");
        await Git(checkout, "init", "--quiet", "-b", "develop");
        await Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "suite fixture");
        using var http = fixture.Http;
        var host = new RunnerOptions
        {
            ServerUrl = "http://fake/", RunnerId = "runner", RunnerName = "fixture",
            Hostname = "host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
            PostMergeDedicated = true, CheckContainer = container,
        };
        var worker = new PostMergeRunCommand(new("demo", Path.Combine(_root, "durable"), "http://test/", "develop",
            "origin", "unused", "window", 1, TimeSpan.Zero, 1, [], false), TextWriter.Null, new FixedClock(), http,
            () => new(0, 0), host);
        await worker.ExecuteJournalAsync(fixture.Journal, default);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal("green", receipt.Status);
        Assert.Equal("container", receipt.Envelope!.CgroupKind);
        var memory = Assert.Single(receipt.CommandMemory!).Memory;
        Assert.Equal(TestCommandEnvelope.MemoryLimitBytes(container!.DirectoryPath), memory.MaxBytes);
        Assert.True(memory.SampledRunPeakBytes > 0);
        Assert.True(memory.HighEvents >= 0);
        if (File.Exists(Path.Combine(container.DirectoryPath, "memory.peak")))
            Assert.True(memory.ContainerLifetimePeakBytes > 0);
        else
            Assert.Null(memory.ContainerLifetimePeakBytes);
        if (File.Exists(Path.Combine(container.DirectoryPath, "memory.pressure")))
        {
            Assert.True(memory.PartialStallMicroseconds >= 0);
            Assert.True(memory.FullStallMicroseconds >= 0);
        }
        else
        {
            Assert.Null(memory.PartialStallMicroseconds);
            Assert.Null(memory.FullStallMicroseconds);
        }
        var pid = int.Parse(File.ReadAllText(Path.Combine(_root, "durable", "child.pid")).Trim());
        Assert.DoesNotContain(pid.ToString(), File.ReadLines(Path.Combine(container.DirectoryPath, "cgroup.procs")));
        if (Environment.GetEnvironmentVariable("POST_MERGE_TEST_RECEIPT") is { } path)
            File.WriteAllText(path, JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task Completed_timeout_releases_its_temp_and_preserves_its_verdict()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var workspace = Path.Combine(_root, "durable", ".post-merge-work", fixture.Journal.Owner);
        var root = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var directory = Path.Combine(root, "t0");
        var worker = DurableWorker(http, [], afterCheckpoint: _ => throw new InjectedRestart(),
            executor: (_, _) =>
            {
                File.WriteAllText(Path.Combine(directory, "test-output"), "residue");
                return Task.FromResult((124, true, "deadline reached"));
            });

        try
        {
            await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
            var saved = worker.ReadJournal().Commands[0]!;
            Assert.True(saved.TimedOut);
            Assert.Equal(124, saved.ExitCode);
            Assert.Equal("deadline reached", saved.Output);
            Assert.False(Directory.Exists(directory));
        }
        finally { ReviewAttemptTemp.Remove(root); }
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    public async Task Deadline_stops_a_real_command_before_removing_its_temp()
    {
        PlatformGate.LinuxOnly("the runner confirms process group exit through /proc");
        const string suite = """echo residue > "$TMPDIR/sample" && touch started && exec sleep 120""";
        var fixture = DurableFixture(routine: suite, suiteOnly: true);
        fixture.Journal.Fence = 0;
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        await Git(checkout, "init", "--quiet", "-b", "develop");
        await Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "suite fixture");
        var workspace = Path.Combine(checkout, ".post-merge-work", fixture.Journal.Owner);
        var root = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var clock = new FakeTimeProvider(Now);
        var worker = new PostMergeRunCommand(new("demo", checkout, "http://test/", "develop",
            "origin", "unused", "window", 1, TimeSpan.Zero, 1, [], false), TextWriter.Null,
            clock, http, () => new(0, 0));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var watcher = new FileSystemWatcher(checkout, "started");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, _) => started.TrySetResult();
        watcher.EnableRaisingEvents = true;
        var run = worker.ExecuteJournalAsync(fixture.Journal, stop.Token);
        try
        {
            await Task.WhenAny(started.Task, run).WaitAsync(stop.Token);
            if (run.IsCompleted) await run;
            var directory = Path.Combine(root, "t0");
            Assert.True(File.Exists(Path.Combine(directory, "sample")));
            clock.Advance(PostMergeDeadline.CommandLimit);
            await Assert.ThrowsAsync<TimeoutException>(() => run);
            var saved = worker.ReadJournal().Commands[0]!;
            Assert.True(saved.TimedOut);
            Assert.Equal(124, saved.ExitCode);
            Assert.Contains("time limit", saved.Output);
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            stop.Cancel();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ReviewAttemptTemp.Remove(root);
        }
    }

    [Theory]
    [InlineData(0, "passed")]
    [InlineData(1, "failed")]
    public async Task Command_temp_is_removed_after_its_log_and_report_are_saved(int exit, string outcome)
    {
        var suite = $$"""
            echo "$TMPDIR" >> command-path
            mkdir -p "$TMPDIR/ats-0123abcd/state"
            echo residue > "$TMPDIR/ats-0123abcd/state/sample"
            test -f "$TMPDIR/ats-0123abcd/state/sample" || exit 2
            echo suite-output
            printf '%s' '{"testResults":[{"name":"a.spec.ts","assertionResults":[{"fullName":"renders","status":"{{outcome}}","duration":3}]}]}' > "$AGENT_STUDIO_GATE_VITEST_REPORT"
            exit {{exit}} # test:ci
            """;
        var fixture = DurableFixture(routine: suite, suiteOnly: true);
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        await Git(checkout, "init", "--quiet", "-b", "develop");
        await Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "suite fixture");
        var worker = new PostMergeRunCommand(new("demo", checkout, "http://test/", "develop",
            "origin", "unused", "window", 1, TimeSpan.Zero, 1, [], false), TextWriter.Null,
            new FixedClock(), http, () => new(0, 0))
        {
            AfterCheckpoint = _ => throw new InjectedRestart(),
        };

        // Stop before run teardown. Only the command cleanup could have removed the folder.
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        var commands = worker.ReadJournal().Commands;
        var folders = File.ReadAllLines(Path.Combine(checkout, "command-path"));
        Assert.NotEmpty(commands);
        Assert.Equal(commands.Count, folders.Length);
        Assert.All(commands, saved =>
        {
            Assert.Equal(exit, saved!.ExitCode);
            Assert.Contains("suite-output", saved.Output);
            Assert.Equal(outcome, Assert.Single(saved.Report!.Read()!).Outcome);
        });
        Assert.Equal(folders.Length, folders.Distinct().Count());
        Assert.All(folders, folder => Assert.False(Directory.Exists(folder), folder));
    }

    [Fact]
    public async Task NightlyRunsFetchedShaEvenWhenOriginAdvancesAfterClaim()
    {
        Directory.CreateDirectory(_root);
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        var checkout = Path.Combine(_root, "checkout");
        await Git(_root, "init", "--quiet", "--bare", origin);
        await Git(_root, "init", "--quiet", "-b", "develop", seed);
        await Git(seed, "config", "user.name", "Test");
        await Git(seed, "config", "user.email", "test@example.invalid");
        Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "project.yml"), """
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - 'test -f "$HOME/prepared" && test ! -e "$TMPDIR/scratch"'
              test:
                - "git rev-parse HEAD > tested.sha"
                - 'bash .agent-studio/interface test:ci'
              lint:
            testSuites:
              - id: routine
                category: routine
                expectedDurationSeconds: 5
                command: "git rev-parse HEAD > tested.sha"
              - id: interface
                category: routine
                expectedDurationSeconds: 5
                command: 'bash .agent-studio/interface test:ci'
            cachePaths:
            capabilities: [git]
            """);
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "interface"), """
            printf '%s' '{"testResults":[{"name":"src/a.spec.ts","assertionResults":[{"fullName":"renders","status":"passed","duration":3}]}]}' > "$AGENT_STUDIO_GATE_VITEST_REPORT"
            """);
        var prepare = Path.Combine(seed, ".agent-studio", "prepare");
        ExecutableScript.Write(prepare, "#!/bin/sh\nprintf '%s\\n' \"$TEST_ENVELOPE_TEMP\" > prepared-temp\n"
            + "touch \"$HOME/prepared\" \"$TMPDIR/scratch\"\n");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "first");
        await Git(seed, "push", "--quiet", origin, "develop");
        var first = (await Git(seed, "rev-parse", "HEAD")).Trim();
        await Git(_root, "clone", "--quiet", "--branch", "develop", origin, checkout);

        var orphan = Directory.CreateDirectory(Path.Combine(checkout, ".post-merge-work", "old-owner")).FullName;
        var orphanTemp = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), orphan, "pm-");
        ReviewAttemptTemp.Ensure(orphanTemp, orphan, mustBeNew: true);
        var received = new List<PostMergeRunRecord>();
        var escalationChecks = 0;
        string? lastGreenForGet = null;
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(PostMergeProjectState.Empty("PROJ-002") with { LastGreenSha = lastGreenForGet });
            if (request.RequestUri?.AbsolutePath.EndsWith("/escalation-check", StringComparison.Ordinal) == true)
            {
                escalationChecks++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.RequestUri?.AbsolutePath.EndsWith("/window", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            var run = JsonSerializer.Deserialize<PostMergeRunRecord>(
                await request.Content!.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            received.Add(run);
            if (run.Status == "running")
            {
                File.WriteAllText(Path.Combine(seed, "after.txt"), "after fetch\n");
                await Git(seed, "add", ".");
                await Git(seed, "commit", "--quiet", "-m", "second");
                await Git(seed, "push", "--quiet", origin, "develop");
            }
            return Json(PostMergeProjectState.Empty("PROJ-002"));
        })) { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions("Agent Studio", checkout, "http://test/",
            "develop", "origin", "unused", "nightly", 6, TimeSpan.Zero, 1, [], false);
        var output = new StringWriter();
        var exit = await new PostMergeRunCommand(options, output, new FixedClock(), http, () => new(0.1, 0))
            .ExecuteAsync(CancellationToken.None);

        Assert.True(exit == 0, output.ToString());
        Assert.False(Directory.Exists(orphan));
        Assert.False(Directory.Exists(orphanTemp));
        Assert.Equal(["running", "green"], received.Select(run => run.Status));
        Assert.All(received, run => Assert.Equal(first, run.TipSha));
        var report = Assert.Single(received.Last().Reports!).Value;
        Assert.Equal(3d, Assert.Single(report.Read()!).DurationMs);
        Assert.Equal(first, File.ReadAllText(Path.Combine(checkout, "tested.sha")).Trim());
        var temp = File.ReadAllText(Path.Combine(checkout, "prepared-temp")).Trim();
        Assert.True(Path.IsPathFullyQualified(temp), temp);
        Assert.InRange(TempRootLengthPolicy.PredictedSuiteRootLength(temp), 1, TempRootLengthPolicy.MaxSuiteRootLength());
        Assert.False(Directory.Exists(temp), $"Delivered run retained {temp}");
        var second = (await Git(seed, "rev-parse", "HEAD")).Trim();
        Assert.NotEqual(first, second);

        lastGreenForGet = second;
        Assert.Equal(0, await new PostMergeRunCommand(options with { Mode = "window" }, output, new FixedClock(), http,
            () => new(0.1, 0)).ExecuteAsync(CancellationToken.None));
        Assert.Equal("skipped", received[^1].Status);
        Assert.Equal(2, escalationChecks);
        Assert.Equal(second, received[^1].TipSha);
        Assert.Equal(first, File.ReadAllText(Path.Combine(checkout, "tested.sha")).Trim());
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "night")]
    [InlineData(true, "removed")]
    public async Task A_fresh_run_request_measures_a_tip_that_already_has_a_receipt(bool requested, string? heldSuite)
    {
        // AGT-4760: the red window advanced LastWindowTipSha to the tip, so only a request runs it again.
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        var checkout = Path.Combine(_root, "checkout");
        await Git(_root, "init", "--quiet", "-b", "develop", seed);
        await Git(seed, "config", "user.name", "Test");
        await Git(seed, "config", "user.email", "test@example.invalid");
        Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "project.yml"), """
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - "true"
              test:
                - "sh suite.sh"
              lint:
            testSuites:
              - id: routine
                category: routine
                expectedDurationSeconds: 5
                command: "sh suite.sh"
              - id: night
                category: nightly
                expectedDurationSeconds: 5
                command: "sh suite.sh held"
              - id: other
                category: nightly
                expectedDurationSeconds: 5
                command: "sh suite.sh unrelated"
            cachePaths:
            capabilities: [git]
            """);
        var prepare = Path.Combine(seed, ".agent-studio", "prepare");
        ExecutableScript.Write(prepare, "#!/bin/sh\ntrue\n");
        File.WriteAllText(Path.Combine(seed, "suite.sh"), "#!/bin/sh\necho attempt >> attempts\nexit 0\n");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "base");
        var green = (await Git(seed, "rev-parse", "HEAD")).Trim();
        File.WriteAllText(Path.Combine(seed, "feature.txt"), "merged");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "Integrate feature");
        var tip = (await Git(seed, "rev-parse", "HEAD")).Trim();
        await Git(_root, "clone", "--quiet", "--branch", "develop", seed, checkout);
        var receipts = new List<PostMergeRunRecord>();
        var observations = new List<PostMergeWindowObservation>();
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(PostMergeProjectState.Empty("PROJ-002") with
                {
                    LastGreenSha = green, LastWindowTipSha = tip,
                    QuarantineCheckRequests = heldSuite is not null
                        ? [new(tip, Now, "held", ["q"]) { NightlySuiteIds = [heldSuite] }] : [],
                    FreshRun = heldSuite is not null ? new(tip, Now, "Studio", "held")
                        : requested ? new PostMergeFreshRunRequest(tip, Now, "owner", "Environment fault") : null,
                });
            if (request.RequestUri!.AbsolutePath.EndsWith("/window", StringComparison.Ordinal))
                observations.Add((await request.Content!.ReadFromJsonAsync<PostMergeWindowObservation>())!);
            if (request.RequestUri.AbsolutePath.EndsWith("/runs", StringComparison.Ordinal))
                receipts.Add((await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>())!);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions("demo", checkout, "http://test/", "develop", "origin", "unused",
            "window", 5, TimeSpan.FromMinutes(30), 8, [], false);
        var output = new StringWriter();
        var exit = await new PostMergeRunCommand(options, output, new FixedClock(), http, () => new(0.1, 0))
            .ExecuteAsync(CancellationToken.None);

        Assert.True(exit == 0, output.ToString());
        if (heldSuite == "removed")
        {
            Assert.Empty(receipts);
            Assert.Contains("does not declare nightly suite removed", observations.Last().AdmissionReason);
            return;
        }
        if (!requested)
        {
            Assert.Empty(receipts);
            return;
        }
        Assert.True(receipts.Select(receipt => receipt.Status).SequenceEqual(["running", "green"]), output.ToString());
        Assert.Equal(tip, receipts[^1].TipSha);
        Assert.Equal(green, receipts[^1].WindowFromSha);
        var receipt = receipts[^1];
        Assert.Equal("window", receipt.Kind);
        string[] expected = heldSuite is not null ? ["routine", "night"] : ["routine"];
        Assert.Equal(expected, receipt.SuiteSelection!.SelectedSuites);
        Assert.Equal(expected, receipt.SuiteSelection.AttemptedSuites);
        Assert.Equal(expected, receipt.Verdicts.Select(verdict => verdict.SuiteId).OfType<string>());
        Assert.DoesNotContain("sh suite.sh unrelated", receipt.Commands);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DocsOnlyWindowRepeatsRunnerFailureAndNeverBlamesTheDocsMerge(bool recovers)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        var checkout = Path.Combine(_root, "checkout");
        await Git(_root, "init", "--quiet", "-b", "develop", seed);
        await Git(seed, "config", "user.name", "Test");
        await Git(seed, "config", "user.email", "test@example.invalid");
        Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
        Directory.CreateDirectory(Path.Combine(seed, "runner.Tests"));
        File.WriteAllText(Path.Combine(seed, "runner.Tests", "Runner.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "project.yml"), """
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - "true"
              test:
                - "sh suite.sh dotnet test runner.Tests/Runner.Tests.csproj --no-build"
              lint:
            testSuites:
              - id: runner-routine
                category: routine
                expectedDurationSeconds: 5
                command: "sh suite.sh dotnet test runner.Tests/Runner.Tests.csproj --no-build"
            cachePaths:
            capabilities: [git]
            """);
        var prepare = Path.Combine(seed, ".agent-studio", "prepare");
        ExecutableScript.Write(prepare, "#!/bin/sh\ntrue\n");
        // Exercise real command dispatch while keeping the fixture independent of an SDK invocation.
        File.WriteAllText(Path.Combine(seed, "suite.sh"),
            "#!/bin/sh\ncase \"$*\" in *\"dotnet build\"*) exit 0;; esac\necho attempt >> attempts\n"
            + (recovers ? "if [ -f repeated ]; then exit 0; fi\n" : "")
            + "touch repeated\necho '  Failed Runner.Tests.NetworkRemoval(listCommand: \"exit 1\") [1 ms]'\nexit 1\n");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "base");
        var green = (await Git(seed, "rev-parse", "HEAD")).Trim();
        Directory.CreateDirectory(Path.Combine(seed, "docs"));
        File.WriteAllText(Path.Combine(seed, "docs", "guide.md"), "Documentation only");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "Integrate docs-only");
        await Git(_root, "clone", "--quiet", "--branch", "develop", seed, checkout);
        var receipts = new List<PostMergeRunRecord>();
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(PostMergeProjectState.Empty("PROJ-002") with
                    { LastGreenSha = green, LastWindowTipSha = green });
            if (request.RequestUri!.AbsolutePath.EndsWith("/runs", StringComparison.Ordinal))
                receipts.Add((await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>())!);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions("demo", checkout, "http://test/", "develop", "origin", "unused",
            "window", 1, TimeSpan.Zero, 8, [], false);
        var output = new StringWriter();
        var exit = await new PostMergeRunCommand(options, output, new FixedClock(), http, () => new(0.4, 4))
            .ExecuteAsync(CancellationToken.None);
        Assert.True(exit == (recovers ? 0 : 1), output.ToString());
        // RT-6 repeats a persistent failure once in the reference envelope before
        // RT-3's two last-green controls and their test-project-only build.
        Assert.Equal(recovers ? 2 : 5, File.ReadAllLines(Path.Combine(checkout, "attempts")).Length);
        var terminal = receipts[^1];
        Assert.Equal(recovers ? 0 : 1, terminal.FocusedRuns!.Count(run => run.Phase == PostMergeRunPhases.Reference));
        Assert.Equal(recovers ? "green" : "red", terminal.Status);
        Assert.Equal(recovers ? 1 : 0, terminal.FlakyCount);
        Assert.Equal(0.4, terminal.StartLoadPerCore);
        Assert.Equal(4, terminal.StartOccupiedSlots);
        if (!recovers)
        {
            Assert.NotNull(terminal.Failure);
            Assert.Empty(terminal.Failure.SuspectMerges);
            Assert.Null(terminal.Failure.AttributedMerge);
            Assert.True(terminal.Failure.NoRelevantMerges);
            Assert.Equal(PostMergeClassificationHints.Environment, terminal.Failure.Attribution!.Classification);
            Assert.Equal(["fail", "fail"], terminal.Failure.Attribution.ControlResults);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Declared_quarantine_runs_and_reports_the_failure_without_blocking_post_merge(bool fromStore)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        var checkout = Path.Combine(_root, "checkout");
        await Git(_root, "init", "--quiet", "-b", "develop", seed);
        await Git(seed, "config", "user.name", "Test");
        await Git(seed, "config", "user.email", "test@example.invalid");
        Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "project.yml"), """
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - "true"
              test:
                - "sh suite.sh"
              lint:
            testSuites:
              - id: routine
                category: routine
                expectedDurationSeconds: 5
                command: "sh suite.sh"
            cachePaths:
            capabilities: [git]
            """);
        var prepare = Path.Combine(seed, ".agent-studio", "prepare");
        ExecutableScript.Write(prepare, "#!/bin/sh\ntrue\n");
        File.WriteAllText(Path.Combine(seed, "suite.sh"), "echo '  Failed Product.Tests.Isolated [1 ms]'\nexit 1\n");
        var definition = ProjectDefinitionReader.ReadWorkspace(seed);
        Assert.True(definition.IsValid, string.Join("; ", definition.Issues.Select(issue => issue.Message)));
        if (!fromStore)
            File.WriteAllText(Path.Combine(seed, TestQuarantineFile.RelativePath),
                """{"tests":[{"test":"Product.Tests.Isolated","card":"repair","expiresOn":"2026-10-28"}]}""");
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "base");
        await Git(_root, "clone", "--quiet", "--branch", "develop", seed, checkout);
        var receipts = new List<PostMergeRunRecord>();
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(PostMergeProjectState.Empty("PROJ-002") with { Quarantines = fromStore
                    ? [new("quarantine-one", "Product.Tests.Isolated", "repair", DateOnly.MaxValue, null,
                        "confirmed twice", "held", "system:post-merge", Now, DateTimeOffset.MaxValue,
                        "fingerprint", [], ["backend/Features/Pipeline/PostMerge"])] : [] });
            if (request.RequestUri!.AbsolutePath.EndsWith("/runs", StringComparison.Ordinal))
                receipts.Add((await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>())!);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions("demo", checkout, "http://test/", "develop", "origin", "unused",
            "nightly", 1, TimeSpan.Zero, 8, [], false);
        var output = new StringWriter();
        var exit = await new PostMergeRunCommand(options, output, new FixedClock(), http, () => new(0, 0))
            .ExecuteAsync(CancellationToken.None);
        Assert.True(exit == 0, output.ToString());
        var run = receipts[^1];
        Assert.Equal("green", run.Status);
        var test = Assert.Single(run.TestVerdicts!);
        Assert.Equal("Product.Tests.Isolated", test.Test);
        Assert.True(test.Quarantined);
        Assert.Contains(run.Verdicts, verdict => verdict.OutputTail?.Contains("Product.Tests.Isolated", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(run.Verdicts, verdict => verdict.Retried);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LintReceiptRecordsTapDiagnosticsAndOnlyConfirmsObservedRepeats(bool reproduced)
    {
        const string lint = "bash scripts/npm-frontend.sh run lint";
        const string tap = """
            TAP version 13
            # Subtest: rotates (false)
            not ok 1 - rotates (false)
              ---
              duration_ms: 1.2
              error: 'listen EADDRINUSE: address already in use'
              ...
            not ok 2 - pending # TODO later
            not ok 3 - renewal
              ---
              error: |-
                test timed out after 60000ms
                not ok 99 - quoted test output
              ...
            """;
        var initial = tap + "\n#" + new string('x', 3000);
        var receipt = await LintReceiptAsync(lint, initial, 1, reproduced ? initial : "lint setup failed");
        Assert.Equal("red", receipt.Status);
        var verdict = Assert.Single(receipt.Verdicts);
        Assert.True(verdict.Retried);
        Assert.Contains(verdict.SuiteId!, receipt.SuiteSelection!.SelectedSuites);
        Assert.Equal(lint, receipt.SuiteSelection.SuiteCommands[verdict.SuiteId!]);
        Assert.DoesNotContain("EADDRINUSE", verdict.OutputTail);
        if (!reproduced) Assert.Equal("lint setup failed", receipt.Failure!.LogExcerpt);
        Assert.Equal("listen EADDRINUSE: address already in use", verdict.FailureMessages!["rotates (false)"]);
        Assert.Equal("test timed out after 60000ms", verdict.FailureMessages["renewal"]);
        Assert.Equal(["rotates (false)", "renewal"], receipt.Failure!.FailingTests);
        Assert.Equal(receipt.Failure.FailingTests, receipt.TestVerdicts!.Select(test => test.Test));
        Assert.All(receipt.TestVerdicts!, test =>
        {
            Assert.Equal(["initial", "repeat"], test.Attempts.Select(attempt => attempt.Phase));
            Assert.Equal(["fail", reproduced ? "fail" : "unknown"], test.Attempts.Select(attempt => attempt.Result));
            Assert.All(test.Attempts, attempt => Assert.Equal(receipt.TipSha, attempt.Sha));
        });
    }

    [Fact]
    public async Task LintReceiptNamesTheRetryFailureAndKeepsEachMeasuredAttempt()
    {
        const string initial = """
            not ok 1 - recovered
              ---
              error: 'first attempt error'
              ...
            ok 2 - switched
            """;
        const string repeat = """
            ok 1 - recovered
            not ok 2 - switched
              ---
              error: 'second attempt error'
              ...
            not ok 3 - new failure
              ---
              error: 'only seen on repeat'
              ...
            """;
        var receipt = await LintReceiptAsync("lint", initial, 1, repeat);
        var verdict = Assert.Single(receipt.Verdicts);
        Assert.Equal(["switched", "new failure"], verdict.FailedTests);
        Assert.Equal(verdict.FailedTests, receipt.Failure!.FailingTests);
        Assert.Equal(["recovered"], verdict.FlakyTests);
        Assert.Equal("first attempt error", verdict.FailureMessages!["recovered"]);
        Assert.Equal("second attempt error", verdict.FailureMessages["switched"]);
        Assert.Equal("only seen on repeat", verdict.FailureMessages["new failure"]);
        Assert.Contains("only seen on repeat", receipt.Failure.LogExcerpt);
        var attempts = receipt.TestVerdicts!.ToDictionary(test => test.Test,
            test => test.Attempts.Select(attempt => attempt.Result).ToArray());
        Assert.Equal(["fail", "pass"], attempts["recovered"]);
        Assert.Equal(["pass", "fail"], attempts["switched"]);
        Assert.Equal(["unknown", "fail"], attempts["new failure"]);
    }

    [Fact]
    public async Task LintReceiptKeepsNewRetryFailuresWithinTheFocusedRunLimit()
    {
        var initial = string.Join("\n", Enumerable.Range(1, 64).Select(n => $"not ok {n} - initial {n}"));
        var repeat = string.Join("\n", Enumerable.Range(1, 64).Select(n => $"not ok {n} - retry {n}"));
        var receipt = await LintReceiptAsync("lint", initial, 1, repeat);
        Assert.Equal(64, Assert.Single(receipt.FocusedRuns!).Tests);
        Assert.Equal(Enumerable.Range(1, 64).Select(n => $"retry {n}"), receipt.Failure!.FailingTests);
        Assert.All(receipt.TestVerdicts!, test =>
            Assert.Equal(["unknown", "fail"], test.Attempts.Select(attempt => attempt.Result)));
    }

    [Theory]
    [InlineData("ok 1 - original # SKIP disabled", false)]
    [InlineData("not ok 1 - original # TODO later", false)]
    [InlineData("ok 1 - unrelated", false)]
    [InlineData("ok 1 - original", true)]
    [InlineData("\u001b[32mok 1 - original\u001b[0m", true)]
    public async Task SuccessfulLintRetryRequiresAnObservedPassToClearTheFailure(string repeat, bool passed)
    {
        var receipt = await LintReceiptAsync("lint", "not ok 1 - original", 0, repeat);
        var verdict = Assert.Single(receipt.Verdicts);
        Assert.Equal(passed ? "green" : "red", receipt.Status);
        Assert.Equal(passed ? [] : new[] { "original" }, verdict.FailedTests);
        Assert.Equal(passed ? new[] { "original" } : [], verdict.FlakyTests);
        var test = Assert.Single(receipt.TestVerdicts!);
        Assert.Equal(["fail", passed ? "pass" : "unknown"], test.Attempts.Select(attempt => attempt.Result));
    }

    [Theory]
    [InlineData("ok 1 - renewal # SKIP disabled", 0)]
    [InlineData("ok 1 - renewal # TODO later", 0)]
    [InlineData("not ok 1 - renewal", 1)]
    public async Task SameNamedSiblingCannotConfirmOrClearAnUnidentifiedFailure(string firstRetryPoint, int exit)
    {
        var receipt = await LintReceiptAsync("lint", "ok 1 - renewal\nnot ok 2 - renewal", exit,
            firstRetryPoint + "\nok 2 - renewal");
        Assert.Equal("red", receipt.Status);
        Assert.Empty(Assert.Single(receipt.Verdicts).FlakyTests!);
        var tests = receipt.TestVerdicts!;
        Assert.Equal(exit == 0 ? 1 : 2, tests.Count);
        Assert.All(tests, test =>
        {
            Assert.Contains("renewal", test.Test);
            Assert.Contains(test.Attempts, attempt => attempt.Result == "unknown");
            Assert.Contains(test.Attempts, attempt => attempt.Result == "fail");
        });
    }

    [Fact]
    public async Task GeneratedNamesakesCanFailAtTheSameSourceLocationOnDifferentAttempts()
    {
        const string diagnostic = "\n  ---\n  location: 'test/renew.mjs:4:1'\n  ...";
        var receipt = await LintReceiptAsync("lint", "not ok 1 - renewal" + diagnostic + "\nok 2 - renewal",
            1, "ok 1 - renewal\nnot ok 2 - renewal" + diagnostic);
        Assert.Equal(2, receipt.Failure!.FailingTests.Count);
        Assert.All(receipt.TestVerdicts!, test => Assert.Contains(test.Attempts, attempt => attempt.Result == "unknown"));
    }

    [Fact]
    public async Task SameNamedFailuresKeepTheirLocationAndErrorAcrossReorderedRetries()
    {
        static string Failure(int number, string file) => $"""
            not ok {number} - renewal
              ---
              location: 'test/{file}.mjs:1:4'
              error: '{file} error'
              ...
            """;
        var initial = string.Join("\n", Failure(1, "a"), Failure(2, "b"));
        var repeat = string.Join("\n", Failure(1, "c"), Failure(2, "a"));
        var receipt = await LintReceiptAsync("lint", initial, 1, repeat);
        var verdict = Assert.Single(receipt.Verdicts);
        Assert.Equal(3, receipt.Failure!.FailingTests.Count);
        foreach (var (file, first, retry) in new[] { ("a", "fail", "fail"), ("b", "fail", "unknown"), ("c", "unknown", "fail") })
        {
            var test = Assert.Single(receipt.TestVerdicts!, test => test.Test.Contains($"test/{file}.mjs:1:4"));
            Assert.Equal([first, retry], test.Attempts.Select(attempt => attempt.Result));
            Assert.Equal($"{file} error", verdict.FailureMessages![test.Test]);
        }
    }

    [Theory]
    [InlineData("ok 2 - renewal")]
    [InlineData("TAP version 13\n1..0\nTAP version 13\nok 1 - renewal")]
    public async Task APassInAnotherPositionCannotClearAPartialTapFailure(string repeat)
    {
        var receipt = await LintReceiptAsync("lint", "TAP version 13\nnot ok 1 - renewal", 0,
            repeat.StartsWith("TAP", StringComparison.Ordinal) ? repeat : "TAP version 13\n" + repeat);
        Assert.Equal("red", receipt.Status);
        var test = Assert.Single(receipt.TestVerdicts!);
        Assert.Equal(["fail", "unknown"], test.Attempts.Select(attempt => attempt.Result));
    }

    [Fact]
    public async Task PassingChildInAnotherSuiteCannotClearAMissingChild()
    {
        var receipt = await LintReceiptAsync("lint", "# Subtest: suite A\n    not ok 1 - renewal", 0,
            "# Subtest: suite B\n    ok 1 - renewal");
        Assert.Equal("red", receipt.Status);
        var test = Assert.Single(receipt.TestVerdicts!);
        Assert.Contains("suite A", test.Test);
        Assert.Equal(["fail", "unknown"], test.Attempts.Select(attempt => attempt.Result));
    }

    [Fact]
    public async Task NestedSummaryDoesNotConfirmDifferentFailingChildren()
    {
        static string Tap(string first, string second) => $"""
            TAP version 13
            # Subtest: outer
                # Subtest: inner
                    {first} 1 - first
                    {second} 2 - second
                    1..2
                not ok 1 - inner
                  ---
                  error: '1 subtest failed'
                  ...
                1..1
            not ok 1 - outer
            """;

        var receipt = await LintReceiptAsync("lint", Tap("not ok", "ok"), 1, Tap("ok", "not ok"));
        Assert.Equal("red", receipt.Status);
        Assert.Equal(["outer > inner > second"], receipt.Failure!.FailingTests);
        Assert.Equal(["outer > inner > first"], Assert.Single(receipt.Verdicts).FlakyTests);
        var attempts = receipt.TestVerdicts!.ToDictionary(test => test.Test,
            test => test.Attempts.Select(attempt => attempt.Result).ToArray());
        Assert.Equal(2, attempts.Count);
        Assert.Equal(["fail", "pass"], attempts["outer > inner > first"]);
        Assert.Equal(["pass", "fail"], attempts["outer > inner > second"]);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("not ok", "ok", false, 1, "red", "fail")]
    [InlineData("ok", "not ok", true, 1, "red", "pass")]
    [InlineData("ok", "ok", true, 0, "green", "pass")]
    [InlineData("skip", "ok", true, 0, "red", "unknown")]
    public async Task Tap_retry_receipt_tracks_same_named_children_through_aggregate_summaries(
        string firstRetry, string secondRetry, bool summaries, int exitCode, string status, string firstResult)
    {
        const string first = "outer > suite A > renewal";
        const string second = "outer > suite B > renewal";
        string Tap(string a, string b)
        {
            string Suite(string label, int index, string result)
            {
                var failed = result == "not ok";
                var point = result == "skip" ? "ok 1 - renewal # SKIP disabled" : $"{result} 1 - renewal";
                return $"    # Subtest: suite {label}\n        {point}\n"
                    + (failed ? $"          ---\n          error: '{label} error'\n          ...\n" : "")
                    + "        1..1\n"
                    + (failed && !summaries ? "" : $"    {(failed ? "not ok" : "ok")} {index} - suite {label}\n");
            }

            var failed = a == "not ok" || b == "not ok";
            return "TAP version 13\n# Subtest: outer\n" + Suite("A", 1, a) + Suite("B", 2, b)
                + "    1..2\n"
                + (failed && !summaries ? "" : failed
                    ? "not ok 1 - outer\n  ---\n  failureType: 'subtestsFailed'\n  error: '1 subtest failed'\n  ...\n"
                    : "ok 1 - outer\n");
        }

        var receipt = await LintReceiptAsync("lint", Tap("not ok", "ok"), exitCode, Tap(firstRetry, secondRetry));
        Assert.Equal(status, receipt.Status);
        var verdict = Assert.Single(receipt.Verdicts);
        Assert.Equal(firstResult != "pass" ? [first] : secondRetry == "not ok" ? [second] : [], verdict.FailedTests);
        Assert.Equal(firstResult == "pass" ? [first] : [], verdict.FlakyTests);
        var tests = receipt.TestVerdicts!.ToDictionary(test => test.Test,
            test => test.Attempts.Select(attempt => attempt.Result).ToArray());
        Assert.Equal(secondRetry == "not ok" ? 2 : 1, tests.Count);
        Assert.Equal(["fail", firstResult], tests[first]);
        if (secondRetry == "not ok")
        {
            Assert.Equal(["pass", "fail"], tests[second]);
            Assert.Equal("B error", verdict.FailureMessages![second]);
        }
        Assert.Equal("A error", verdict.FailureMessages![first]);
    }

    [Fact]
    public async Task SummaryOnlyRepeatLeavesMissingChildUnresolved()
    {
        const string summary = """
            not ok 1 - suite
              ---
              failureType: 'subtestsFailed'
              error: '1 subtest failed'
              ...
            """;
        var initial = "# Subtest: suite\n    not ok 1 - child\n    1..1\n" + summary;
        var receipt = await LintReceiptAsync("lint", initial, 1, summary);
        Assert.Equal(["suite > child"], receipt.Failure!.FailingTests);
        var test = Assert.Single(receipt.TestVerdicts!);
        Assert.Equal(["fail", "unknown"], test.Attempts.Select(attempt => attempt.Result));
    }

    [Theory]
    [InlineData("failureType: 'hookFailed'")]
    [InlineData("duration_ms: 1.2")]
    public async Task SuiteHookFailureKeepsItsOwnEvidenceAlongsideAFailingChild(string metadata)
    {
        var tap = $"""
            # Subtest: suite
                not ok 1 - child
                1..1
            not ok 1 - suite
              ---
              {metadata}
              error: 'after hook failed'
              ...
            """;
        var receipt = await LintReceiptAsync("lint", tap, 1, tap);
        Assert.Equal(["suite > child", "suite"], receipt.Failure!.FailingTests);
        Assert.Equal("after hook failed", Assert.Single(receipt.Verdicts).FailureMessages!["suite"]);
        Assert.All(receipt.TestVerdicts!, test =>
            Assert.Equal(["fail", "fail"], test.Attempts.Select(attempt => attempt.Result)));
    }

    private async Task<PostMergeRunRecord> LintReceiptAsync(string lint, string initial, int retryExit, string repeat)
    {
        var fixture = DurableFixture(lint);
        using var http = fixture.Http;
        var calls = new List<string>();
        Task<(int, bool, string)> Execute(string command, CancellationToken _)
        {
            calls.Add(command);
            return Task.FromResult(calls.Count == 1 ? (1, false, initial) : (retryExit, false, repeat));
        }
        await DurableWorker(http, calls, executor: Execute).ExecuteJournalAsync(fixture.Journal, default);
        Assert.Equal([lint, lint], calls);
        return Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
    }

    [Fact]
    public async Task RestartAfterSecondCommandSkipsFinishedWorkDespiteOrphanedWorktree()
    {
        var fixture = DurableFixture(nightly: true);
        using var http = fixture.Http;
        var executed = new List<string>();
        var workspace = Path.Combine(_root, "durable", ".post-merge-work", fixture.Journal.Owner);
        var temp = Path.Combine(ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-"), "t");
        var worker = DurableWorker(http, executed,
            afterCheckpoint: _ =>
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
                return executed.Count == 2 ? throw new InjectedRestart() : Task.CompletedTask;
            },
            executor: (command, _) =>
            {
                executed.Add(command);
                if (command == "build")
                {
                    var linked = Directory.CreateDirectory(Path.Combine(temp, "fixture", "linked"));
                    File.WriteAllText(Path.Combine(linked.FullName, ".git"), "gitdir: ../demo/.git/worktrees/linked\n");
                }
                return Task.FromResult((0, false, ""));
            });

        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.Equal(["build", "suite"], executed);
        Assert.NotNull(worker.ReadJournal().WorkspaceDigest);
        Assert.Equal(0, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        Assert.Equal(["build", "suite", "night"], executed);
    }

    [SkippableFact]
    public async Task AnExternalLinkInBlockedCommandTempRefusesReuseOnceAndPreservesTheTarget()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fixture uses Unix permissions and symlinks.");
        Skip.If(Environment.UserName == "root", "Root bypasses the directory write restriction.");
        var fixture = DurableFixture(nightly: true);
        using var http = fixture.Http;
        using var output = new StringWriter();
        var executed = new List<string>();
        var workspace = Path.Combine(_root, "durable", ".post-merge-work", fixture.Journal.Owner);
        var temp = Path.Combine(ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-"), "t");
        var target = Path.Combine(_root, "outside");
        File.WriteAllText(target, "keep");
        var link = Path.Combine(temp, "external");
        var worker = DurableWorker(http, executed, output: output,
            afterCheckpoint: _ => executed.Count == 2 ? throw new InjectedRestart() : Task.CompletedTask,
            executor: (command, _) =>
            {
                executed.Add(command);
                if (command == "build")
                {
                    File.CreateSymbolicLink(link, target);
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }
                return Task.FromResult((0, false, ""));
            });
        try
        {
            await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
            Assert.Null(worker.ReadJournal().WorkspaceDigest);
            Assert.Equal(target, new FileInfo(link).LinkTarget);
            var warning = Assert.Single(output.ToString().Split('\n'),
                line => line.Contains("checkpoint cannot be reused", StringComparison.Ordinal));
            Assert.Contains(link, warning);
        }
        finally
        {
            if (Directory.Exists(temp) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal(1, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        Assert.Equal(["build", "suite"], executed);
        Assert.Equal("keep", File.ReadAllText(target));
    }

    [Fact]
    public async Task RepeatedCheckpointRefusalsInTheCheckoutAreLoggedOncePerCause()
    {
        var fixture = DurableFixture(nightly: true);
        using var http = fixture.Http;
        using var output = new StringWriter();
        var executed = new List<string>();
        var worktree = Path.Combine(_root, "durable", "linked");
        var worker = DurableWorker(http, executed, output: output,
            afterCheckpoint: _ => executed.Count == 3 ? throw new InjectedRestart() : Task.CompletedTask,
            executor: (command, _) =>
            {
                executed.Add(command);
                Directory.CreateDirectory(worktree);
                File.WriteAllText(Path.Combine(worktree, ".git"), command == "night" ? "invalid" : "gitdir: ../missing\n");
                return Task.FromResult((0, false, ""));
            });

        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.Null(worker.ReadJournal().WorkspaceDigest);
        var warnings = output.ToString().Split('\n')
            .Where(line => line.Contains("checkpoint cannot be reused", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains("missing", warnings[0]);
        Assert.Contains("Invalid .git", warnings[1]);
        Assert.Equal(1, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
    }

    [Fact]
    public async Task RestartAfterCommandReconstructsLedgerWithoutRepeatingFinishedWork()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        var first = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => first.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        Assert.Equal(["build"], executed);
        var checkpoint = first.ReadJournal();
        Assert.Single(checkpoint.Commands);
        Assert.Single(checkpoint.Checkpoint!.Verdicts);
        Assert.Equal(0, await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None));
        Assert.Equal(["build", "suite"], executed);
        var state = new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002");
        Assert.Null(state.ActiveRun);
        var receipt = Assert.Single(state.Runs);
        Assert.Equal("green", receipt.Status);
        Assert.Equal(2, receipt.Verdicts.Count);
        Assert.Equal(checkpoint.Checkpoint.Verdicts[0].DurationMs, receipt.Verdicts[0].DurationMs);
    }

    [Fact]
    public async Task RestartAfterRecoveredSuiteRetainsPerTestAttemptsAndFocusedDurations()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        Task<(int, bool, string)> Execute(string command, CancellationToken _)
        {
            executed.Add(command);
            return Task.FromResult(command == "suite" && executed.Count == 2
                ? (1, false, "  Failed Product.Tests.One [1 ms]") : (0, false, ""));
        }
        var worker = DurableWorker(http, executed,
            afterCheckpoint: _ => executed.Count == 3 ? throw new InjectedRestart() : Task.CompletedTask,
            executor: Execute);
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        var saved = worker.ReadJournal().Checkpoint!;
        Assert.Single(saved.TestVerdicts!);
        Assert.Single(saved.FocusedRuns!);
        await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None);
        Assert.Equal(["build", "suite", "suite"], executed);
        var terminal = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal("green", terminal.Status);
        Assert.Equal(JsonSerializer.Serialize(saved.TestVerdicts), JsonSerializer.Serialize(terminal.TestVerdicts));
        Assert.Equal(JsonSerializer.Serialize(saved.FocusedRuns), JsonSerializer.Serialize(terminal.FocusedRuns));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedReceiptSurvivesRestartAndApiOutageBeyondThreeRetries(bool outage)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        fixture.Transport.RejectTerminal = outage;
        var first = DurableWorker(http, executed, afterTerminal: outage ? null : _ => throw new InjectedRestart());
        if (outage)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => first.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
            Assert.Equal(3, fixture.Transport.TerminalAttempts);
        }
        else await Assert.ThrowsAsync<InjectedRestart>(() => first.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        var terminal = first.ReadJournal().Terminal!;
        Assert.NotNull(terminal);
        Assert.NotNull(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").ActiveRun);
        fixture.Transport.RejectTerminal = false;
        fixture.Transport.Now = Now.AddHours(1); // Well beyond the renewable lease, below the fallback window.
        Assert.Equal(0, await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None));
        Assert.Equal(["build", "suite"], executed);
        var state = new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002");
        Assert.Null(state.ActiveRun);
        Assert.Equal(JsonSerializer.Serialize(terminal), JsonSerializer.Serialize(Assert.Single(state.Runs)));
        Assert.False(File.Exists(Path.Combine(_root, "durable", ".post-merge-journal.json")));
    }

    [Fact]
    public async Task LostTerminalAcknowledgementReplaysIdempotentlyBeforeAnyNewWork()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        fixture.Transport.LoseAcknowledgement = true;
        var worker = DurableWorker(http, executed);
        await Assert.ThrowsAsync<HttpRequestException>(() => worker.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        Assert.Null(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").ActiveRun);
        fixture.Transport.LoseAcknowledgement = false;
        await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None);
        Assert.Equal(["build", "suite"], executed);
        Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
    }

    [Theory]
    [InlineData("in-flight")]
    [InlineData("checkout")]
    [InlineData("temp")]
    public async Task InvalidOrInFlightCheckpointSettlesInfrastructureAndRetainsFinishedEvidence(string change)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        var checkout = Path.Combine(_root, "durable");
        var tempRoot = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(),
            Path.Combine(checkout, ".post-merge-work", fixture.Journal.Owner), "pm-");
        if (change == "in-flight")
        {
            var path = Path.Combine(checkout, ".post-merge-journal.json");
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            document["inFlight"] = true;
            File.WriteAllText(path, document.ToJsonString());
        }
        else
        {
            var directory = change == "temp" ? Path.Combine(tempRoot, "t") : checkout;
            File.WriteAllText(Path.Combine(directory, "build-output"), "changed after checkpoint");
        }
        Assert.Equal(1, await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None));
        Assert.False(Directory.Exists(tempRoot));
        Assert.Equal(["build"], executed);
        var state = new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002");
        Assert.Null(state.ActiveRun);
        Assert.Equal("inconclusive", state.DevelopState);
        var terminal = Assert.Single(state.Runs);
        Assert.Single(terminal.Verdicts);
        Assert.Equal(0, terminal.Verdicts[0].ExitCode);
        Assert.Null(state.LastGreenSha);
        Assert.Null(state.LastWindowTipSha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartChecksGitMetadataBesideTheCommandTempDirectory(bool changeMetadata)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        var workspace = Path.Combine(_root, "durable", ".post-merge-work", fixture.Journal.Owner);
        var tempRoot = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var gitDir = Path.Combine(tempRoot, "repo", ".git");
        var head = Path.Combine(gitDir, "HEAD");
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart(),
            executor: (command, _) =>
            {
                executed.Add(command);
                Directory.CreateDirectory(gitDir);
                File.WriteAllText(head, "ref: refs/heads/initial\n");
                return Task.FromResult((0, false, ""));
            });
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        var savedDigest = worker.ReadJournal().WorkspaceDigest;
        if (changeMetadata)
            File.WriteAllText(head, "ref: refs/heads/changed\n");
        var currentDigest = worker.WorkspaceDigest();
        var exit = await DurableWorker(http, executed).ExecuteJournalAsync(null, default);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.NotNull(savedDigest);
        Assert.Equal(changeMetadata, savedDigest != currentDigest);
        Assert.Equal(changeMetadata ? 1 : 0, exit);
        Assert.Equal(changeMetadata ? "inconclusive" : "green", receipt.Status);
        Assert.Equal(changeMetadata ? new[] { "build" } : new[] { "build", "suite" }, executed);
    }

    [SkippableTheory]
    [InlineData("ref-link", false)]
    [InlineData("ref-link", true)]
    [InlineData("external-ref-link", false)]
    [InlineData("observation-ref", true)]
    public async Task RestartChecksPinnedCheckoutRefs(string scenario, bool changeRef)
    {
        Skip.If(scenario != "observation-ref" && OperatingSystem.IsWindows(), "The fixture creates Unix symlinks.");

        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var git = Path.Combine(checkout, ".git");
        await Git(checkout, "init", "--quiet");
        var refs = Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
        var branch = Path.Combine(refs.FullName, "branch");
        var initial = Path.Combine(scenario == "external-ref-link" ? _root : checkout, "initial-ref");
        var updated = Path.Combine(checkout, "updated-ref");
        File.WriteAllText(Path.Combine(git, "HEAD"), new string('a', 40) + "\n");
        File.WriteAllText(initial, new string('a', 40) + "\n");
        File.WriteAllText(updated, new string('b', 40) + "\n");
        if (scenario != "observation-ref") File.CreateSymbolicLink(branch, initial);

        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        if (scenario == "observation-ref")
        {
            var observer = Directory.CreateDirectory(Path.Combine(git, "refs", "agent-studio"));
            File.WriteAllText(Path.Combine(observer.FullName, "post-merge-observed"), new string('b', 40) + "\n");
        }
        else if (changeRef)
        {
            File.Delete(branch);
            File.CreateSymbolicLink(branch, updated);
        }

        var invalidated = scenario == "external-ref-link" || scenario == "ref-link" && changeRef;
        var exit = await DurableWorker(http, executed).ExecuteJournalAsync(null, default);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(invalidated ? 1 : 0, exit);
        Assert.Equal(invalidated ? "inconclusive" : "green", receipt.Status);
        Assert.Equal(invalidated ? new[] { "build" } : new[] { "build", "suite" }, executed);
        Assert.Equal("build", receipt.Verdicts[0].Command);
        Assert.Equal(0, receipt.Verdicts[0].ExitCode);
    }

    [Theory]
    [InlineData("post-merge-observed.lock", true)]
    [InlineData("other-ref.lock", false)]
    public async Task RestartIgnoresOnlyTheObservationRefLock(string lockName, bool reusable)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        await Git(checkout, "init", "--quiet");

        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.NotNull(worker.ReadJournal().WorkspaceDigest);

        // Leave the loose ref lock in place while recovery scans the workspace.
        var refs = Directory.CreateDirectory(Path.Combine(checkout, ".git", "refs", "agent-studio"));
        File.WriteAllText(Path.Combine(refs.FullName, lockName), new string('b', 40) + "\n");

        Assert.Equal(reusable ? 0 : 1, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(reusable ? "green" : "inconclusive", receipt.Status);
        Assert.Equal(reusable ? new[] { "build", "suite" } : new[] { "build" }, executed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartChecksSymbolicRefsThatResolveThroughTheObservationRef(bool aliasHead)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        await Git(checkout, "init", "--quiet", "-b", "develop");
        await Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "first");
        var first = (await Git(checkout, "rev-parse", "HEAD")).Trim();
        await Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "second");
        var second = (await Git(checkout, "rev-parse", "HEAD")).Trim();
        const string observation = "refs/agent-studio/post-merge-observed";
        var alias = aliasHead ? "HEAD" : "refs/heads/observed";
        await Git(checkout, "update-ref", observation, first);
        await Git(checkout, "symbolic-ref", alias, observation);

        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.NotNull(worker.ReadJournal().WorkspaceDigest);
        await Git(checkout, "update-ref", observation, second);
        Assert.Equal(second, (await Git(checkout, "rev-parse", alias)).Trim());

        Assert.Equal(1, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal("inconclusive", receipt.Status);
        Assert.Equal(["build"], executed);
        Assert.Equal("build", Assert.Single(receipt.Verdicts).Command);
    }

    [Fact]
    public async Task ObserverFetchLeavesTaggedTipOutOfCheckpointedRefs()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var remote = Path.Combine(_root, "remote");
        await Git(_root, "init", "--quiet", "-b", "develop", remote);
        await Git(remote, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "first");
        await Git(_root, "clone", "--quiet", remote, checkout);
        await Git(remote, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "second");
        await Git(remote, "tag", "new-release");
        var tip = (await Git(remote, "rev-parse", "HEAD")).Trim();

        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.NotNull(worker.ReadJournal().WorkspaceDigest);
        using var observationHttp = new HttpClient(new Handler(request => Task.FromResult(
            request.Method == HttpMethod.Get
                ? Json(PostMergeProjectState.Empty("demo") with { LastGreenSha = tip })
                : new HttpResponseMessage(HttpStatusCode.NoContent))))
        { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions("demo", checkout, "http://test/", "develop", "origin", "unused",
            "window", 1, TimeSpan.Zero, 1, [], false) { RepositoryUrl = remote };
        using (File.Open(Path.Combine(checkout, ".post-merge-claim"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, await new PostMergeRunCommand(options, TextWriter.Null, new FixedClock(), observationHttp,
                () => new(0, 0)).ExecuteAsync(default, observeOnly: true));
        }
        Assert.Equal(tip, (await Git(checkout, "rev-parse", "refs/agent-studio/post-merge-observed")).Trim());
        Assert.Empty(await Git(checkout, "tag", "--list"));
        Assert.Equal(0, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        Assert.Equal(["build", "suite"], executed);
        Assert.Equal("green", Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs).Status);
    }

    [Theory]
    [InlineData("common", false)]
    [InlineData("common", true)]
    [InlineData("worktree", true)]
    [InlineData("conditional", true)]
    public async Task RestartChecksExternalConfigurationIncludedByLinkedWorktree(string scope, bool changeConfig)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var main = Path.Combine(checkout, "main");
        var worktree = Path.Combine(checkout, "linked");
        var externalConfig = Path.Combine(_root, "included.gitconfig");
        File.WriteAllText(externalConfig, "[fixture]\n\tvalue = before\n");
        await Git(checkout, "init", "--quiet", "-b", "develop", main);
        await Git(main, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "first");
        await Git(main, "worktree", "add", "--quiet", "-b", "linked", worktree);
        if (scope == "worktree")
            await Git(main, "config", "extensions.worktreeConfig", "true");
        await Git(worktree, "config", scope == "worktree" ? "--worktree" : "--local",
            scope == "conditional" ? "includeIf.onbranch:linked.path" : "include.path", externalConfig);
        Assert.Equal("before", (await Git(worktree, "config", "--get", "fixture.value")).Trim());

        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart());
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.NotNull(worker.ReadJournal().WorkspaceDigest);
        if (changeConfig)
        {
            File.WriteAllText(externalConfig, "[fixture]\n\tvalue = after\n");
            Assert.Equal("after", (await Git(worktree, "config", "--get", "fixture.value")).Trim());
        }

        Assert.Equal(changeConfig ? 1 : 0, await DurableWorker(http, executed).ExecuteJournalAsync(null, default));
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(changeConfig ? "inconclusive" : "green", receipt.Status);
        Assert.Equal(changeConfig ? new[] { "build" } : new[] { "build", "suite" }, executed);
        Assert.Equal("build", receipt.Verdicts[0].Command);
    }

    [SkippableTheory]
    [InlineData("owned", false)]
    [InlineData("owned", true)]
    [InlineData("external-gitdir", true)]
    [InlineData("external-commondir", true)]
    [InlineData("checkout-gitdir", true)]
    [InlineData("covered-config-link", false)]
    [InlineData("covered-config-link", true)]
    [InlineData("checkout-git-config-link", true)]
    [InlineData("checkout-bookkeeping-config-link", true)]
    [InlineData("checkout-bookkeeping-link-chain", true)]
    [InlineData("covered-worktree-config-link", false)]
    [InlineData("covered-worktree-config-link", true)]
    [InlineData("external-worktree-config-link", true)]
    public async Task RestartChecksLinkedWorktreeMetadata(string location, bool changeMetadata)
    {
        var linkedConfig = location.Contains("link", StringComparison.Ordinal);
        Skip.If(linkedConfig && OperatingSystem.IsWindows(), "The fixture creates Unix symlinks.");

        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var workspace = Path.Combine(checkout, ".post-merge-work", fixture.Journal.Owner);
        var temp = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var worktree = Path.Combine(temp, "linked");
        var common = location switch
        {
            "external-gitdir" or "external-commondir" => Path.Combine(_root, "outside.git"),
            "checkout-gitdir" => Path.Combine(checkout, ".git"),
            _ => Path.Combine(temp, "main", ".git"),
        };
        var gitDir = Path.Combine(location == "external-commondir" ? temp : common, "worktrees", "linked");
        var metadata = location switch
        {
            "covered-config-link" or "covered-worktree-config-link" or "checkout-bookkeeping-link-chain" => Path.Combine(temp, "config"),
            "external-worktree-config-link" => Path.Combine(_root, "external-config"),
            "checkout-git-config-link" => Path.Combine(checkout, ".git", "config"),
            "checkout-bookkeeping-config-link" => Path.Combine(checkout, ".post-merge-evidence", "config"),
            _ => Path.Combine(common, "refs", "heads", "linked"),
        };
        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ => throw new InjectedRestart(),
            executor: (command, _) =>
            {
                executed.Add(command);
                Directory.CreateDirectory(worktree);
                Directory.CreateDirectory(gitDir);
                Directory.CreateDirectory(Path.Combine(common, "objects"));
                Directory.CreateDirectory(Path.Combine(common, "refs"));
                Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
                var pointer = location == "external-gitdir" ? gitDir : Path.GetRelativePath(worktree, gitDir);
                File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {pointer}\n");
                File.WriteAllText(Path.Combine(gitDir, "commondir"), Path.GetRelativePath(gitDir, common) + "\n");
                File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/linked\n");
                File.WriteAllText(metadata, linkedConfig ? "[core]\n\tbare = false\n" : new string('a', 40) + "\n");
                if (linkedConfig)
                {
                    var target = metadata;
                    if (location == "checkout-bookkeeping-link-chain")
                    {
                        var evidence = Directory.CreateDirectory(Path.Combine(checkout, ".post-merge-evidence"));
                        target = Path.Combine(evidence.FullName, "config");
                        File.CreateSymbolicLink(target, metadata);
                    }
                    if (location.EndsWith("worktree-config-link", StringComparison.Ordinal))
                    {
                        File.WriteAllText(Path.Combine(common, "config"), "[extensions]\n\tworktreeConfig = true\n");
                        File.CreateSymbolicLink(Path.Combine(gitDir, "config.worktree"), target);
                    }
                    else File.CreateSymbolicLink(Path.Combine(common, "config"), target);
                }
                return Task.FromResult((0, false, ""));
            });

        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        var covered = location is "owned" or "covered-config-link" or "covered-worktree-config-link";
        Assert.Equal(covered, worker.ReadJournal().WorkspaceDigest is not null);
        if (changeMetadata)
            File.WriteAllText(metadata, linkedConfig ? "[core]\n\tbare = true\n" : new string('b', 40) + "\n");

        var exit = await DurableWorker(http, executed).ExecuteJournalAsync(null, default);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(changeMetadata ? 1 : 0, exit);
        Assert.Equal(changeMetadata ? "inconclusive" : "green", receipt.Status);
        Assert.Equal(0, receipt.Verdicts[0].ExitCode);
        Assert.Equal(changeMetadata ? new[] { "build" } : new[] { "build", "suite" }, executed);
    }

    [Fact]
    public async Task UndeliveredOutboxBlocksExecutionWhileApiIsStillUnavailable()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        fixture.Transport.RejectTerminal = true;
        var first = DurableWorker(http, executed);
        await Assert.ThrowsAsync<HttpRequestException>(() => first.ExecuteJournalAsync(fixture.Journal, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => DurableWorker(http, executed).ExecuteAsync(CancellationToken.None));
        Assert.Equal(["build", "suite"], executed);
        Assert.NotNull(first.ReadJournal().Terminal);
        Assert.NotNull(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").ActiveRun);
        fixture.Transport.RejectTerminal = false;
        Assert.Equal(0, await DurableWorker(http, executed).ExecuteAsync(CancellationToken.None));
        Assert.Equal(["build", "suite"], executed);
    }

    [Fact]
    public async Task RenewalFailureCancelsCommandAndRecoverySettlesItsInterruption()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        var clock = new FakeTimeProvider(Now);
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(int, bool, string)> Command(string command, CancellationToken ct)
        {
            executed.Add(command);
            begun.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (0, false, "");
        }
        fixture.Transport.RejectRenewal = true;
        var worker = DurableWorker(http, executed, executor: Command, clock: clock);
        var execution = worker.ExecuteJournalAsync(fixture.Journal, CancellationToken.None);
        await begun.Task;
        // AGT-5677: a refused connection is tried again until the custody is about to expire.
        clock.Advance(PostMergeCustodyPolicy.LeaseDuration - PostMergeRenewalPolicy.SafetyMargin);
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => execution);
        Assert.StartsWith("run custody renewal failed: attempts: 1, last success 90 s ago", failure.Message);
        Assert.True(worker.ReadJournal().InFlight);
        Assert.NotNull(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").ActiveRun);
        fixture.Transport.RejectRenewal = false;
        await DurableWorker(http, executed).ExecuteJournalAsync(null, CancellationToken.None);
        var settled = new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002");
        Assert.Null(settled.ActiveRun);
        Assert.Equal("inconclusive", Assert.Single(settled.Runs).Status);
        Assert.Equal(["build"], executed);
    }

    [Fact]
    public async Task TheCustodyOfASuppliedJournalCountsFromItsRecordedStart()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        fixture.Transport.RejectRenewal = true;
        // The run started a minute ago, so 60 of the 120 seconds are left and the margin of the rest is 15.
        var clock = new FakeTimeProvider(Now.AddMinutes(1));
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = DurableWorker(http, [], clock: clock, executor: async (_, ct) =>
        {
            begun.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (0, false, "");
        });
        var execution = worker.ExecuteJournalAsync(fixture.Journal, default);
        await begun.Task.WaitAsync(TimeSpan.FromSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(45));

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => execution.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.StartsWith("run custody renewal failed: attempts: 1, last success 45 s ago", failure.Message);
        Assert.True(clock.GetUtcNow() < Now + PostMergeCustodyPolicy.LeaseDuration);
    }

    [Theory]
    // The whole command is repeated, or only its failed test; the repeat passes or fails again.
    [InlineData("suite", true)]
    [InlineData("suite", false)]
    [InlineData("dotnet test a.csproj --no-build", true)]
    [InlineData("dotnet test a.csproj --no-build", false)]
    public async Task ARepeatedVerdictKeepsItsSuiteInTheTerminalReceipt(string command, bool recovers)
    {
        var fixture = DurableFixture(routine: command);
        using var http = fixture.Http;
        var calls = new List<string>();
        Task<(int, bool, string)> Execute(string executed, CancellationToken _)
        {
            calls.Add(executed);
            return Task.FromResult(executed == "build" || recovers && calls.Count > 2
                ? (0, false, "") : (1, false, "  Failed Product.Tests.One [1 ms]"));
        }
        await DurableWorker(http, calls, executor: Execute).ExecuteJournalAsync(fixture.Journal, default);

        Assert.Equal(command != "suite", calls[2].Contains("--filter", StringComparison.Ordinal));
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(recovers ? "green" : "red", receipt.Status);
        var verdict = Assert.Single(receipt.Verdicts, verdict => verdict.Command == command);
        Assert.True(verdict.Retried);
        Assert.Equal("routine", verdict.SuiteId);
        Assert.Equal(recovers ? null : "routine", receipt.Failure?.SuiteId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestoredCommandNamesTheFailedTestsOfItsReport(bool interrupted)
    {
        const string command = "dotnet test a.csproj --no-build";
        const string test = "Product.Tests.Early.Breaks";
        var fixture = DurableFixture(routine: command);
        using var http = fixture.Http;
        var calls = new List<string>();
        Task<(int, bool, string)> Execute(string executed, CancellationToken _)
        {
            calls.Add(executed);
            return Task.FromResult((executed == command ? 1 : 0, false, ""));
        }
        var worker = DurableWorker(http, calls, executor: Execute,
            afterCheckpoint: _ => calls.Count == 3 ? throw new InjectedRestart() : Task.CompletedTask,
            report: executed => executed == command
                ? FullCheckReport.Pack("a", [new("Product.Tests.Early", test + "(value: 1)", "failed", 1, "Early error")]) : null);
        await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.Equal(["build", command, command + $" --filter \"FullyQualifiedName~{test}\""], calls);
        var saved = worker.ReadJournal().Checkpoint!;
        if (interrupted)
        {
            // The process ended after the command result was saved and before its verdict was.
            var path = Path.Combine(_root, "durable", ".post-merge-journal.json");
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            document["inFlight"] = true;
            document["checkpoint"] = null;
            File.WriteAllText(path, document.ToJsonString());
        }

        await DurableWorker(http, calls, executor: Execute).ExecuteJournalAsync(null, default);

        Assert.Equal(3, calls.Count);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        var verdict = Assert.Single(receipt.Verdicts, verdict => verdict.Command == command);
        Assert.Equal("Early error", verdict.FailureMessages![test]);
        Assert.Equal([test], interrupted ? verdict.FailedTests : verdict.FlakyTests);
        Assert.Equal(interrupted ? "inconclusive" : "green", receipt.Status);
        if (!interrupted)
            Assert.Equal(JsonSerializer.Serialize(saved.TestVerdicts), JsonSerializer.Serialize(receipt.TestVerdicts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFirstBucketStillDeliversTheComplementShard(bool interrupt)
    {
        const string command = "dotnet test a.csproj --no-build";
        var fixture = DurableFixture(nightly: true, routine: command);
        using var http = fixture.Http;
        var shardRoot = Path.Combine(Path.GetTempPath(), "post-merge-" + fixture.Journal.Started.Id);
        try
        {
            Task<(int, bool, string)> Execute(string executed, CancellationToken _)
            {
                if (executed.EndsWith("--list-tests", StringComparison.Ordinal))
                    return Task.FromResult((0, false, "  A.Type0.Test\n  A.Type1.Test"));
                if (interrupt && executed == "night") throw new InjectedRestart();
                return Task.FromResult((0, false, ""));
            }
            var worker = DurableWorker(http, [], executor: Execute);
            if (interrupt)
            {
                await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));
                Assert.Equal(1, await DurableWorker(http, [], executor: Execute).ExecuteJournalAsync(null, default));
            }
            else Assert.Equal(0, await worker.ExecuteJournalAsync(fixture.Journal, default));

            var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
            Assert.Equal(interrupt ? "inconclusive" : "green", receipt.Status);
            Assert.Single(receipt.Verdicts, verdict => verdict.SuiteId == "routine");
        }
        finally { if (Directory.Exists(shardRoot)) Directory.Delete(shardRoot, recursive: true); }
    }

    [Fact]
    public async Task Finished_shard_releases_its_temp_while_another_shard_is_running()
    {
        const string suite = "dotnet test a.csproj --no-build";
        var fixture = DurableFixture(nightly: true, routine: suite);
        using var http = fixture.Http;
        var workspace = Path.Combine(_root, "durable", ".post-merge-work", fixture.Journal.Owner);
        var root = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;

        async Task<(int, bool, string)> Execute(string command, CancellationToken ct)
        {
            if (command.EndsWith("--list-tests", StringComparison.Ordinal))
                return (0, false, string.Join('\n', Enumerable.Range(0, 20).Select(i => $"  A.Type{i}.Test")));
            if (!command.Contains("shard-", StringComparison.Ordinal)) return (0, false, "");
            if (Interlocked.Increment(ref running) == 1)
            {
                firstStarted.SetResult();
                await peerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return (0, false, "");
            }

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            using var watcher = new FileSystemWatcher(root, "t*") { EnableRaisingEvents = true };
            var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.Deleted += (_, _) => deleted.TrySetResult();
            var active = Directory.GetDirectories(root, "t*")
                .Where(folder => Path.GetFileName(folder) != "t").ToArray();
            foreach (var folder in active) File.WriteAllText(Path.Combine(folder, "running"), "active");
            peerStarted.SetResult();
            await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(2, active.Length);
            var remaining = Assert.Single(active, Directory.Exists);
            Assert.Equal("active", File.ReadAllText(Path.Combine(remaining, "running")));
            return (0, false, "");
        }

        var worker = DurableWorker(http, [], executor: Execute);
        Assert.Equal(0, await worker.ExecuteJournalAsync(fixture.Journal, default));
        Assert.Equal(2, running);
    }

    [Theory]
    [InlineData("night")]
    [InlineData("shard-1")]
    public async Task InterruptedRunWithShardsDeliversTheResultsOfItsFinishedCommands(string interruptAt)
    {
        const string command = "dotnet test a.csproj --no-build";
        var fixture = DurableFixture(nightly: true, routine: command);
        using var http = fixture.Http;
        var shardRoot = Path.Combine(Path.GetTempPath(), "post-merge-" + fixture.Journal.Started.Id);
        try
        {
            Task<(int, bool, string)> Execute(string executed, CancellationToken _)
            {
                if (executed.EndsWith("--list-tests", StringComparison.Ordinal))
                    return Task.FromResult((0, false, string.Join('\n', Enumerable.Range(0, 20).Select(index => $"  A.Type{index}.Test"))));
                if (executed.Contains(interruptAt, StringComparison.Ordinal)) throw new InjectedRestart();
                return Task.FromResult(executed.Contains("shard-0", StringComparison.Ordinal) || executed.Contains("--filter", StringComparison.Ordinal)
                    ? (1, false, "  Failed A.Type0.Test [1 ms]") : (0, false, ""));
            }
            var worker = DurableWorker(http, [], executor: Execute);
            await Assert.ThrowsAsync<InjectedRestart>(() => worker.ExecuteJournalAsync(fixture.Journal, default));

            Assert.Equal(1, await DurableWorker(http, [], executor: Execute).ExecuteJournalAsync(null, default));

            var state = new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002");
            Assert.Null(state.ActiveRun);
            var receipt = Assert.Single(state.Runs);
            Assert.Equal("inconclusive", receipt.Status);
            Assert.Contains("routine", receipt.SuiteSelection!.AttemptedSuites);
            var finished = interruptAt == "shard-1" ? 2 : 3;
            Assert.Equal(new[] { "build", "shard-0", "shard-1" }.Take(finished), receipt.Verdicts.Select(verdict => verdict.SuiteId is null
                ? verdict.Command : verdict.Command[verdict.Command.IndexOf("shard-", StringComparison.Ordinal)..].Split('.')[0]));
            Assert.Equal(new[] { 0, 1, 0 }.Take(finished), receipt.Verdicts.Select(verdict => verdict.ExitCode));
            Assert.Equal(["A.Type0.Test"], receipt.Verdicts[1].FailedTests);
        }
        finally { if (Directory.Exists(shardRoot)) Directory.Delete(shardRoot, recursive: true); }
    }

    [Fact]
    public async Task LostRecoveryAcknowledgementAfterLeaseExpiryGetsFreshCustodyBeforeCommands()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var executed = new List<string>();
        var recovery = Guid.NewGuid().ToString("N");
        fixture.Journal.RecoveryId = recovery;
        var store = new PostMergeRunStore(fixture.StoreRoot);
        store.RenewCustody("PROJ-002", fixture.Journal.Started.Id, fixture.Journal.Owner, 1, Now, true, recovery);
        fixture.Transport.Now = Now.AddMinutes(10);
        var worker = DurableWorker(http, executed, clock: new FakeTimeProvider(fixture.Transport.Now));
        fixture.Journal.WorkspaceDigest = worker.WorkspaceDigest();
        File.WriteAllText(Path.Combine(_root, "durable", ".post-merge-journal.json"),
            JsonSerializer.Serialize(fixture.Journal, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await worker.ExecuteJournalAsync(null, CancellationToken.None);
        var custody = new PostMergeRunStore(fixture.StoreRoot).ReadCustody("PROJ-002")!;
        Assert.Equal(3, custody.Fence);
        Assert.True(custody.ExpiresAtUtc > fixture.Transport.Now);
        Assert.Equal(["build", "suite"], executed);
        Assert.Null(store.Read("PROJ-002").ActiveRun);
    }

    [Fact]
    public async Task SpecialEntriesAreHashedWithoutOpeningAndCommandsFinish()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var other = Path.Combine(checkout, ".post-merge-work", "other", "temp");
        Directory.CreateDirectory(other);
        var executed = new List<string>();
        var worker = DurableWorker(http, executed, afterCheckpoint: _ =>
        {
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(checkout, ".post-merge-journal.json")));
            Assert.Equal(JsonValueKind.String, saved.RootElement.GetProperty("workspaceDigest").ValueKind);
            return Task.CompletedTask;
        });
        var clean = worker.WorkspaceDigest();
        var fifo = Path.Combine(other, "pipe");
        Assert.True((await ProcessRunner.RunAsync("mkfifo", [fifo], checkout, ct: default)).Success);
        var withPipe = worker.WorkspaceDigest();
        Assert.NotEqual(clean, withPipe);
        Assert.Equal(withPipe, worker.WorkspaceDigest());
        using var otherSocket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        // Bind from a short alias because the fixture's checkout path can exceed sun_path.
        var alias = Path.Combine("/tmp", "pm-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateSymbolicLink(alias, other);
        try
        {
            otherSocket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(alias, "socket")));
            var workspace = Path.Combine(checkout, ".post-merge-work", fixture.Journal.Owner);
            var temp = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
            ReviewAttemptTemp.Ensure(temp, workspace, mustBeNew: true);
            Assert.True((await ProcessRunner.RunAsync("mkfifo", [Path.Combine(temp, "pipe")], checkout, ct: default)).Success);
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(temp, "socket")));
            Assert.Equal(0, await worker.ExecuteJournalAsync(fixture.Journal, default));
            Assert.Equal(["build", "suite"], executed);
            Assert.Equal("green", Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs).Status);
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task SupersededJournalArchivesAndRemovesOwnedDirectoriesWithoutFollowingLinks()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = DurableFixture();
        using var fixtureHttp = fixture.Http;
        var checkout = Path.Combine(_root, "durable");
        var workspace = Path.Combine(checkout, ".post-merge-work", fixture.Journal.Owner);
        var temp = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        Directory.CreateDirectory(workspace);
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep"), "original");
        Directory.CreateSymbolicLink(Path.Combine(workspace, "link"), outside);
        ReviewAttemptTemp.Ensure(temp, workspace, mustBeNew: true);
        Directory.CreateSymbolicLink(Path.Combine(temp, "link"), outside);
        File.WriteAllText(Path.Combine(checkout, ".post-merge-journal.json"),
            JsonSerializer.Serialize(fixture.Journal, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Json(PostMergeProjectState.Empty("demo")))))
            { BaseAddress = new Uri("http://test/") };
        var worker = new PostMergeRunCommand(new("demo", checkout, "http://test/", "develop", "origin", "unused",
            "window", 1, TimeSpan.Zero, 1, [], false) { StateProjectId = "PROJ-002" }, TextWriter.Null,
            new FixedClock(), http);
        Assert.Equal(0, await worker.ExecuteAsync(default, recoveryOnly: true));
        Assert.False(Directory.Exists(workspace));
        Assert.False(Directory.Exists(temp));
        Assert.True(File.Exists(Path.Combine(checkout, ".post-merge-evidence", fixture.Journal.Owner + ".json")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(outside, "keep")));
    }

    [Fact]
    public async Task StalledDigestTimesOutAndReleasesCheckout()
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        var clock = new FakeTimeProvider(Now);
        var executed = new List<string>();
        var output = new StringWriter();
        using var release = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marker = Path.Combine(_root, "durable", "marker");
        File.WriteAllText(marker, "content");
        var stalled = 0;
        var sawNull = false;
        var worker = DurableWorker(http, executed, clock: clock, output: output,
            beforeDigestEntry: (entry, _) =>
            {
                if (entry != marker) return;
                var checkpoint = Interlocked.Increment(ref stalled);
                // The checksum after the command is given up, so the step calculates it again and stalls.
                if (checkpoint == 1) throw new IOException("unreadable entry");
                if (checkpoint != 2) return;
                entered.SetResult();
                release.Wait();
                returned.Set();
            },
            executor: (command, _) =>
            {
                if (command == "suite")
                {
                    using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "durable", ".post-merge-journal.json")));
                    sawNull = saved.RootElement.GetProperty("workspaceDigest").ValueKind == JsonValueKind.Null;
                }
                executed.Add(command);
                return Task.FromResult((0, false, ""));
            });
        try
        {
            var pending = Task.Run(() => worker.ExecuteJournalAsync(fixture.Journal, default));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(0, await pending.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.True(sawNull);
            Assert.Equal(["build", "suite"], executed);
            Assert.Contains("checkpoint timed out at", output.ToString());
            var nextOutput = new StringWriter();
            Assert.Equal(0, await DurableWorker(http, new(), output: nextOutput).ExecuteAsync(default, recoveryOnly: true));
            Assert.DoesNotContain("checkout already claimed", nextOutput.ToString());
        }
        finally
        {
            release.Set();
            returned.Wait(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(1, 10_000_000, "inconclusive")]
    [InlineData(0, 10_000_000, "red")]
    [InlineData(10, 9_999_999, "red")]
    public async Task FailedCommandUsesOnlyItsOwnPressure(long high, long stall, string expected)
    {
        var fixture = DurableFixture();
        using var http = fixture.Http;
        using var log = new StringWriter();
        var measured = new TestMemoryEvidence(1000, 900, 920, high, stall);
        var calls = new List<string>();
        var worker = DurableWorker(http, calls, output: log, memory: command => command == "suite"
            ? measured : new(2000, 1800, 1900, 300, 65_000_000),
            executor: (command, _) =>
            {
                calls.Add(command);
                return Task.FromResult(command == "build" ? (0, false, "") : (1, false, "test failed"));
            });
        await worker.ExecuteJournalAsync(fixture.Journal, default);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal(expected, receipt.Status);
        Assert.Equal(measured, receipt.CommandMemory![1].Memory);
        if (expected == "inconclusive")
        {
            Assert.Equal(["build", "suite"], calls);
            Assert.Equal(measured, receipt.Envelope!.Memory);
            Assert.Contains("memory.high=900", receipt.Reason);
            Assert.Contains("peak=920", receipt.Reason);
            Assert.Contains("10.000 s", receipt.Reason);
            Assert.Null(receipt.Failure);
            Assert.Null(receipt.TestVerdicts);
            Assert.Single(log.ToString().Split('\n'), line => line.Contains("command 2 memory throttled"));
        }
    }

    [Theory]
    [InlineData("suite", new[] { "build", "suite", "suite", "suite", "night", "night", "night" })]
    [InlineData("build", new[] { "build" })]
    public async Task ARedRoutineSuiteKeepsTheNightlySuitesButAFailedBuildDoesNot(string red, string[] expected)
    {
        var fixture = DurableFixture(nightly: true);
        using var http = fixture.Http;
        var calls = new List<string>();
        Task<(int, bool, string)> Execute(string command, CancellationToken _)
        {
            calls.Add(command);
            return Task.FromResult(command == "build" ? (red == "build" ? 1 : 0, false, "")
                : (1, false, command == "suite" ? "  Failed Product.Tests.Routine [1 ms]" : "  Failed Product.Tests.Process [1 ms]"));
        }
        Assert.Equal(1, await DurableWorker(http, calls, executor: Execute).ExecuteJournalAsync(fixture.Journal, default));
        // A persistent failure runs initially, as the same-tip repeat and in the reference envelope.
        Assert.Equal(expected, calls);
        var receipt = Assert.Single(new PostMergeRunStore(fixture.StoreRoot).Read("PROJ-002").Runs);
        Assert.Equal("red", receipt.Status);
        if (red == "build")
        {
            Assert.Null(receipt.TestVerdicts);
            Assert.Null(receipt.FurtherFailures);
            return;
        }
        Assert.Equal([("Product.Tests.Routine", "routine"), ("Product.Tests.Process", "nightly")],
            receipt.TestVerdicts!.Select(test => (test.Test, test.SuiteCategory)));
        Assert.Equal(["Product.Tests.Routine"], receipt.Failure!.FailingTests);
        Assert.Equal(["Product.Tests.Process"], receipt.FailureFor("night")!.FailingTests);
        Assert.Equal(["routine", "night"], receipt.SuiteSelection!.AttemptedSuites);
    }

    private PostMergeRunCommand DurableWorker(HttpClient http, List<string> executed,
        Func<CancellationToken, Task>? afterCheckpoint = null, Func<CancellationToken, Task>? afterTerminal = null,
        Func<string, CancellationToken, Task<(int ExitCode, bool TimedOut, string Output)>>? executor = null,
        TimeProvider? clock = null, TextWriter? output = null, Action<string, CancellationToken>? beforeDigestEntry = null,
        Func<string, TestMemoryEvidence?>? memory = null, Func<string, FullCheckReport?>? report = null)
        => new(new("demo", Path.Combine(_root, "durable"), "http://test/", "develop", "origin", "unused",
            "window", 1, TimeSpan.Zero, 1, [], false), output ?? TextWriter.Null, clock ?? new FixedClock(), http, () => new(0, 0))
        {
            CommandMemoryProbe = memory, CommandReportProbe = report,
            CommandExecutor = executor ?? ((command, _) => { executed.Add(command); return Task.FromResult((0, false, "")); }),
            AfterCheckpoint = afterCheckpoint, AfterTerminalPrepared = afterTerminal, BeforeDigestEntry = beforeDigestEntry,
            ReceiptDelay = (_, _) => Task.CompletedTask,
        };

    private (HttpClient Http, DurableTransport Transport, PostMergeHostJournal Journal, string StoreRoot) DurableFixture(string? lint = null, bool nightly = false,
        string? routine = null, bool suiteOnly = false)
    {
        var checkout = Path.Combine(_root, "durable");
        Directory.CreateDirectory(checkout);
        var definition = new ProjectExecutionDefinition(1, [], new Dictionary<string, string>(),
            new("", ["build"], ["suite"], lint is null ? [] : [lint]), [new("routine", "routine", 1, "suite")], [], [],
            new Dictionary<string, string>(), null, null, null, null, null);
        var run = new PostMergeRunRecord("durable-run", "demo", "window", new string('a', 40), null,
            Now, Now, 1, lint is null ? ["build", "suite"] : [lint], [], "running", Now, null)
            { SuiteSelection = new(["routine"], [], []) };
        if (nightly)
        {
            definition = definition with { TestSuites = [.. definition.TestSuites, new("night", "nightly", 1, "night")] };
            run = run with { Kind = "nightly", Commands = ["build", "suite", "night"],
                SuiteSelection = new(["routine", "night"], [], []) };
        }
        if (routine is not null)
        {
            // The expected duration gives the routine suite two shards in a nightly run.
            definition = definition with { TestSuites = [new("routine", "routine", 720, routine), .. definition.TestSuites.Skip(1)],
                Commands = definition.Commands with { Test = [routine] } };
            run = run with { Id = Guid.NewGuid().ToString("N"), Commands = [.. run.Commands.Select(item => item == "suite" ? routine : item)],
                Envelope = new(new('a', 16), new('b', 16), "worker", null, 2, null, "routine=auto,night=1", 0, null) };
        }
        if (suiteOnly)
        {
            definition = definition with { Stages = [new("routine", ProjectStageKind.Test, routine!, new(128 * 1024 * 1024))] };
            run = run with { Commands = [routine!], Envelope = null };
        }
        var owner = Guid.NewGuid().ToString("N");
        var storeRoot = Path.Combine(_root, "store");
        var store = new PostMergeRunStore(storeRoot);
        store.Record("PROJ-002", run, owner, 0, Now);
        var journal = new PostMergeHostJournal(run, PostMergeProjectState.Empty("demo"), definition, routine is null ? 1 : 2, owner) { Fence = 1 };
        var transport = new DurableTransport(storeRoot);
        return (new HttpClient(transport) { BaseAddress = new Uri("http://test/") }, transport, journal, storeRoot);
    }

    private sealed class InjectedRestart : Exception;

    // Reconstruct the authority for every request, as a new service graph would after restart.
    private sealed class DurableTransport(string storeRoot) : HttpMessageHandler
    {
        public bool RejectTerminal { get; set; }
        public bool RejectRenewal { get; set; }
        public bool LoseAcknowledgement { get; set; }
        public int TerminalAttempts { get; private set; }
        public DateTimeOffset Now { get; set; } = PostMergeRunIntegrationTests.Now;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var store = new PostMergeRunStore(storeRoot);
            var run = (await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>(ct))!;
            if (request.Headers.TryGetValues("X-Post-Merge-Operation", out var operations))
            {
                var recover = operations.Single() == "recover";
                if (RejectRenewal && !recover) return new(HttpStatusCode.ServiceUnavailable);
                var result = store.RenewCustody("PROJ-002", run.Id,
                    request.Headers.GetValues("X-Post-Merge-Owner").Single(),
                    long.Parse(request.Headers.GetValues("X-Post-Merge-Fence").Single()), Now, recover,
                    request.Headers.TryGetValues("X-Post-Merge-Recovery-Id", out var ids) ? ids.Single() : null);
                return result is null ? new(HttpStatusCode.Conflict) : Json(result);
            }
            TerminalAttempts++;
            if (RejectTerminal) return new(HttpStatusCode.ServiceUnavailable);
            var state = store.Record("PROJ-002", run, request.Headers.GetValues("X-Post-Merge-Owner").Single(),
                long.Parse(request.Headers.GetValues("X-Post-Merge-Fence").Single()), Now);
            if (LoseAcknowledgement) throw new HttpRequestException("receipt accepted; acknowledgement lost");
            return state is null ? new(HttpStatusCode.Conflict) : Json(state);
        }
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = System.Net.Http.Json.JsonContent.Create(value),
    };

    private static async Task<string> Git(string root, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, root, ct: CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
