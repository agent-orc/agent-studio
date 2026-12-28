using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class TaskServerModelRouteAdmissionTests
{
    private const string AuthorityUrl = "https://routing.invalid";
    private const string CodingModel = "fixture-coding";
    private const string ReviewModel = "fixture-review";
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(20000);

    [Theory]
    [InlineData(SelectionPinMode.Preference)]
    [InlineData(SelectionPinMode.Hard)]
    public async Task A_cached_launch_requires_the_selected_binding_and_expires_at_the_reading_deadline(SelectionPinMode pinMode)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var now = clock.GetUtcNow().UtcDateTime;
        var account = new SelectionAccountBinding("codex", ProviderAccountDigest.Create("codex", "fixture"), "revision");
        var route = new SelectionRoute("codex", "fixture-codex", "medium");
        var selected = new SelectionResult
        {
            Outcome = SelectionOutcome.Primary, Primary = route, Route = route,
            Rule = SelectionRules.Pin, Reason = "fixture quota clear",
            AccountQuota = new(account, now.AddMinutes(-9), now.AddSeconds(5))
        };
        using var authority = new Authority { PlanResult = selected };
        var client = CreateAdmission(authority, clock);
        var request = new ModelRouteAdmissionRequest(new SelectionRequest
        {
            Pins = pinMode == SelectionPinMode.Hard
                ? new("codex", route.Model, route.ThinkingLevel, pinMode)
                : new("claude", "fixture-claude", "high", pinMode),
            Continuation = pinMode == SelectionPinMode.Hard
                ? new("claude", "fixture-claude", "high")
                : new(route.CliType, route.Model, route.ThinkingLevel),
            AccountBindings = [account],
        }, [route], []);
        Assert.False((await client.SelectAsync(request, default)).ShouldLaunch);
        await client.RefreshesIdle();
        Assert.True((await client.SelectAsync(request, default)).ShouldLaunch);

        var changed = request with { Request = request.Request with { AccountBindings = [account with { Revision = "changed" }] } };
        Assert.False((await client.SelectAsync(changed, default)).ShouldLaunch);
        await client.RefreshesIdle();
        Assert.Equal(SelectionRules.AccountQuota, (await client.SelectAsync(changed, default)).Rule);
        clock.Advance(TimeSpan.FromSeconds(5));
        var expired = await client.SelectAsync(request, default);
        Assert.Equal(SelectionOutcome.Wait, expired.Outcome);
        Assert.Equal(SelectionRules.AccountQuota, expired.Rule);
        Assert.Equal(route, expired.Primary);
        Assert.Equal(route, expired.Route);
        await client.RefreshesIdle();
        var refreshed = await client.SelectAsync(request, default);
        Assert.Equal(SelectionRules.AccountQuota, refreshed.Rule);
        Assert.Equal(route, refreshed.Route);
    }

    [Fact]
    public async Task A_future_receipt_deadline_without_a_quota_observation_cannot_admit_work()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var account = new SelectionAccountBinding("codex", ProviderAccountDigest.Create("codex", "fixture"), "revision");
        var route = new SelectionRoute("codex", "fixture-codex", "medium");
        var selected = new SelectionResult
        {
            Outcome = SelectionOutcome.Primary, Primary = route, Route = route,
            Rule = SelectionRules.Pin, Reason = "Fixture quota clear.",
            AccountQuota = new(account, ObservedAt: null, ValidUntil: clock.GetUtcNow().UtcDateTime.AddMinutes(1)),
        };
        using var authority = new Authority { PlanResult = selected };
        var client = CreateAdmission(authority, clock);
        var request = new ModelRouteAdmissionRequest(new SelectionRequest
        {
            Pins = new(route.CliType, route.Model, route.ThinkingLevel), AccountBindings = [account],
        }, [route], []);

        await client.SelectAsync(request, default);
        await client.RefreshesIdle();
        var result = await client.SelectAsync(request, default);
        Assert.Equal(SelectionOutcome.Wait, result.Outcome);
        Assert.Equal(SelectionRules.AccountQuota, result.Rule);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("false", HttpStatusCode.OK)]
    [InlineData("true", HttpStatusCode.ServiceUnavailable)]
    [InlineData("true", HttpStatusCode.Forbidden)]
    public async Task Coding_and_agent_review_follow_the_explicit_routing_setting(string? enabled, HttpStatusCode planFailure)
    {
        using var temp = new TempDirectory();
        using var authority = new Authority();
        var clock = new ManualTimeProvider(Start);
        var routesRemotely = enabled == "true";
        await using var factory = new TaskServerFactory(temp.Path, authority, clock, enabled, AuthorityUrl);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var routing = factory.Services.GetService<IModelRouteAdmission>() as HttpModelRouteAdmission;
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "TS"), "test", default);
        await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Task", "Do the work", "2-ready"), "test", default);
        await RegisterRunnerAsync("coding", CodingModel,
            [ReviewCapabilities.CodingExecutor], CapabilityProtocol.CodingExecutor);
        await store.StartWorkspaceQuotaRefreshesAsync("test");
        await store.WorkspaceQuotaRefreshesIdle();
        Assert.Equal(WorkspaceQuotaAdmissionStates.On, store.QuotaAdmissionState);
        Assert.True(authority.QuotaReads > 0);

        if (routesRemotely)
        {
            Assert.NotNull(routing);
            await authority.IdentityRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, authority.IdentityReads);
            authority.PlanStatus = planFailure;
            Assert.Equal("empty", (await ClaimCodingAsync()).Status);
            await routing.RefreshesIdle();
            var wait = await ClaimCodingAsync();
            AssertWait(wait.Status, wait.Message);
            authority.PlanStatus = HttpStatusCode.OK;
            clock.Advance(TimeSpan.FromSeconds(61));
            Assert.Equal("empty", (await ClaimCodingAsync()).Status);
            await routing.RefreshesIdle();
        }
        var coding = await ClaimCodingAsync();
        Assert.True(coding.Status == "claimed", coding.Message);
        Assert.Equal(routesRemotely ? CodingModel : null, coding.ModelSelection?.Route.Model);
        Assert.Equal(routesRemotely ? ProviderAccountDigest.Create("claude", "coding") : null,
            coding.ModelSelection?.AccountQuota?.Binding.SubscriptionKey);

        await QueueReviewAsync(store, coding);
        await RegisterRunnerAsync("review", ReviewModel,
            [ReviewCapabilities.ReviewExecutor, ReviewCapabilities.GitMaterialization, ReviewCapabilities.SemanticReview,
             CapabilityProtocol.ProviderAuthentication("claude"), CapabilityProtocol.CliExecution("claude")],
            CapabilityProtocol.ReviewExecutor);
        if (routesRemotely)
        {
            authority.PlanStatus = planFailure;
            Assert.Equal("empty", (await ClaimReviewAsync()).Status);
            await routing!.RefreshesIdle();
            var wait = await ClaimReviewAsync();
            AssertWait(wait.Status, wait.Message);
            authority.PlanStatus = HttpStatusCode.OK;
            clock.Advance(TimeSpan.FromSeconds(61));
            Assert.Equal("empty", (await ClaimReviewAsync()).Status);
            await routing.RefreshesIdle();
        }
        var review = await ClaimReviewAsync();
        Assert.True(review.Status == "claimed",
            $"{review.Message} Missing capabilities: {string.Join(", ", review.MissingCapabilities ?? [])}");
        var command = Assert.Single(review.Subject!.Plan.Commands);
        Assert.Equal(routesRemotely ? ReviewModel : "authored-review", command.Model);
        Assert.Equal(routesRemotely ? ReviewModel : null, command.ModelSelection?.Route.Model);
        Assert.Equal(routesRemotely ? ProviderAccountDigest.Create("claude", "review") : null,
            command.ModelSelection?.AccountQuota?.Binding.SubscriptionKey);
        await store.WorkspaceQuotaRefreshesIdle();
        if (routesRemotely)
        {
            Assert.Contains(new ConfiguredModelRouteDto("claude", ReviewModel), routing!.ConfiguredRoutes);
            Assert.Contains(SelectionConsumers.Coding, authority.Consumers);
            Assert.Contains(SelectionConsumers.ReviewAspect, authority.Consumers);
            var codingReceipt = Assert.Single(authority.Executions);
            Assert.Equal(coding.Run!.RunId, codingReceipt.Assignment.AttemptId);
            Assert.Equal(coding.ModelSelection!.LedgerId, codingReceipt.Assignment.SelectionId);

            var rejected = planFailure == HttpStatusCode.Forbidden;
            var lease = review.Lease!;
            var subject = review.Subject;
            var report = new ReviewReportRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence,
                "review-report", "ReviewInfra", null, "Fixture command failed.",
                new(subject.RepositoryId, subject.ExpectedResultSha, subject.ExpectedResultSha, new string('a', 40),
                    false, false, "fixture-workspace", lease.ResourceNamespace),
                new(lease.HostId, lease.ExecutorId, lease.InstanceId, "linux", "x64", "10.0",
                    new Dictionary<string, string>(), new Dictionary<string, string>()),
                [new(command.StepId, command.Aspect, command.FileName, command.Arguments, subject.ExpectedResultSha,
                    subject.ExpectedResultSha, new string('a', 40), clock.GetUtcNow().UtcDateTime.AddSeconds(-1),
                    clock.GetUtcNow().UtcDateTime, 1, null, new string('a', 64), new string('b', 64),
                    ExecutionKind: command.ExecutionKind, CliType: command.CliType,
                    ModelSelection: command.ModelSelection! with { LedgerId = "unrelated-selection" })
                { ProviderCause = rejected ? ProviderCallCauses.OutputLimitReached : ProviderCallCauses.ProviderUnavailable }],
                [], []);
            authority.ExecutionStatus = rejected ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.ServiceUnavailable;
            await store.ReportReviewAsync(lease.AttemptId, report, "review", default);
            Assert.Single(authority.Executions);
            authority.ExecutionStatus = HttpStatusCode.OK;
            if (rejected)
            {
                await store.ReportReviewAsync(lease.AttemptId, report, "review", default);
                Assert.Single(authority.Executions);
                clock.Advance(TimeSpan.FromMinutes(15));
                await store.PublishPendingModelRouteExecutionsAsync(null, default);
                Assert.Equal(2, authority.Executions.Count);
            }
            await store.ReportReviewAsync(lease.AttemptId, report, "review", default);
            await store.ReportReviewAsync(lease.AttemptId, report, "review", default);
            Assert.Equal(2, authority.Executions.Count);
            var reviewReceipt = authority.Executions[1];
            Assert.Equal(rejected ? (false, ProviderCallCauses.OutputLimitReached) : (true, ProviderCallCauses.ProviderUnavailable),
                (reviewReceipt.ProviderFailure, reviewReceipt.Cause));
            Assert.Equal(command.ModelSelection.LedgerId, reviewReceipt.Assignment.SelectionId);
            Assert.Equal(command.StepId, reviewReceipt.Assignment.StepId);
            Assert.Equal(lease.AttemptId, reviewReceipt.Assignment.AttemptId);
            Assert.Equal(lease.ExecutorId, reviewReceipt.Assignment.ExecutorId);
            Assert.Equal(lease.HostId, reviewReceipt.Assignment.Host);
            Assert.Equal("Project", reviewReceipt.Assignment.Project);
        }
        else
        {
            Assert.Null(routing);
            Assert.Equal(0, authority.IdentityReads);
            Assert.Empty(authority.Consumers);
        }

        Task<ClaimResponse> ClaimCodingAsync() => store.ClaimAsync(new ClaimRequest("coding", "coding"), "coding", default);
        Task<ReviewClaimResponse> ClaimReviewAsync() => store.ClaimReviewAsync(new ReviewClaimRequest("review", "review"), "review", default);

        void AssertWait(string status, string? message)
        {
            Assert.Equal("empty", status);
            if (planFailure == HttpStatusCode.Forbidden)
            {
                Assert.Contains("service identity", message);
            }
            else
            {
                Assert.Contains("authority unavailable", message);
            }
        }

        async Task RegisterRunnerAsync(string id, string model, string[] registrationCapabilities, string executor)
        {
            await store.RegisterRunnerAsync(id,
                new RegisterRunnerRequest(id, id, id, "1.0.0", TaskServerProtocol.Current, registrationCapabilities),
                "test", default);
            await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
                id, id, CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 300, 1,
                [new AdvertisedCapabilityDto(executor, "executor"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.CliExecution("claude"), "cli-execution"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.ModelAcceptance("claude", model), "model-acceptance"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.ModelAcceptance("claude", "authored-review"), "model-acceptance")]),
                id, default);
            var digest = ProviderAccountDigest.Create("claude", id);
            await store.ObserveProviderAccountAsync(id,
                new(id, "claude", digest, new(digest, "native-cli-store:100")), default);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-url")]
    public async Task Explicit_routing_refuses_invalid_authority_urls_at_startup(string? url)
    {
        using var temp = new TempDirectory();
        // The in-process WebApplicationFactory can race application disposal
        // against its own StartAsync when Program throws before app.StartAsync.
        // Observe the executable's startup refusal directly.
        Directory.CreateDirectory(temp.Path);
        using var server = BuiltProcessLauncher.StartBuiltIn(
            ProtocolTests.RepositoryRoot(), temp.Path, "task-server", "task-server.dll",
            new Dictionary<string, string?>
            {
                ["STORE_PATH"] = temp.Path,
                ["AUTH"] = "none",
                ["TaskServer__ModelRouteAdmissionEnabled"] = "true",
                ["TaskServer__QuotaAdmissionBaseUrl"] = url,
            });
        await server.WaitForExitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, server.Process.ExitCode);
        Assert.Contains("System.InvalidOperationException", server.ToString());
        Assert.Contains("TaskServer:QuotaAdmissionBaseUrl", server.ToString());
        // Model routing verification takes place only after store initialization.
        Assert.False(File.Exists(Path.Combine(temp.Path, "task-server.db")));
    }

    [Fact]
    public async Task Temporary_identity_endpoint_outage_allows_startup_with_routing_still_required()
    {
        using var temp = new TempDirectory();
        using var authority = new Authority { IdentityStatus = HttpStatusCode.ServiceUnavailable };
        await using var factory = new TaskServerFactory(temp.Path, authority, new ManualTimeProvider(Start), "true",
            AuthorityUrl);
        Assert.IsType<HttpModelRouteAdmission>(factory.Services.GetRequiredService<IModelRouteAdmission>());
        await authority.IdentityRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, authority.IdentityReads);
    }

    private static async Task QueueReviewAsync(TaskServerStore store, ClaimResponse coding)
    {
        const string repositoryId = "repo_0123456789abcdef";
        const string repositoryUrl = "https://example.invalid/product.git";
        var resultSha = new string('2', 40);
        var runId = coding.Run!.RunId;
        var lease = coding.Lease!;
        var resultRef = FencedGitRefs.ImmutableResult(runId, lease.Fence, resultSha);
        var envelope = new ImmutableResultEnvelope(repositoryId, runId, new string('1', 40), resultSha,
            resultRef, null, new string('3', 64), RepositoryUrl: repositoryUrl);
        var digest = ResultEnvelopeDigest.Compute(envelope);
        await store.AcknowledgeResultHandoffAsync(runId,
            new ResultHandoffRequest("coding", "coding", lease.LeaseId, lease.Fence, 1, "handoff", digest, envelope),
            "coding", default);
        await store.CompleteRunAsync(runId,
            new CompleteRunRequest("coding", "coding", lease.LeaseId, lease.Fence, "success", "done", digest, "completion", 2),
            "coding", default);
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("requirements", "requirements", "claude", [], ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: "Review the delivery.", CliType: "claude", Model: "authored-review")],
            ["requirements"], IntegrationRef: "refs/heads/develop");
        await store.CreateReviewSubjectAsync(new CreateReviewSubjectRequest(
            coding.Task!.TaskId, runId, repositoryId, repositoryUrl, resultSha, resultRef, null, null,
            "coding", "policy-v1", plan, "review-subject"), "orchestrator", default);
    }

    private sealed class TaskServerFactory(string dataDirectory, Authority authority, TimeProvider clock,
        string? enabled, string? url) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:DataDirectory"] = dataDirectory,
                ["TaskServer:QuotaAdmissionBaseUrl"] = url,
                ["TaskServer:QuotaAdmissionBearerToken"] = authority.QuotaToken,
                ["TaskServer:ModelRouteAdmissionEnabled"] = enabled,
            }.Where(setting => setting.Value is not null)));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton(clock);
                services.AddSingleton<IHttpClientFactory>(new Clients(authority));
            });
        }
    }

    private static HttpModelRouteAdmission CreateAdmission(Authority authority, TimeProvider clock)
        => new(new TaskServerModelRoutingClient(new Clients(authority), Options.Create(new TaskServerOptions
        {
            QuotaAdmissionBaseUrl = AuthorityUrl,
            QuotaAdmissionBearerToken = authority.QuotaToken,
        })), clock);

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Authority : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };
        public string QuotaToken { get; } = "quota-" + Guid.NewGuid().ToString("N");
        public HttpStatusCode IdentityStatus { get; init; } = HttpStatusCode.NoContent;
        public HttpStatusCode PlanStatus { get; set; } = HttpStatusCode.OK;
        public SelectionResult? PlanResult { get; init; }
        public HttpStatusCode ExecutionStatus { get; set; } = HttpStatusCode.OK;
        public List<ModelRouteExecutionReport> Executions { get; } = [];
        public int IdentityReads { get; private set; }
        public TaskCompletionSource IdentityRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int QuotaReads { get; private set; }
        public List<string> Consumers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(AuthorityUrl, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var path = request.RequestUri.AbsolutePath;
            var token = request.Headers.Authorization?.Parameter;
            if (path.StartsWith("/api/quota/admission/", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(QuotaToken, token);
                QuotaReads++;
                return Reply(HttpStatusCode.OK, new WorkspaceQuotaVerdict(true, null));
            }
            if (token is not null && ModelRouteAuthorityCredential.IsManaged(token))
            {
                Assert.Equal(ModelRouteAuthorityPaths.Plan, path);
                Assert.Equal(HttpStatusCode.Forbidden, PlanStatus);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            Assert.Equal(ModelRouteAuthorityCredential.Derive(QuotaToken), token);
            if (path == ModelRouteAuthorityPaths.Plan && request.Method == HttpMethod.Get)
            {
                IdentityReads++;
                IdentityRead.TrySetResult();
                return new HttpResponseMessage(IdentityStatus);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            if (path == ModelRouteAuthorityPaths.Executions)
            {
                if (ExecutionStatus == HttpStatusCode.OK)
                    Executions.Add((await request.Content!.ReadFromJsonAsync<ModelRouteExecutionReport>(Json, ct))!);
                return new HttpResponseMessage(ExecutionStatus);
            }
            if (path == "/api/model-selection/events")
                return new HttpResponseMessage(HttpStatusCode.OK);
            Assert.Equal(ModelRouteAuthorityPaths.Plan, path);
            var input = await request.Content!.ReadFromJsonAsync<ModelRouteAdmissionRequest>(Json, ct);
            var consumer = input!.Request.Consumer;
            Consumers.Add(consumer);
            if (PlanResult is not null)
                return Reply(PlanStatus, PlanResult);
            var route = new SelectionRoute("claude", consumer == SelectionConsumers.Coding ? CodingModel : ReviewModel, "high");
            var binding = Assert.Single(input.Request.AccountBindings!);
            return Reply(PlanStatus, new SelectionResult
            {
                Outcome = SelectionOutcome.Primary, Primary = route, Route = route,
                Rule = SelectionRules.ConsumerDefault, Reason = "Fixture decision", EquivalentRoutes = [route],
                AccountQuota = new(binding, Start.UtcDateTime, Start.UtcDateTime.AddMinutes(10)),
                LedgerId = ModelSelectionEventId.New(),
            });
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, object body)
            => new(status) { Content = JsonContent.Create(body, options: Json) };
    }
}
