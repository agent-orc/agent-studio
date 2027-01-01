using System.Diagnostics;
using System.Net;
using AgentStudio.Pipeline;
using ProjectDefinitionIssueText = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BuildTestGateDiagnosisWorkflowTests : IDisposable
{
    [Fact]
    public void Parsed_test_failure_overrides_unclassified_history_when_baseline_passes_and_clean_repeat_fails()
    {
        var first = new AgentStudio.TaskServer.Contracts.DeliveryFailureDiagnosisResult(
            AgentStudio.TaskServer.Contracts.DeliveryFailureDiagnosis.FirstOccurrence, 0.2,
            ["fingerprint=unavailable", "baseline=green", "clean-repeat=red"]);
        var candidate = ParsedRed();
        var green = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 1, "", "", false, false);

        var diagnosis = BuildTestGateRunner.ConfirmParsedTestDiagnosis(first, candidate, green, ParsedRed());

        Assert.Equal(AgentStudio.TaskServer.Contracts.DeliveryFailureDiagnosis.Product, diagnosis.Classification);
        Assert.True(diagnosis.ChargesCard);
        Assert.Equal(first, BuildTestGateRunner.ConfirmParsedTestDiagnosis(first, candidate, ParsedRed(), ParsedRed()));
        Assert.Equal(first, BuildTestGateRunner.ConfirmParsedTestDiagnosis(first,
            candidate with { Processes = [] }, green, ParsedRed()));
    }

    private static BuildTestGateResult ParsedRed()
        => new(BuildTestGateVerdict.Fail, 1, 1, "", "dotnet test exit 1", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Code,
            Processes = [new BuildTestGateProcessEvidence
            {
                Command = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj",
                ExitCode = 1,
                TestReport = new GateTestReport(GateTestCounts.None,
                    ["TeamMemberEndpointsTests.Activation_needs_a_step_up"]),
            }],
        };

    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "gate-diagnosis-" + Guid.NewGuid().ToString("N"));
    private string Repository => Path.Combine(_root, "repo");
    private string CacheRoot => Path.Combine(_root, "cache");
    private string VerifyLog => Path.Combine(_root, "verify-runs.txt");

    public BuildTestGateDiagnosisWorkflowTests()
    {
        Directory.CreateDirectory(Repository);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("red", "none", GateFailureClasses.IntegrationBranch)]
    [InlineData("green", "none", GateFailureClasses.Product)]
    [InlineData("unavailable", "none", GateFailureClasses.Undecidable)]
    [InlineData("other-command", "none", GateFailureClasses.Undecidable)]
    [InlineData("different-error", "none", GateFailureClasses.Undecidable)]
    [InlineData("different-error", "changed-file", GateFailureClasses.Product)]
    [InlineData("red", "both", GateFailureClasses.Environment)]
    [InlineData("green", "both", GateFailureClasses.Environment)]
    [InlineData("green", "clean-only", GateFailureClasses.Environment)]
    [InlineData("green", "clean-only-after-test", GateFailureClasses.Environment)]
    [InlineData("green", "test-name", GateFailureClasses.Product)]
    [InlineData("green", "test-assertion-tail", GateFailureClasses.Product)]
    [InlineData("red", "test-assertion", GateFailureClasses.IntegrationBranch)]
    [InlineData("unavailable", "test-assertion", GateFailureClasses.Undecidable)]
    [Trait("Category", "MachineBound")]
    public async Task Repeated_command_failure_compares_develop_and_preserves_crash_attribution(
        string baselineState, string crashMode, string expectedClass)
    {
        if (OperatingSystem.IsWindows()) return;
        var crash = crashMode is "both" or "clean-only" or "clean-only-after-test";
        Write("packages.lock.json", "{\"version\":1,\"dependencies\":{}}");
        const string definition = """
            schemaVersion: 1
            stack: [dotnet]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - sh .agent-studio/verify-build
              test:
              lint:
            testSuites:
            cachePaths: [bin]
            capabilities: [linux]
            environment:
              CI: "true"
            """;
        Write(".agent-studio/project.yml", baselineState == "other-command"
            ? definition.Replace("verify-build", "base-check", StringComparison.Ordinal) : definition);
        Write(".agent-studio/prepare", """
            #!/bin/sh
            set -eu
            mkdir -p "$NUGET_PACKAGES/example.package/1.0.0"
            printf nupkg > "$NUGET_PACKAGES/example.package/1.0.0/example.package.1.0.0.nupkg"
            printf metadata > "$NUGET_PACKAGES/example.package/1.0.0/.nupkg.metadata"
            """);
        var verify = "#!/bin/sh\n" + $"printf '%s\\n' \"$NUGET_PACKAGES\" >> '{VerifyLog}'\n";
        const string compilerCrash = "echo 'error MSB6006: csc exited with code 139' >&2\nexit 1\n";
        const string codeFailure = "echo 'persistent failure' >&2\nexit 1\n";
        var failed = crashMode switch
        {
            "both" => compilerCrash,
            "clean-only" => "case \"$NUGET_PACKAGES\" in *diagnostics*)\n" + compilerCrash + ";;\nesac\n" + codeFailure,
            "clean-only-after-test" => "case \"$NUGET_PACKAGES\" in *diagnostics*)\n" + compilerCrash + ";;\nesac\n" +
                "echo '  Failed Product.Tests.ReportsCrash [12 ms]'\nexit 1\n",
            "test-name" => "echo '  Failed Product.Tests.ReportsCrash(message: csc exited with code 139) [12 ms]'\nexit 1\n",
            "test-assertion" => "echo '  Failed Product.Tests.ReportsCrash [12 ms]'\n" +
                "echo 'Expected: System.ExecutionEngineException; JavaScript heap out of memory' >&2\nexit 1\n",
            "test-assertion-tail" => "echo '  Failed Product.Tests.ReportsCrash [12 ms]'\n" +
                "i=0; while [ \"$i\" -lt 310 ]; do echo 'assertion detail'; i=$((i + 1)); done\n" +
                "echo 'Expected: System.ExecutionEngineException'\nexit 1\n",
            "changed-file" => "echo 'changed.cs(1,1): error CS1503: wrong argument' >&2\nexit 1\n",
            _ => codeFailure,
        };
        Write(".agent-studio/base-check", verify + "exit 0\n");
        Write(".agent-studio/verify-build", verify + (baselineState == "green" ? "exit 0\n" : baselineState == "different-error" ? "echo 'different baseline failure' >&2\nexit 1\n" : failed));
        Git("init");
        Git("config", "user.email", "gate-diagnosis@example.invalid");
        Git("config", "user.name", "Gate Diagnosis Test");
        Git("add", ".");
        Git("commit", "-m", "baseline");
        var baseline = Git("rev-parse", "HEAD").Trim();
        Write(".agent-studio/project.yml", definition);
        Write(".agent-studio/verify-build", verify + failed);
        Write("changed.cs", "public class Changed {}\n");
        Git("add", ".");
        Git("commit", "-m", "candidate");
        var candidate = Git("rev-parse", "HEAD").Trim();
        // History was unavailable in AGT-5130. The repeated command alone
        // supplies the evidence, including when a baseline cannot be resolved.
        var reporter = new FingerprintReporter { FailReads = true };
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, CacheRoot, reporter);

        var request = new BuildTestGateRequest(
            Repository, candidate, "test-executor")
        {
            JobId = "AGT-gate-diagnosis",
            DiffBaseSha = baselineState == "unavailable" ? null : baseline,
        };
        var result = await runner.RunAsync(request, crashMode == "changed-file" ? ["changed.cs"] : null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(expectedClass, result.Diagnosis?.Classification);
        Assert.Equal(expectedClass == GateFailureClasses.Product, result.Diagnosis!.ChargesCard);
        Assert.Equal(crash ? BuildTestGateFailureKind.Environment : BuildTestGateFailureKind.Code, result.FailureKind);
        Assert.Contains("baseline=" + (baselineState is "other-command" or "different-error" ? "unavailable" : baselineState), result.Diagnosis.Evidence[1]);
        Assert.Contains("clean-repeat=red", result.Diagnosis.Evidence[2]);
        Assert.Contains(result.Diagnosis.Evidence,
            evidence => evidence.Contains("restored-dependency-cache=false", StringComparison.Ordinal));
        var cacheBindings = File.ReadAllLines(VerifyLog);
        var runs = baselineState == "unavailable" ? 2 : 3;
        Assert.Equal(runs, cacheBindings.Length);
        Assert.Equal(runs, cacheBindings.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(runs - 1, cacheBindings.Count(path => path.Contains(
            Path.Combine(CacheRoot, "diagnostics"), StringComparison.Ordinal)));
        Assert.Equal(1, reporter.Reads);
        Assert.Equal(1, reporter.Writes);
        Assert.NotEmpty(result.PreparationManifest!.Caches);
        if (crash)
            Assert.All(result.PreparationManifest!.Caches, entry => Assert.False(Directory.Exists(entry.EntryPath)));

        var job = Path.Combine(_root, "job");
        IntegrationGateReceipts.Record(job, "pre-develop-build-gate", result);
        var triage = GateFailureTriagePolicy.Classify(
            File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(job, "post-steps"), "*.log"))));
        Assert.Equal(expectedClass, triage.Class);
        Assert.Equal(crash ? GateEnvironmentKinds.Toolchain : null, triage.Kind);
        var blocked = MergeIntoDevelopRunner.PreMainGateBlocked(result, result.Reason);
        Assert.Equal(crash ? MergeIntoIntegrationOutcome.GateEnvironmentFailure : MergeIntoIntegrationOutcome.Error,
            blocked.Outcome);
        if (!crash) Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed, blocked.FailureCode);
        if (crashMode is "clean-only" or "clean-only-after-test")
            Assert.Contains("clean-repeat-crash-reason=", result.Reason);
        if (crashMode == "test-assertion-tail")
            Assert.DoesNotContain("Failed Product.Tests.ReportsCrash", result.Output);
        if (baselineState == "green" && !crash)
        {
            var replay = await runner.RunAsync(request, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.True(replay.Diagnosis?.Classification == GateFailureClasses.Product, replay.Reason + "\n" + replay.Output);
            Assert.Equal(GateVerdictSource.CacheHit, replay.VerdictSource);
            Assert.Contains("baseline-source=cache", replay.Diagnosis!.Evidence);
            Assert.Equal(1, replay.Reason.Split("; diagnosis=", StringSplitOptions.None).Length - 1);
            Assert.Equal(runs + 1, File.ReadAllLines(VerifyLog).Length);

            var noBaseline = await runner.RunAsync(request with { DiffBaseSha = null }, null, null,
                PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.Equal(GateVerdictSource.CacheHit, noBaseline.VerdictSource);
            Assert.Equal(GateFailureClasses.Undecidable, noBaseline.Diagnosis?.Classification);
            Assert.DoesNotContain("diagnosis=product", noBaseline.Reason);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Supplied_history_makes_a_passing_repeat_intermittent()
    {
        if (OperatingSystem.IsWindows()) return;
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build:
                - sh verify
              test: []
              lint: []
            """);
        Write(".agent-studio/prepare", "#!/bin/sh\ntrue\n");
        Write("verify", "#!/bin/sh\ntrue\n");
        SeedBaseline();
        // Red on the first run of the delivery only.
        Write("verify", $"#!/bin/sh\n[ -f '{VerifyLog}' ] && exit 0\ntouch '{VerifyLog}'\necho 'timing failure' >&2\nexit 1\n");
        Git("add", ".");
        Git("commit", "-m", "candidate");
        var reporter = new FingerprintReporter();
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, CacheRoot, reporter);
        var request = new BuildTestGateRequest(Repository, Git("rev-parse", "HEAD").Trim(), "test-executor")
        {
            JobId = "card-one", DiffBaseSha = Git("rev-parse", "integration-baseline").Trim(), DisableVerdictCache = true,
            FailureHistory = [],
        };

        var first = await runner.RunAsync(request, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        File.Delete(VerifyLog);
        var second = await runner.RunAsync(request with
        {
            FailureHistory = [new(first.FailureFingerprint!, DateTime.UnixEpoch, DateTime.UnixEpoch, 1, ["merge-gate"], ["card-one"])],
        }, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(AgentStudio.TaskServer.Contracts.DeliveryFailureDiagnosis.FirstOccurrence, first.Diagnosis?.Classification);
        Assert.Equal(AgentStudio.TaskServer.Contracts.DeliveryFailureDiagnosis.Intermittent, second.Diagnosis?.Classification);
        Assert.Contains("history-24h: other-cards=0; prior=1", second.Diagnosis!.Evidence);
        Assert.Equal(first.FailureFingerprint, second.FailureFingerprint);
        Assert.StartsWith(BuildTestGateRunner.DiagnosticFingerprintPrefix, first.FailureFingerprint);
        // The dispatcher owns the ledger for a supplied history.
        Assert.Equal((0, 0), (reporter.Reads, reporter.Writes));
    }

    [Theory]
    [InlineData("passes", "green", "product")]
    [InlineData("fails", "red", "integration-branch")]
    [InlineData("absent", "green", "product")]
    [InlineData("colored-success", "green", "product")]
    [InlineData("mixed", "green", "product")]
    [InlineData("unavailable", "unavailable", "product")]
    [InlineData("build-fails", "unavailable", "product")]
    [InlineData("run-aborts", "unavailable", "product")]
    [InlineData("no-result", "unavailable", "product")]
    [Trait("Category", "MachineBound")]
    public async Task Confirmed_targeted_failure_charges_the_card_without_a_clean_repeat(
        string baselineOutcome, string baselineMarker, string expectedClass)
    {
        if (OperatingSystem.IsWindows()) return;
        const string persistent = "Product.Tests.PersistentFailure";
        const string shared = "Product.Tests.SharedFailure";
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [dotnet]
            commands:
              prepare: .agent-studio/prepare
              build:
                - sh build
              test:
                - ./dotnet test Product.Tests.csproj --no-build
                - ./dotnet test Unrelated.Tests.csproj --no-build
              lint: []
            """);
        Write(".agent-studio/prepare", "#!/bin/sh\ntrue\n");
        Write("build", "#!/bin/sh\n" +
            (baselineOutcome == "build-fails" ? "test -f delivery.txt\n" : "true\n"));
        var baseResult = baselineOutcome switch
        {
            "fails" => $"echo '  Failed {persistent} [12 ms]'\nexit 1\n",
            "mixed" => $"echo '  Failed {shared} [12 ms]'\nexit 1\n",
            "absent" => "echo 'No test matches the given testcase filter'\nexit 0\n",
            "colored-success" => "printf 'Test Run \\033[32mSuccessful\\033[0m.\\n'\nexit 0\n",
            "run-aborts" => "echo 'Test Run Aborted'\nexit 1\n",
            "no-result" => "exit 0\n",
            _ => "echo 'Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1'\nexit 0\n",
        };
        Write("dotnet", "#!/bin/sh\n" +
            $"printf 'base %s\n' \"$*\" >> '{VerifyLog}'\n" +
            "case \"$*\" in *Architecture*) exit 0;; esac\n" + baseResult);
        File.SetUnixFileMode(Path.Combine(Repository, "dotnet"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SeedBaseline();
        Write("delivery.txt", "delivery\n");
        Write("dotnet", "#!/bin/sh\n" +
            "case \"$*\" in *Architecture*) exit 0;; esac\n" +
            $"printf 'delivery %s\n' \"$*\" >> '{VerifyLog}'\n" +
            $"echo '  Failed {persistent} [12 ms]'\n" +
            (baselineOutcome == "mixed" ? $"echo '  Failed {shared} [12 ms]'\n" : "") +
            "exit 1\n");
        Git("add", ".");
        Git("commit", "-m", "candidate");
        var reporter = new FingerprintReporter();
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, CacheRoot, reporter);
        var result = await runner.RunAsync(new BuildTestGateRequest(
            Repository, Git("rev-parse", "HEAD").Trim(), "test-executor")
        {
            JobId = "AGT-confirmed-red",
            IntegrationRef = baselineOutcome == "unavailable" ? "missing-ref" : "integration-baseline",
            RequiredTestLevel = TestExecutionLevels.Full,
        }, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(expectedClass == "product", result.Diagnosis!.ChargesCard);
        Assert.Equal(expectedClass == "product" ? BuildTestGateFailureKind.Code : BuildTestGateFailureKind.Environment,
            result.FailureKind);
        Assert.Contains("clean-repeat=unnecessary", result.Diagnosis.Evidence);
        Assert.Contains(result.Diagnosis.Evidence, evidence => evidence.StartsWith("baseline=" + baselineMarker, StringComparison.Ordinal));
        if (baselineMarker == "unavailable")
            Assert.Contains("cause=", result.Reason);
        if (baselineOutcome == "mixed")
            Assert.DoesNotContain(shared, string.Join(" ", result.Diagnosis.Evidence));

        var log = File.ReadAllLines(VerifyLog);
        Assert.Equal(baselineOutcome is "unavailable" or "build-fails" ? 2 : 3, log.Length);
        Assert.StartsWith("delivery test Product.Tests.csproj", log[0]);
        Assert.StartsWith("delivery test Product.Tests.csproj", log[1]);
        var filter = "FullyQualifiedName=" + persistent +
            (baselineOutcome == "mixed" ? "|FullyQualifiedName=" + shared : "");
        Assert.Contains(filter, log[1]);
        if (log.Length == 3)
        {
            Assert.StartsWith("base test Product.Tests.csproj", log[2]);
            Assert.Contains("--filter " + filter, log[2]);
        }
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, "baseline-results")));
        Assert.Equal(1, reporter.Writes);

        var job = Path.Combine(_root, "job");
        IntegrationGateReceipts.Record(job, "pre-main-test-gate", result);
        var triage = GateFailureTriagePolicy.Classify(
            File.ReadAllText(Directory.GetFiles(Path.Combine(job, "post-steps"), "pre-main-test-gate-*.log").Single()));
        Assert.Equal(expectedClass, triage.Class);
        Assert.Equal([persistent], triage.FailingItems);
    }

    [Theory]
    [InlineData("Product.Tests.PersistentFailure", false, true)]
    [InlineData("Product.Tests.DifferentFailure", false, false)]
    [InlineData("Product.Tests.PersistentFailure", true, false)]
    public void Targeted_repeat_requires_the_same_completed_test_failure(string repeatName, bool aborted, bool confirmed)
    {
        var original = new BuildTestGateProcessEvidence
        {
            Command = "dotnet test Product.Tests.csproj",
            ExitCode = 1,
            StandardOutput = "  Failed Product.Tests.PersistentFailure [12 ms]",
        };
        var repeat = original with
        {
            Phase = BuildTestGateRunner.FlakyRerunPhase,
            Command = "dotnet test Product.Tests.csproj --filter FullyQualifiedName=Product.Tests.PersistentFailure",
            StandardOutput = $"  Failed {repeatName} [12 ms]" + (aborted ? "\nTest Run Aborted" : ""),
        };
        var result = ParsedRed() with { RetryPerformed = true, Processes = [original, repeat] };
        Assert.Equal(confirmed, BuildTestGateRunner.ConfirmedTargetedFailure(result));
    }

    [Fact]
    public async Task Aow15_PreMainGate_InvalidDefinitionInDelivery_IsACodeFailureListingTheIssues()
    {
        if (OperatingSystem.IsWindows()) return;
        SeedBaseline();
        // The AOW-15 delivery: a project.yml without commands.prepare.
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [shell]
            commands:
              build: []
              test: []
              lint: []
            """);
        Git("add", ".");
        Git("commit", "-m", "candidate");
        var candidate = Git("rev-parse", "HEAD").Trim();
        var reporter = new FingerprintReporter();
        var gate = new PreMainTestGate(new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, CacheRoot, reporter));

        var result = await gate.RunAsync(new BuildTestGateRequest(Repository, candidate, "merge-into-main")
        {
            JobId = "AOW-15",
            IntegrationRef = "integration-baseline",
        }, null, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Code, result.FailureKind);
        Assert.Null(result.Diagnosis);
        Assert.Equal(0, reporter.Reads);
        Assert.Contains(result.ProjectDefinitionIssues, issue =>
            issue is { Path: "commands.prepare", Code: "prepare-path-invalid" });
        Assert.Contains("commands.prepare", result.Reason);
        Assert.Contains("[prepare-path-invalid] Prepare must be a repository-relative path", result.Reason);
        Assert.DoesNotContain("diagnosis=", result.Reason);

        // The merge runner records the gate, and the router classifies that log.
        var job = Path.Combine(_root, "job");
        IntegrationGateReceipts.Record(job, "pre-main-test-gate", result);
        var triage = GateFailureTriagePolicy.Classify(
            File.ReadAllText(Directory.GetFiles(Path.Combine(job, "post-steps"), "pre-main-test-gate-*.log").Single()));
        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(GateProductKinds.Definition, triage.Kind);
        Assert.Contains("commands.prepare [prepare-path-invalid]", triage.FailingItems);
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(false, null, 0, true));
        Assert.Equal(GateFailureRouteAction.FixRound, route.Action);
        Assert.DoesNotContain("repair the gate host",
            GateFailureRoutingPolicy.ParkReason(triage, route with { Action = GateFailureRouteAction.ParkExhausted }));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unknown_definition_field_fails_as_delivery_code_before_preparation_or_diagnosis()
    {
        SeedBaseline();
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build: []
              test: []
              lint: []
            futureStageResources: []
            """);
        Write(".agent-studio/prepare", "#!/bin/sh\nexit 99\n");
        Git("add", ".");
        Git("commit", "-m", "incompatible candidate");
        var candidate = Git("rev-parse", "HEAD").Trim();
        var reporter = new FingerprintReporter();
        var gate = new PreMainTestGate(new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, CacheRoot, reporter));

        var result = await gate.RunAsync(new BuildTestGateRequest(Repository, candidate, "merge-into-main")
        {
            JobId = "AGT-4722",
            IntegrationRef = "integration-baseline",
        }, null, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Code, result.FailureKind);
        Assert.False(result.IsInfrastructureFailure);
        Assert.True(result.ProjectDefinitionIncompatible);
        Assert.Equal(candidate, result.TestedSha);
        Assert.Null(result.ExitCode);
        Assert.Null(result.Diagnosis);
        Assert.Equal(0, reporter.Reads);
        Assert.StartsWith(ProjectDefinitionIssueText.Incompatibility, result.Reason);
        Assert.Contains("[unknown-field]", result.Reason);
        Assert.Equal(ProjectDefinitionIssueText.Incompatibility,
            MergeIntoDevelopRunner.PreMainGateBlocked(result, result.Reason).FailureCode);
    }

    private void SeedBaseline()
    {
        Write("seed.txt", "seed\n");
        Git("init");
        Git("config", "user.email", "gate-diagnosis@example.invalid");
        Git("config", "user.name", "Gate Diagnosis Test");
        Git("add", ".");
        Git("commit", "-m", "baseline");
        Git("branch", "integration-baseline");
    }

    private void Write(string relative, string value)
    {
        var path = Path.Combine(Repository, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }

    private sealed class FingerprintReporter : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public int Reads;
        public int Writes;
        public bool FailReads { get; init; }

        public FingerprintReporter()
        {
            _client = new HttpClient(new Handler(this))
            {
                BaseAddress = new Uri("http://localhost"),
            };
        }

        public HttpClient CreateClient(string name) => _client;

        private sealed class Handler(FingerprintReporter owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get) owner.Reads++;
                if (request.Method == HttpMethod.Post) owner.Writes++;
                return Task.FromResult(new HttpResponseMessage(request.Method == HttpMethod.Get && owner.FailReads
                    ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent(request.Method == HttpMethod.Get ? "[]" : "{}"),
                });
            }
        }
    }
}
