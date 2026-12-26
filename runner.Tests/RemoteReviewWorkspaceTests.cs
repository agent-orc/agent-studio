using System.Text.Json;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Prompts;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ProjectSettings = AgentStudio.Shared.ProjectSettings;
using TaskInfo = AgentStudio.Shared.TaskInfo;
using TaskModes = AgentStudio.Shared.TaskModes;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace AgentRunner.Tests;

public abstract partial class RemoteReviewWorkspaceTests : IDisposable
{
    private protected const string PrepareDefinition = """
        schemaVersion: 1
        stack: [dotnet]
        commands:
          prepare: .agent-studio/prepare
          test: [echo test]
        environment:
          PREPARE_MARKER: ready
        """;

    [Trait("Category", "ReviewFlaky")]
    private protected sealed class ReviewFlakyClassTraitFixture
    {
    }

    private protected readonly string _root = Path.Combine(
        Path.GetTempPath(), "remote-review-tests-" + Guid.NewGuid().ToString("N"));
    private protected readonly string _origin;
    private protected readonly string _reviewRoot;

    private protected string TestTempBase => Path.Combine(_root, "t");

    public RemoteReviewWorkspaceTests()
    {
        _origin = Path.Combine(_root, "origin.git");
        _reviewRoot = Path.Combine(_root, "review");
    }

    public static TheoryData<string, string[]> NodeFailureFixtures => new()
    {
        {
            "npm-jest.stdout.txt",
            ["src/cart/cart.service.spec.ts > CartService > calculates the total"]
        },
        {
            "ng-karma.stdout.txt",
            ["CartComponent removes an item after confirmation"]
        },
        {
            "npm-vitest.stderr.txt",
            [
                "src/math.spec.ts > arithmetic > adds positive values",
                "src/math.spec.ts > arithmetic > rejects NaN",
            ]
        },
        {
            "node-test.stdout.txt",
            ["rejects an expired lease", "returns the current lease"]
        },
        {
            "npm-lifecycle.stderr.txt",
            ["npm script test:unit"]
        },
        {
            "npm-legacy.stderr.txt",
            ["npm script test"]
        },
    };

    private protected const string IncompleteCandidateRepeat =
        "candidate exact-test repeat did not complete with only the selected failure";

    private protected sealed class StopAfterCheckpointException : Exception;

    private protected const int ReviewMaterialFiles = 200;
    private protected const int ReviewMaterialLines = 12_000;

    /// <summary>Parser version the workspace writes and requires (AGT-3089 raised it to 4).</summary>
    private protected const int CurrentParserVersion = 4;

    private protected static BaselineCacheEntry Entry(
        ReviewBaselineCacheKey key,
        DateTime createdAt,
        int parserVersion = CurrentParserVersion)
        => new(
            parserVersion,
            key.RepositoryId,
            key.BaselineSha,
            key.CommandHash,
            key.ToolchainFingerprint,
            "attempt-source",
            key.BaselineSha,
            new string('t', 40),
            1,
            ["Product.ExistingFailure"],
            "baseline stdout",
            "baseline stderr",
            createdAt,
            ReviewBaselineModes.TestFailures,
            key.DeclaredEnvironmentDigest,
            key.EnvironmentContractVersion,
            new PostMergeEnvelopeFingerprint("names", key.DeclaredEnvironmentDigest!, "none", null,
                TestEnvelope.ProcessorCount, null, "verify", null, null));

    /// <summary>
    /// Rewrites every stored baseline entry in place and keeps its CreatedAt,
    /// so the entry stays within the cache lifetime and only the rewritten
    /// fields can make it unusable.
    /// </summary>
    private protected static void RewriteBaselineCacheEntries(
        string root,
        int? parserVersion = null,
        int? exitCode = null,
        bool clearFailures = false)
    {
        var paths = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            if (parserVersion is { } version) node["ParserVersion"] = version;
            if (exitCode is { } code) node["ExitCode"] = code;
            if (clearFailures) node["Failures"] = new System.Text.Json.Nodes.JsonArray();
            File.WriteAllText(path, node.ToJsonString());
        }
    }

    private protected static void AgeBaselineCacheEntries(string root, DateTime createdAt)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            node["CreatedAt"] = createdAt;
            File.WriteAllText(path, node.ToJsonString());
        }
    }

    private protected static string BaselineArtifactText(ReviewExecutionEvidence evidence, string stream)
    {
        var command = Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification" }
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        var artifact = Assert.Single(evidence.Artifacts, item =>
            item.Name == $"{command.WorkspaceRole}.{command.StepId}.{stream}.log");
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!));
    }

    private protected const string VitestFailure =
        "|frontend| src/app/agt3650-flaky-fixture.spec.ts > ReviewFlakyFixture > nested group > fails only on the first run (AGT-3650)";

    private protected static string RepeatFixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "review-repeats", name);

    /// <summary>
    /// A Vitest step whose first run fails one test and whose clean repeat
    /// prints <paramref name="repeat"/> (real Vitest output). The repeat
    /// shell honours the reporter switch the way frontend/vitest.config.ts does.
    /// </summary>
    private protected async Task<(RemoteReviewWorkspace Workspace, ReviewCommandDto Command)> VitestFlakeAsync(
        string attemptId, int portBase, string repeat)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, attemptId + "-first-run-seen");
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            $"if test ! -f '{marker}'; then touch '{marker}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stdout.txt")}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stderr.txt")}' >&2; exit 1; fi; " +
            $"{repeat}; fi; exit 0");
        var (workspace, _) = Workspace(attemptId, subjectSha, [command], portBase,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        return (workspace, command);
    }

    /// <summary>
    /// A stand-in <c>scripts/scenario.sh</c> outside the checkout that only
    /// touches <paramref name="marker"/>, executed the way a verify command
    /// runs the real one: <c>sh -lc 'SCENARIO_PROVIDER_REVIEW=1 sh .../scripts/scenario.sh --target compose --level full'</c>,
    /// or captured as <c>out=$(...)</c>.
    /// </summary>
    private protected async Task<ReviewCommandDto> FakeComposeScenarioCommandAsync(
        string marker,
        bool viaCommandSubstitution = false,
        string? envOptions = null)
    {
        var script = Path.Combine(_root, "fake-scenario", "scripts", "scenario.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        await File.WriteAllTextAsync(script, $"touch '{PosixShell.ToShellPath(marker)}'\n");
        return new ReviewCommandDto(
            "verify-scenario",
            "scenario",
            PosixShell.RequirePath(),
            ["-lc", viaCommandSubstitution
                ? $"out=$(SCENARIO_PROVIDER_REVIEW=1 sh '{PosixShell.ToShellPath(script)}' --target compose --level full) && echo \"$out\""
                : $"SCENARIO_PROVIDER_REVIEW=1 {(envOptions is not null ? $"env {envOptions} " : "")}sh '{PosixShell.ToShellPath(script)}' --target compose --level full"]);
    }

    /// <summary>
    /// A deterministic lint gate: baseline-compared on exit status, because there
    /// are no test-failure names to diff (AGT-2819).
    /// </summary>
    private protected static ReviewCommandDto LintCommand(string shell)
        => new(
            "verify-5",
            "lint",
            PosixShell.RequirePath(),
            ["-c", shell],
            CompareToBaseline: true,
            BaselineMode: ReviewBaselineModes.ExitStatus);

    private protected const string IntegrationBranchDefectClassification = "IntegrationBranchDefect";

    private protected async Task<(string BaselineSha, string SubjectSha)> SeedCachedBaselineFixtureAsync(string baselineState)
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
            ["state.txt"] = baselineState,
        });
        return await SeedSubjectBranchWithFileAsync("task/cache-state", "state.txt", "fixed");
    }

    private protected static ReviewPreparationCommandDto CachePreparation()
        => new("prepare-1", PosixShell.RequirePath(), ["-c", "mkdir -p node_modules"],
            DependencyScopes: [new ReviewDependencyScopeDto("", ["package-lock.json"])]);

    /// <summary>
    /// A build-like step (it names <c>dotnet build</c>, as the incident's
    /// verify-1 did) that fails on a poisoned dependency directory.
    /// </summary>
    private protected static ReviewCommandDto CachedStateBuild(string stepId, string extraFailure)
        => new(stepId, "build", PosixShell.RequirePath(),
            ["-c", $"if [ -f node_modules/poison ]{extraFailure}; then " +
                   "echo 'FATAL: cached dependency state is broken'; echo 'npm notice' >&2; exit 1; fi; " +
                   ": 'dotnet build'"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);

    private protected string DependencyCacheContent(RemoteReviewWorkspace workspace, string role)
        => Path.Combine(DependencyCacheSession.CachePath(
            workspace.DependencyCacheRoot, TaskServerClient.RepositoryIdentity(_origin)!, role), "content");

    /// <summary>Poisons the saved candidate entry and copies it to the baseline role.</summary>
    private protected void PoisonDependencyCache(RemoteReviewWorkspace workspace)
    {
        var candidate = DependencyCacheContent(workspace, "candidate");
        Assert.True(Directory.Exists(Path.Combine(candidate, "node_modules")), "the seed attempt saved no cache entry");
        File.WriteAllText(Path.Combine(candidate, "node_modules", "poison"), "torn");
        var baseline = DependencyCacheContent(workspace, "baseline");
        foreach (var file in Directory.EnumerateFiles(candidate, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(baseline, Path.GetRelativePath(candidate, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private protected static IReadOnlyList<ReviewCommandDto> IsolatedBuildPlan()
        => [
            new("verify-build", "build", PosixShell.RequirePath(),
                ["-c", "dotnet build Fixture.csproj --nologo -v:q"],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus),
            new("verify-test", "test", PosixShell.RequirePath(),
                ["-c", "test -f bin/Debug/net10.0/Fixture.dll; result=$?; : 'dotnet test --no-build'; exit $result"],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus),
        ];

    private protected static ReviewReportRequest Report(
        ReviewExecutionEvidence evidence, RemoteReviewWorkspace workspace)
        => new("review-executor", "review-instance", "lease-test", 1, "report-test",
            evidence.Outcome, null, null, evidence.Workspace, workspace.EnvironmentEvidence(),
            evidence.Commands, evidence.Artifacts, evidence.Verdicts);

    private protected static ReviewCommandDto BaselineCommand(string shell, bool reportPassingTest = true)
        => new(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", reportPassingTest
                ? $"( {shell}\n); result=$?; if [ \"$result\" -eq 0 ]; then printf 'Total tests: 1\\n'; fi; exit \"$result\""
                : shell],
            CompareToBaseline: true);

    private protected string CreateReviewDirectory(string name, DateTime lastWriteTimeUtc)
    {
        var path = Path.Combine(_reviewRoot, name);
        Directory.CreateDirectory(path);
        Directory.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
        return path;
    }

    private protected (RemoteReviewWorkspace Workspace, ReviewSubjectDto Subject) Workspace(
        string attemptId,
        string sha,
        IReadOnlyList<ReviewCommandDto> commands,
        int portBase,
        long fence = 1,
        string? resultRef = null,
        string? integrationRef = null,
        IReadOnlyList<ReviewPreparationCommandDto>? preparation = null,
        IReadOnlyList<string>? preserveGlobs = null,
        string? codexCliBin = null,
        int commandSilenceWatchdogSeconds = 600,
        int reviewNoCpuProgressSeconds = 900,
        int composeScenarioMinFreePercent = ComposeScenarioDiskAdmission.DefaultMinFreePercent,
        int reviewAspectParallelism = ReviewAspectFanOut.MaximumParallelism,
        Action<string>? log = null,
        Func<string, Task<FailureFingerprintHistoryDto?>>? historyReader = null,
        AgentRunner.SourceFacts.ISourceFactsClient? sourceFacts = null,
        bool productionTempBase = false,
        string? planCommitSha = null,
        IReadOnlyList<ProjectTestQuarantine>? quarantines = null,
        ReviewDeliveryRange? deliveryRange = null,
        ScopedReviewPlanDto? scopedReview = null)
    {
        var repositoryId = TaskServerClient.RepositoryIdentity(_origin)!;
        var subject = new ReviewSubjectDto(
            "subject-" + attemptId,
            "task-" + attemptId,
            "run-" + attemptId,
            repositoryId,
            _origin,
            sha,
            resultRef ?? "refs/heads/main",
            null,
            null,
            "coding-host",
            "policy",
            new ReviewPlanDto(
                commands,
                commands.Select(command => command.Aspect).ToArray(),
                IntegrationRef: integrationRef,
                Preparation: preparation,
                PreserveGlobs: preserveGlobs,
                ScopedReview: scopedReview,
                PlanCommitSha: planCommitSha) { Quarantines = quarantines ?? [] },
            DateTime.UtcNow) { DeliveryRange = deliveryRange };
        var lease = new ReviewLeaseDto(
            "lease-" + attemptId,
            attemptId,
            subject.SubjectId,
            "review-executor",
            "review-instance",
            "review-host",
            fence,
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(2),
            "active",
            $"review-{attemptId}-f{fence}",
            portBase);
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "review-executor",
            RunnerName = "review-executor",
            Hostname = "review-host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_root, "coding"),
            ReviewWorkDir = _reviewRoot,
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            CodexCliBin = codexCliBin ?? "codex",
            TtlSeconds = 120,
            HeartbeatSeconds = 30,
            CommandSilenceWatchdogSeconds = commandSilenceWatchdogSeconds,
            ReviewNoCpuProgressSeconds = reviewNoCpuProgressSeconds,
            ComposeScenarioMinFreePercent = composeScenarioMinFreePercent,
            ReviewAspectParallelism = reviewAspectParallelism,
            // Keeps the short attempt temp roots inside the test root; the
            // socket-length tests measure the production base.
            ReviewTempBase = productionTempBase ? null : TestTempBase,
        };
        return (new RemoteReviewWorkspace(options, subject, lease, log ?? (_ => { }),
            historyReader ?? (_ => Task.FromResult<FailureFingerprintHistoryDto?>(null)),
            sourceFacts: sourceFacts), subject);
    }

    private protected async Task<(string BaselineSha, string SubjectSha)> SeedSubjectBranchAsync()
    {
        var baselineSha = await SeedOriginAsync();
        var seed = Path.Combine(_root, "seed");
        var branch = await GitAsync(seed, "branch", "--list", "task/new-failure");
        if (branch.StdOut.Length == 0)
        {
            await GitAsync(seed, "checkout", "-b", "task/new-failure");
            await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "subject product");
            await GitAsync(seed, "add", "product.txt");
            await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "subject");
            await GitAsync(seed, "push", "origin", "task/new-failure");
        }
        var subjectSha = (await GitAsync(seed, "rev-parse", "task/new-failure")).StdOut.Trim();
        return (baselineSha, subjectSha);
    }

    private protected async Task<(string BaselineSha, string SubjectSha)> SeedSubjectBranchWithFileAsync(
        string branch,
        string relativePath,
        string content)
    {
        var baselineSha = await SeedOriginAsync();
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "-b", branch);
        var path = Path.Combine(seed, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        await GitAsync(seed, "add", relativePath);
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "fixture delivery");
        await GitAsync(seed, "push", "origin", branch);
        return (baselineSha, (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim());
    }

    private protected async Task<string> SeedOriginAsync()
    {
        Directory.CreateDirectory(_root);
        if (Directory.Exists(_origin))
            return (await GitAsync(_origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var seed = Path.Combine(_root, "seed");
        // Built once per test process; each test starts from a copy (AGT-3419).
        GitRepositoryTemplate.CopyTo("remote-review-workspace:origin:v1", _root,
            root => Task.Run(() => BuildSeededOriginAsync(root)).GetAwaiter().GetResult());
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private protected static async Task BuildSeededOriginAsync(string root)
    {
        var origin = Path.Combine(root, "origin.git");
        var seed = Path.Combine(root, "seed");
        await GitAsync(root, "init", "--bare", origin);
        await GitAsync(root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        await GitAsync(seed, "add", "product.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "origin", "main");
    }

    private protected async Task<string> SeedOriginWithFilesAsync(IReadOnlyDictionary<string, string> files)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", _origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        foreach (var (relativePath, content) in files)
        {
            var path = Path.Combine(seed, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
            if (!OperatingSystem.IsWindows()
                && (relativePath.Equals("frontend/fixture-cli/index.js", StringComparison.Ordinal)
                    || relativePath.Equals("scripts/test.sh", StringComparison.Ordinal)
                    || relativePath.Equals(".agent-studio/prepare", StringComparison.Ordinal)))
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", _origin);
        await GitAsync(seed, "push", "origin", "main");
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private protected static string ArtifactText(
        IReadOnlyList<ReviewArtifactEvidenceDto> artifacts,
        string digest)
    {
        var artifact = Assert.Single(artifacts, item => item.Sha256 == digest);
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!));
    }

    private protected static ReviewCommandEvidenceDto CandidateVerification(ReviewExecutionEvidence evidence)
        => Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification", WorkspaceRole: "candidate" });

    private protected static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.Success, result.StdErr);
        return result;
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
    }
}
