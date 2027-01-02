extern alias Runner;

using System.Net.Http.Json;
using AgentStudio.Runner;
using AgentStudio.RunnerProtocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using RClient = Runner::AgentRunner.TaskServerClient;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;

namespace AgentStudio.Tests;

public sealed partial class LeasePlacementEndpointsTests
{
    [Theory]
    [InlineData("backend/Features/Runner/ProjectRunner.cs", true)]
    [InlineData("tools/scripts/run.sh", false)]
    public async Task Concurrent_hosts_serialize_only_overlapping_cards(string secondPath, bool overlaps)
    {
        const string second = "lease-placement-runner-b";
        SeedTask(TaskStates.Ready, "OW-FIRST-1", 1, prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "OW-NEXT-2", 2, prompt: $"Edit {secondPath}.");
        var claims = new ClaimDispatchProbe();
        using var factory = BuildFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(claims)));
        using var httpA = factory.CreateClient();
        using var httpB = factory.CreateClient();
        using var clientA = new RClient(httpA, RunnerId);
        using var clientB = new RClient(httpB, second);
        await RegisterCodingRunnerAsync(clientA, httpA, "platform:linux", hostname: "host-a");
        await RegisterCodingRunnerAsync(clientB, httpB, "platform:linux", runnerId: second, hostname: "host-b");
        await AssignAsync(httpA, "class:linux");
        await SetMaxParallelismAsync(httpA, 2);
        await AddRepositoryUrlAsync(httpA, "https://github.com/example/lease-placement.git");
        (await httpA.PutAsJsonAsync($"/api/projects/{ProjectName}/dispatch/overlap-window",
            new { window = "running" })).EnsureSuccessStatusCode();
        var requestA = await PrepareClaimAsync(clientA, Claim("claim-a") with { Hostname = "host-a" });
        var requestB = await PrepareClaimAsync(clientB, Claim("claim-b", second) with { Hostname = "host-b" });

        // Both hosts have finished preflight. Hold the real claim gate until both
        // requests are in the server so neither can finish before its peer starts.
        var gate = LeaseEndpoints.ClaimGate;
        var limit = TimeSpan.FromSeconds(60);
        Assert.True(await gate.WaitAsync(limit));
        Task<AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse[]> pending;
        try
        {
            claims.Armed = true;
            pending = Task.WhenAll(clientA.ClaimAsync(requestA, CancellationToken.None),
                clientB.ClaimAsync(requestB, CancellationToken.None));
            await claims.BothDispatched.Task.WaitAsync(limit);
            Assert.Equal(0, claims.Comparisons.Value);
        }
        finally { gate.Release(); }

        var answers = await pending.WaitAsync(limit);
        Assert.Equal(2, claims.Comparisons.Value);
        var admitted = answers.Where(answer => answer.Status == RClaimStatus.Claimed).ToArray();
        Assert.Equal(overlaps ? 1 : 2, admitted.Length);
        Assert.Contains(admitted, answer => answer.JobId == "OW-FIRST-1");
        Assert.All(admitted, answer => Assert.True(Directory.Exists(
            Path.Combine(_watchPath, TaskStates.Progress, answer.JobId!))));
        if (overlaps)
        {
            Assert.Single(answers, answer => answer.Status == RClaimStatus.Empty);
            var waiting = Path.Combine(_watchPath, TaskStates.Ready, "OW-NEXT-2");
            var rejection = RemoteDispatchRejectionStore.Read(waiting);
            Assert.Equal(RunnerPickupWaitCodes.ParallelConflict, rejection?.Code);
            Assert.Contains("OW-FIRST-1", rejection?.Reason);
        }
        else
            Assert.Contains(admitted, answer => answer.JobId == "OW-NEXT-2");
    }

    private sealed class ClaimDispatchProbe : IStartupFilter
    {
        private int _dispatched;
        public bool Armed { get; set; }
        public TaskCompletionSource BothDispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Runtime.CompilerServices.StrongBox<int> Comparisons { get; } = new(0);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, downstream) =>
            {
                if (!Armed || context.Request.Path != "/api/runner/claim") return downstream(context);
                OverlapComparisonSet.BuildProbe.Value = Comparisons;
                var response = downstream(context);
                if (Interlocked.Increment(ref _dispatched) == 2) BothDispatched.TrySetResult();
                return response;
            });
            next(app);
        };
    }

    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.HumanReview)]
    public async Task In_flight_claim_ignores_completed_and_integrated_unverified_review_deliveries(string lane)
    {
        SeedTask(lane, "AGT-3481", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "AGT-4015", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        TaskJsonFile.UpdateFieldOrThrow(Path.Combine(_watchPath, lane, "AGT-3481"), "commits",
            new[] { new TaskCommitInfo { Sha = "delivery" } });
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "in-flight" })).EnsureSuccessStatusCode();
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>().SetIntegrationBranch(ProjectName, "develop");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var card = scanner.FindJob("AGT-3481", _watchPath)!;
        var projection = TaskListGitProjection.Empty with
        {
            Integration = new Dictionary<string, TaskIntegrationStatus>
            {
                [card.TaskKey] = new() { Status = IntegrationStatuses.Integrated, IntegrationBranch = "develop", Sha = "delivery" },
            },
            Signatures = new Dictionary<string, string> { [card.TaskKey] = TaskGitSignature.For(card) },
        };
        factory.Services.GetRequiredService<TaskListGitProjectionCache>().SetSnapshot(_watchPath, projection, DateTimeOffset.UnixEpoch);
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("integrated-review"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("AGT-4015", claimed.JobId);
    }

    [Theory]
    [InlineData("delivery-attribution-ambiguous")]
    [InlineData("merge-conflict")]
    [InlineData("delivery-verdict-stale")]
    [InlineData("delivery-merge-round")]
    public async Task Integration_recovery_round_is_claimed_past_overlapping_review(string reason)
    {
        SeedTask(TaskStates.AutoReview, "AGT-4003", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "AGT-3988", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "AGT-3988");
        File.WriteAllText(Path.Combine(folder, "pending-intent.json"), System.Text.Json.JsonSerializer.Serialize(
            new PendingIntent { SavedReason = reason, Prompt = "Finish the integration recovery.", SavedAt = DateTimeOffset.UnixEpoch.UtcDateTime },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "in-flight" })).EnsureSuccessStatusCode();
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("recovery"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("AGT-3988", claimed.JobId);
    }

    [Fact]
    public async Task Off_is_persisted_and_claims_overlapping_work_while_retaining_predictions()
    {
        SeedTask(TaskStates.AutoReview, "AGT-4003", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "AGT-4015", prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "off", starvationMinutes = 15 })).EnsureSuccessStatusCode();
        var view = await http.GetStringAsync($"/api/projects/{ProjectName}/dispatch/overlap-window");
        Assert.Contains("\"stored\":\"off\"", view);
        Assert.Contains("\"starvationMinutes\":15", view);
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("advisory"));
        Assert.Equal("AGT-4015", claimed.JobId);
        Assert.NotEmpty(factory.Services.GetRequiredService<OverlapPredictionLedger>().Read(ProjectName));
    }
}
