extern alias Runner;

using System.Net.Http.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RExchange = Runner::AgentRunner.ReviewVerifyReceiptExchange;
using RInfrastructure = Runner::AgentRunner.ReviewInfrastructureException;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RProcess = Runner::AgentRunner.DurableReviewProcess;
using RProcessRunner = Runner::AgentRunner.ProcessRunner;
using RWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4753 acceptance replay on a test host: two review executors on
/// different hosts, the real Task Server receipt routes, the daemon's
/// receipt exchange and the worker's plan execution. The first review passes
/// the .NET build and the release build, then loses the lint tool
/// (ReviewInfra). The second review checks another commit with the same tree:
/// it reuses both builds from the first review's receipts and runs only lint.
/// </summary>
public sealed class ReviewVerifyReceiptReplayTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "review-receipt-replay-" + Guid.NewGuid().ToString("N"));
    // The attempt authority and the grade use this clock; the review commands,
    // the receipt store and the executor measure real durations.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 7, 6, 0, 0, TimeSpan.Zero));
    private int _sequence;

    [Fact]
    public async Task A_second_review_of_the_same_tree_reuses_the_green_builds_and_runs_only_the_rest()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        var (sha, sameTreeSha) = await SeedOriginAsync(origin);
        var repository = RClient.RepositoryIdentity(origin)!;
        var lintGone = Path.Combine(_root, "lint-tool-gone-once");
        await File.WriteAllTextAsync(lintGone, "");
        Contract.ReviewCommandDto[] plan =
        [
            Step("dotnet-build", "dotnet build -maxcpucount:2 -nodeReuse:false agent-taskboard.sln --no-restore", ": ; sleep 2"),
            Step("release-build", "bash scripts/check-release-build.sh", ": ; sleep 2"),
            Step("frontend-lint", "bash scripts/npm-frontend.sh run lint",
                $"if [ -f '{lintGone}' ]; then rm '{lintGone}'; exit 127; fi"),
        ];
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var transcript = new List<string>();

        var first = await ReviewAsync(factory, http, authority, repository, origin, sha, "refs/heads/main",
            "kori-review", plan, transcript);
        Assert.Equal("ReviewInfra", first.Outcome);
        var second = await ReviewAsync(factory, http, authority, repository, origin, sameTreeSha, "refs/heads/task/same-tree",
            "runner-01-review", plan, transcript);

        Assert.Equal("Pass", second.Outcome);
        Assert.Equal(1, Invocations("dotnet-build"));
        Assert.Equal(1, Invocations("release-build"));
        Assert.Equal(2, Invocations("frontend-lint"));
        var reuse = second.Report.VerifyReuse!;
        Assert.Equal(["dotnet-build", "release-build"], reuse.Reused.Select(item => item.StepId));
        Assert.All(reuse.Reused, item =>
        {
            Assert.Equal(first.AttemptId, item.SourceAttemptId);
            Assert.Equal("host-kori-review", item.SourceHostId);
            Assert.True(item.OriginalDurationMs >= 2000);
        });
        Assert.True(reuse.SavedSeconds >= 4);
        Assert.Contains($"verifyReuseSources: \"dotnet-build from attempt {first.AttemptId} on host-kori-review",
            second.Grade, StringComparison.Ordinal);
        Assert.Contains("frontend-lint", second.Published, StringComparison.Ordinal);

        output.WriteLine(string.Join(Environment.NewLine, transcript));
    }

    private sealed record ReplayedReview(
        string AttemptId, string Outcome, Contract.ReviewReportRequest Report, string Grade, string Published);

    /// <summary>One review the way the daemon and its detached worker run it.</summary>
    private async Task<ReplayedReview> ReviewAsync(
        WebApplicationFactory<Program> factory,
        HttpClient http,
        AttemptAuthorityService authority,
        string repository,
        string origin,
        string sha,
        string resultRef,
        string executorId,
        IReadOnlyList<Contract.ReviewCommandDto> plan,
        List<string> transcript)
    {
        var sequence = ++_sequence;
        var instance = executorId + "-instance";
        var host = "host-" + executorId;
        var taskKey = $"AGT-{4750 + sequence}";
        var run = authority.AcquireRun(taskKey, repository, null, "coding-runner", "coding-host", 60, $"run-{sequence}").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, $"run-settle-{sequence}"),
            Outcome = "done",
            ResultSha = sha,
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, repository, sha, run.AttemptId, "requirements", "policy", [], $"review-{sequence}")).ReviewAttempt!;
        (await http.PutAsJsonAsync($"/api/v1/runners/{executorId}", new Contract.RegisterRunnerRequest(
            executorId, host, instance, "test", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.ReviewExecutor]))).EnsureSuccessStatusCode();
        var review = authority.ClaimReview(created.AttemptId, executorId, host, 600, $"claim-{sequence}", instance).ReviewAttempt!;
        var now = _clock.GetUtcNow().UtcDateTime;
        var lease = new Contract.ReviewLeaseDto(review.Lease!.LeaseId, review.AttemptId, review.Subject.SubjectId,
            executorId, instance, host, review.LastFence, now, now.AddMinutes(10), "active",
            $"replay-{sequence}", 27500 + sequence * 8, review.AuthorityEpoch);
        var subject = new Contract.ReviewSubjectDto(review.Subject.SubjectId, taskKey, run.AttemptId, repository, origin,
            sha, resultRef, null, null, "coding-host", "policy",
            new Contract.ReviewPlanDto(plan, ["build-tests"], IntegrationRef: "refs/heads/main"), now);
        var options = Options(executorId);
        var log = new List<string>();
        // The runner client configures its own HttpClient before the first request.
        using var client = new RClient(factory.CreateClient(), executorId, usesDurableTaskServer: true, options: options);
        transcript.Add($"== review {review.AttemptId} on {host}: commit {sha[..12]}");

        // Daemon: prepare the checkout, look receipts up, hand them to the worker.
        var daemon = new RWorkspace(options, subject, lease, log.Add);
        var proof = await daemon.PrepareAsync(null!, default);
        transcript.Add($"tree {proof.TreeHash}");
        var workerDirectory = Path.Combine(_root, "workers", review.AttemptId);
        await RExchange.OfferAsync(client, lease, review.AttemptId, daemon, workerDirectory, log.Add);

        // Worker: adopt the prepared checkout and run the plan with the offer.
        var worker = new RWorkspace(options, subject, lease, log.Add);
        await worker.AdoptPreparedAsync(default);
        worker.EnableVerifyReceipts(RProcess.ReadOfferedReceipts(workerDirectory)!);
        Runner::AgentRunner.ReviewExecutionEvidence evidence;
        string? classification = null;
        try
        {
            evidence = await worker.ExecutePlanAsync(default);
        }
        catch (RInfrastructure exception)
        {
            evidence = exception.Evidence!;
            classification = exception.Classification;
        }

        // Daemon: publish executed results while the lease is live, then report.
        var published = await RExchange.PublishAsync(client, lease, review.AttemptId, evidence.Commands, log.Add);
        var report = new Contract.ReviewReportRequest(executorId, instance, lease.LeaseId, lease.Fence,
            $"review-report:{review.AttemptId}", classification is null ? evidence.Outcome : "ReviewInfra", classification,
            evidence.Summary, evidence.Workspace, worker.EnvironmentEvidence(lease), evidence.Commands,
            evidence.Artifacts, evidence.Verdicts, lease.AuthorityEpoch)
        {
            VerifyReuse = Contract.ReviewVerifyReceiptPolicy.Summarize(evidence.Commands),
        };
        var gradeFolder = Path.Combine(_root, "grades", review.AttemptId);
        Directory.CreateDirectory(gradeFolder);
        var gradeFile = await RemoteReviewReportEvidence.WriteAsync(gradeFolder, review.AttemptId, subject.SubjectId,
            report, "replay", _clock.GetUtcNow().UtcDateTime, default);
        var grade = await File.ReadAllTextAsync(Path.Combine(gradeFolder, gradeFile));

        transcript.AddRange(log.Where(line => line.Contains("receipt", StringComparison.Ordinal)
            || line.Contains("preparation skipped", StringComparison.Ordinal)));
        foreach (var command in evidence.Commands.Where(item => item.Phase == "verification"))
            transcript.Add($"step {command.StepId}: exit={command.ExitCode} " +
                $"ran={(long)(command.FinishedAt - command.StartedAt).TotalSeconds}s " +
                (command.VerifyReceipt?.ReusedFromAttemptId is { } source
                    ? $"reused from {source} on {command.VerifyReceipt.ReusedFromHostId} " +
                      $"(original {command.VerifyReceipt.OriginalDurationMs / 1000}s)"
                    : "executed"));
        transcript.Add($"outcome {report.Outcome}{(classification is null ? "" : "/" + classification)}");
        transcript.AddRange(grade.Split('\n').Where(line => line.StartsWith("verify", StringComparison.Ordinal)));
        transcript.Add("");
        return new(review.AttemptId, report.Outcome, report, grade,
            published is null ? "" : string.Join(",", Contract.ReviewVerifyReceiptPolicy
                .PublishableResults(evidence.Commands).Select(result => result.Key.StepId)));
    }

    private Contract.ReviewCommandDto Step(string stepId, string imitated, string body)
        => new(stepId, "build-tests", PosixShell.RequirePath(),
            ["-c", $"# {imitated}\nprintf '{stepId}\\n' >> '{InvocationLog}'; {body}; printf '{stepId} ok\\n'"]);

    private string InvocationLog => Path.Combine(_root, "invocations.log");

    private int Invocations(string stepId)
        => File.Exists(InvocationLog) ? File.ReadAllLines(InvocationLog).Count(line => line == stepId) : 0;

    private ROptions Options(string executorId)
        => new()
        {
            ServerUrl = "http://localhost",
            RunnerId = executorId,
            RunnerName = executorId,
            Hostname = "host-" + executorId,
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_root, executorId, "coding"),
            ReviewWorkDir = Path.Combine(_root, executorId, "review"),
            ReviewTempBase = Path.Combine(_root, executorId, "t"),
            StateDir = Path.Combine(_root, executorId, "state"),
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            CodexCliBin = "unused",
            TtlSeconds = 120,
            HeartbeatSeconds = 30,
        };

    /// <summary>main carries the first reviewed commit; task/same-tree an empty commit on top of it.</summary>
    private async Task<(string Sha, string SameTreeSha)> SeedOriginAsync(string origin)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "reviewed product");
        await GitAsync(seed, "add", "product.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "origin", "main");
        var sha = (await GitAsync(seed, "rev-parse", "HEAD")).Trim();
        await GitAsync(seed, "checkout", "-b", "task/same-tree");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "-m", "rebased delivery, same tree");
        await GitAsync(seed, "push", "origin", "task/same-tree");
        return (sha, (await GitAsync(seed, "rev-parse", "HEAD")).Trim());
    }

    private static async Task<string> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await RProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.ExitCode == 0, result.StdErr);
        return result.StdOut;
    }

    private WebApplicationFactory<Program> BuildFactory()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Path.Combine(_root, "workspace"),
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(provider => new AttemptAuthorityService(
                    provider.GetRequiredService<IConfiguration>(),
                    provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _clock.GetUtcNow().UtcDateTime,
                    provider.GetRequiredService<IAtomicJsonFileWriter>()));
            });
        });

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
