using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using AgentStudio.Pipeline;
using Contract = AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Http;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DecisionDeskBatchTests : IDisposable
{
    private const string Project = "batch-desk";
    private const string Prompt = "Measure restore time and publish the measurements.";
    private const string BatchPath = DecisionDeskBatchEndpoints.Path;
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "desk-batch-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
    private string Cards => System.IO.Path.Combine(_root, "cards");
    private string Folder(string key) => TaskStorageLayout.JobDir(Cards, 1, key);

    [Fact]
    public async Task Queued_selection_compares_each_member_and_reopens_after_restart()
    {
        for (var index = 1; index <= 6; index++) WriteCard("DESK-" + index);
        WriteCard("DESK-7", "concerns");
        WriteCard("DESK-8", report: false);
        DecisionBatchPreview preview;
        DecisionBatchSubmitRequest selection;
        DecisionBatchResult applied;
        using (var host = Build())
        using (var client = Client(host))
        {
            var groups = await Preview(client);
            preview = Assert.Single(groups, item => item.Group.AuthorityPath == "routine");
            Assert.Equal(6, preview.Members.Count);
            Assert.Equal(2, groups.Where(item => item.Id is null).Sum(item => item.Members.Count));
            Assert.Contains(groups, group => group.Group.RefusalSubtype == "review-concerns");
            var selected = preview.Members.Take(5).Select(Select).ToArray();
            Assert.Equal(HttpStatusCode.Conflict,
                await PostStatus(client, preview, [selected[0] with { Key = "DESK-8" }]));
            Assert.Equal(HttpStatusCode.Conflict,
                await PostStatus(client, preview, [selected[0] with { Revision = "tampered" }]));
            Assert.Equal(HttpStatusCode.Conflict,
                await PostStatus(client, preview, [selected[0] with { CardRevision = "\"tampered\"" }]));
            selection = new(selected);

            await LeaseEndpoints.ClaimGate.WaitAsync();
            try
            {
                var queued = await Post(client, preview, selection);
                Assert.NotNull(queued.JobId);
                var repeated = await Post(client, preview, selection);
                Assert.Equal(queued.JobId, repeated.JobId);
                File.AppendAllText(System.IO.Path.Combine(Folder(selected[2].Key), "task.json"), "\n");
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }

            applied = await WaitForResult(client, preview.Id!);
            Assert.Equal(4, applied.Outcomes.Count(item => item.State == "applied"));
            var stale = Assert.Single(applied.Outcomes, item => item.State == "skipped");
            Assert.Equal(selected[2].OccurrenceId, stale.OccurrenceId);
            Assert.Contains("changed since preview", stale.Cause);
            Assert.Equal(preview.Members[5].OccurrenceId, Assert.Single(applied.Outcomes, item => item.State == "deselected").OccurrenceId);
            var attention = await Read<OperatorAttentionResponse>(client.GetAsync("/api/operator/attention"));
            foreach (var outcome in applied.Outcomes)
            {
                Assert.Equal(outcome.State != "applied", attention.Items.Any(item => item.Id == outcome.OccurrenceId));
                if (outcome.State != "applied") continue;
                var member = Assert.Single(selected, member => member.OccurrenceId == outcome.OccurrenceId);
                Assert.Equal(member.Reason, outcome.Reason);
                var card = host.Services.GetRequiredService<TaskScannerService>().FindJob(member.Key, Cards)!;
                Assert.Equal(outcome.OperationId, card.CompletionClaim?.OperationId);
                var timeline = host.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath);
                Assert.Single(timeline, row => row.Kind == TimelineEventKinds.LaneChanged
                    && row.Details?.GetValueOrDefault("operationId") == outcome.OperationId);
            }
        }

        using var restarted = Build();
        using var reconnect = Client(restarted);
        var reopened = await Get(reconnect, preview.Id!);
        Assert.Equal(applied.JobId, reopened.JobId);
        Assert.Equal(applied.Outcomes, reopened.Outcomes);
        Assert.Equal(reopened.Outcomes, (await Post(reconnect, preview, selection)).Outcomes);
        Assert.Equal(HttpStatusCode.Conflict, await PostStatus(reconnect, preview,
            [selection.Members![0] with { Reason = "A replacement reason after submission." }]));
    }

    [Fact]
    public async Task Api_token_uses_individual_attention_leases_and_replays_its_receipts()
    {
        WriteCard("DESK-1");
        WriteCard("DESK-2");
        using var host = Build(networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("desk.owner", "Password for a desk batch fixture.", null));
        var token = security.CreateApiToken(new CreateApiTokenRequest("Desk batch token", StudioRoles.Operator,
            [Project], _clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.User.Id);
        using var client = Client(host);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);
        var preview = Assert.Single(await Preview(client));
        Assert.Equal("card-lease", preview.Group.AuthorityPath);
        using var lease = await client.PostAsync($"/api/tasks/DESK-1/attention?project={Project}", null);
        Assert.True(lease.IsSuccessStatusCode, await lease.Content.ReadAsStringAsync());

        var selection = new DecisionBatchSubmitRequest(preview.Members.Select(Select).ToArray());
        var result = await Post(client, preview, selection);
        var applied = Assert.Single(result.Outcomes, item => item.State == "applied");
        Assert.Equal(preview.Members.Single(item => item.Key == "DESK-1").OccurrenceId, applied.OccurrenceId);
        Assert.Equal("attention-lease-required", Assert.Single(result.Outcomes, item => item.State == "skipped").Cause);
        Assert.Null(result.JobId);
        Assert.Equal(result.Outcomes, (await Post(client, preview, selection)).Outcomes);
        Assert.Equal(result.Outcomes, (await Get(client, preview.Id!)).Outcomes);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("confirmed")]
    [InlineData("rejected")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public async Task Exceptions_use_the_owner_batch_and_project_its_actual_result(string endState)
    {
        WorktreeRepositorySeed.CopySeedTo(Cards);
        Assert.Equal(0, WorktreeRepositorySeed.RunGit(Cards, "branch develop").Code);
        var sha = WorktreeRepositorySeed.RunGit(Cards, "rev-parse HEAD").Out.Trim();
        WriteCard("DESK-1", sha: sha);
        WriteCard("DESK-2", sha: sha);
        WriteCard("DESK-3", sha: sha);
        using var host = Build(networked: true);
        host.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>().SetIntegrationBranch(Project, "develop");
        host.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = _ => new()
        {
            Status = IntegrationStatuses.Integrated, IntegrationBranch = "develop", Sha = sha,
            Verification = new() { State = IntegrationVerificationStates.Verified, Sha = sha, Reason = "Covering checks passed." },
        };
        await SettleReview(host, "DESK-1", sha, "pass");
        await SettleReview(host, "DESK-2", sha, "pass");
        await SettleReview(host, "DESK-3", sha, "concerns");

        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        const string password = "Password for a desk batch fixture.";
        var login = security.Bootstrap(new BootstrapRequest("desk.owner", password, null));
        var owner = security.AuthenticateSession(login.SessionToken)!;
        var secret = security.BeginTotpEnrollment(owner);
        string Code() => SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime);
        security.ConfirmTotpEnrollment(owner, Code());
        var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("Desk delegate", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), owner.User.Id);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        const string elevatedClass = "cards.accept-override";
        var started = security.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "Desk terminal", agent.Id, [elevatedClass]), "127.0.0.1", "test");
        _clock.Advance(TimeSpan.FromSeconds(30));
        security.VerifyStepUp(owner, Code());
        security.ConfirmOperatorSignIn(new(started.UserCode, agent.Id, [elevatedClass], 8), owner, "127.0.0.1");
        var issued = security.PollOperatorSignIn(started.PollHandle);
        using var client = Client(host);
        using var ownerClient = Client(host);
        ownerClient.DefaultRequestHeaders.Add("Cookie", AccessSecurityStore.SessionCookieName + "=" + login.SessionToken);
        ownerClient.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        async Task<HttpResponseMessage> AgentRequest(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(key, issued.Token!, method.Method,
                new Uri(client.BaseAddress!, path).GetLeftPart(UriPartial.Path), _clock.GetUtcNow()));
            return await client.SendAsync(request);
        }
        var attention = await Read<OperatorAttentionResponse>(AgentRequest(HttpMethod.Get, "/api/operator/attention"));
        var groups = await Read<DecisionBatchPreview[]>(AgentRequest(HttpMethod.Post, BatchPath + "/preview",
            new DecisionBatchPreviewRequest(attention.Items.Where(item => item.Type == "human-review.ready")
                .Select(item => item.Id).ToArray())));
        var preview = Assert.Single(groups, item => item.Group.AuthorityPath == "owner-approval");
        Assert.Equal(2, preview.Members.Count);
        Assert.DoesNotContain(preview.Members, member => member.Key == "DESK-3");
        Assert.Contains(groups, item => item.Group.AuthorityPath == "individual" && item.Members.Any(member => member.Key == "DESK-3"));
        var path = BatchPath + "/" + preview.Id;
        using (var incompatible = await AgentRequest(HttpMethod.Post, path, new DecisionBatchSubmitRequest(preview.Members.Select(Select).ToArray())))
            Assert.Equal(HttpStatusCode.BadRequest, incompatible.StatusCode);

        const string reason = "The covering suite verified the published restore measurements.";
        var selection = new DecisionBatchSubmitRequest(preview.Members.Select(member => Select(member) with { Reason = reason }).ToArray(),
            "owner-chat");
        var pending = await Read<DecisionBatchResult>(AgentRequest(HttpMethod.Post, path, selection));
        Assert.Equal("pending", pending.State);
        var approval = Assert.Single(security.ListOperatorBatches());
        Assert.Equal(preview.Id, approval.DecisionDeskPreviewId);
        Assert.All(approval.Items, item => Assert.Null(item.Refusal));
        Assert.Equal(TimeSpan.FromMinutes(30), approval.ExpiresAt - approval.SubmittedAt);
        Assert.Equal("#" + approval.Link, pending.ApprovalLink);
        Assert.Equal(pending.ApprovalLink, (await Read<DecisionBatchResult>(AgentRequest(HttpMethod.Post, path, selection))).ApprovalLink);
        Assert.Single(security.ListOperatorBatches());

        if (endState is "confirmed" or "rejected")
        {
            var stale = preview.Members[1];
            File.AppendAllText(System.IO.Path.Combine(Folder(stale.Key), "task.json"), "\n");
            using var scope = host.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<OperatorBatchService>();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            _clock.Advance(TimeSpan.FromSeconds(30));
            security.VerifyStepUp(owner, Code());
            await service.DecideAsync(approval.Id, new([0, 1], endState == "confirmed"), owner, context, CancellationToken.None);
        }
        else if (endState == "expired") _clock.Advance(TimeSpan.FromMinutes(31));
        else security.RevokeOperatorSession(agent.Id, security.AuthenticateOperatorSession(issued.Token)!.TokenId, owner.User.Id);

        var result = await Get(ownerClient, preview.Id!);
        Assert.Equal(endState, result.State);
        Assert.Equal(endState is "confirmed" or "rejected" ? owner.User.Id : null, result.ApprovedBy);
        Assert.All(result.Outcomes, item => Assert.Equal(reason, item.Reason));
        if (endState == "confirmed")
        {
            Assert.Equal("applied", result.Outcomes[0].State);
            Assert.Equal("skipped", result.Outcomes[1].State);
            Assert.Contains("changed since preview", result.Outcomes[1].Cause);
        }
        else Assert.All(result.Outcomes, item =>
        {
            Assert.Equal("skipped", item.State);
            Assert.False(string.IsNullOrEmpty(item.Cause));
        });
    }

    private async Task SettleReview(WebApplicationFactory<Program> host, string key, string sha, string status)
    {
        var card = host.Services.GetRequiredService<TaskScannerService>().FindJob(key, Cards)!;
        var authority = host.Services.GetRequiredService<AttemptAuthorityService>();
        var authorityKey = TaskIdentity.AuthorityKey(card);
        var brief = BriefVersionStore.ReadCurrent(card.FolderPath);
        var run = authority.AcquireRun(authorityKey, Project, null, "runner", "host", 60, "run-" + key, briefVersion: brief).RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + key), Outcome = "done", ResultSha = sha,
        }).Accepted);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(authorityKey, Project, sha,
            run.AttemptId, brief, AttemptAuthorityService.Hash("policy-" + key), [], "review-" + key));
        Assert.True(created.Accepted, created.Message);
        var review = authority.ClaimReview(created.AttemptId, "reviewer", "host", 60, "claim-" + key).ReviewAttempt!;
        var report = new Contract.ReviewReportRequest("reviewer", "instance", review.Lease!.LeaseId,
            review.LastFence, "report-" + key, "Pass", null, "The review ran its code quality aspect.",
            new(Project, sha, sha, "tree", false, false, "workspace", "namespace"),
            new("host", "reviewer", "instance", "os", "arch", "runtime", new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], [new("code-quality", status, "Product", "The code quality aspect recorded " + status + ".")],
            AuthorityEpoch: review.AuthorityEpoch, BriefSha256: brief);
        var at = _clock.GetUtcNow().UtcDateTime;
        var hash = RemoteReviewSettlementJournal.Hash(report);
        RemoteReviewSettlementJournal.Write(card.FolderPath, new()
        {
            AttemptId = review.AttemptId, TaskKey = authorityKey, IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = hash, Report = report, ReceivedAtUtc = at,
        });
        await RemoteReviewReportEvidence.WriteAsync(card.FolderPath, review.AttemptId, run.AttemptId, report, hash, at, CancellationToken.None);
        Assert.True(authority.SettleReview(new SettleReviewAttemptRequest(
            new(review.AttemptId, review.LastFence, review.AuthorityEpoch, report.IdempotencyKey), sha, ReviewTerminalOutcome.Pass)).Accepted);
        ReviewSubjectStore.Write(card.FolderPath, new()
        {
            TaskKey = key, RunAttemptId = run.AttemptId, ResultSha = sha, AttemptChainId = "chain-" + key,
        });
    }

    private WebApplicationFactory<Program> Build(bool networked = false)
    {
        var host = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = System.IO.Path.Combine(_root + "-keys", "secrets.kek"),
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = Cards,
                ["WatchPaths:0:RootPath"] = Cards,
                ["WatchPaths:0:RepositoryPath"] = Cards,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddSingleton<TimeProvider>(_clock);
                services.AddHostedService(provider => provider.GetRequiredService<BatchMoveJobCoordinator>());
            });
        });
        host.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Cards, Project, "default");
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        return host;
    }

    private void WriteCard(string key, string content = "pass", bool report = true, string? sha = null)
    {
        var folder = Folder(key);
        Directory.CreateDirectory(System.IO.Path.Combine(folder, "results"));
        void Write(string file, string value) => File.WriteAllText(System.IO.Path.Combine(folder, file), value);
        Write("task.json", JsonSerializer.Serialize(new
        {
            id = key, key, title = "Restore measurements for " + key, state = TaskStates.HumanReview, mode = sha is null ? TaskModes.Research : TaskModes.Coding,
            kind = "task", requiresIntegration = sha is not null, enteredLaneAt = _clock.GetUtcNow(),
            commits = sha is null ? [] : new[] { new TaskCommitInfo { Sha = sha } },
        }));
        Write("prompt.md", Prompt);
        Write("status.md", "Delivery is in review.");
        if (report) Write("results/report.html", "<html><body><p>Restore measurements</p></body></html>");
        CompletionContentEvidence.WriteLocalContext(folder, RunDispositionPolicy.BriefVersion(Prompt), "desk-run",
            _clock.GetUtcNow().UtcDateTime);
        Write("aspect-requirement-fit.json", JsonSerializer.Serialize(new { status = content, summary = "Delivery was reviewed." }));
    }

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static async Task<DecisionBatchPreview[]> Preview(HttpClient client)
    {
        var attention = await Read<OperatorAttentionResponse>(client.GetAsync("/api/operator/attention"));
        return await Read<DecisionBatchPreview[]>(client.PostAsJsonAsync(BatchPath + "/preview",
            new DecisionBatchPreviewRequest(attention.Items.Where(item => item.Type == "human-review.ready")
                .Select(item => item.Id).ToArray())));
    }

    private static DecisionBatchSelection Select(DecisionBatchMember member)
        => new(member.OccurrenceId, member.Key, member.Revision, member.CardRevision, "Verified measurements for " + member.Key);

    private static async Task<HttpStatusCode> PostStatus(HttpClient client, DecisionBatchPreview preview, DecisionBatchSelection[] members)
    {
        using var response = await client.PostAsJsonAsync(BatchPath + "/" + preview.Id, new DecisionBatchSubmitRequest(members));
        return response.StatusCode;
    }

    private static Task<DecisionBatchResult> Post(HttpClient client, DecisionBatchPreview preview, DecisionBatchSubmitRequest request)
        => Read<DecisionBatchResult>(client.PostAsJsonAsync(BatchPath + "/" + preview.Id, request));

    private static Task<DecisionBatchResult> Get(HttpClient client, string id)
        => Read<DecisionBatchResult>(client.GetAsync(BatchPath + "/" + id));

    private static async Task<DecisionBatchResult> WaitForResult(HttpClient client, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var result = await Get(client, id);
            if (result.State != "queued" && result.State != "running") return result;
            await Task.Delay(25, deadline.Token);
        }
    }

    private static async Task<T> Read<T>(Task<HttpResponseMessage> response)
    {
        using var reply = await response;
        var body = await reply.Content.ReadAsStringAsync();
        Assert.True(reply.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_root + "-keys")) Directory.Delete(_root + "-keys", recursive: true);
    }
}
