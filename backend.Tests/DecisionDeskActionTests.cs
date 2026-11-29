using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Persistence;
using AgentStudio.Projects;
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

public sealed class DecisionDeskActionTests : IDisposable
{
    private const string Project = "alpha";
    private const string Key = "ALPHA-1";
    private const string Prompt = "Measure restore time and publish the measurements.";
    private const string Reason = "The remaining concern is acceptable for this delivery.";
    private const string Password = "An owner password for the desk tests.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "desk-action-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_root, "tasks");
    private string Repository => Path.Combine(_root, "repository");
    private string Card => TaskStorageLayout.JobDir(Store, 1, Key);
    private string Keys => _root + "-keys";

    [Theory]
    [InlineData("  ")]
    [InlineData("too few")]
    public async Task Override_reason_uses_the_existing_eight_character_floor(string reason)
    {
        WriteCard();
        using var host = Build();
        using var client = Client(host);
        var detail = await Detail(client);
        var refused = await Receipt(Command(client, "accept-with-reason", detail, reason: reason), HttpStatusCode.BadRequest);
        Assert.Contains("at least 8", refused.Failure?.GetProperty("error").GetString());
        Assert.Equal("refused", refused.Status);
        Assert.Null(refused.Effect);
        Assert.Equal(TaskStates.HumanReview, Find(host).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concern_override_respects_the_mandatory_report(bool report)
    {
        WriteCard(content: "concerns", report: report);
        using var host = Build();
        using var client = Client(host);
        var detail = await Detail(client);
        var receipt = await Receipt(Command(client, "accept-with-reason", detail),
            report ? HttpStatusCode.OK : HttpStatusCode.Conflict);
        if (!report)
        {
            Assert.Equal("refused", receipt.Status);
            Assert.Null(receipt.Effect);
            Assert.Contains("results/report.html", receipt.Failure?.GetProperty("error").GetString());
            Assert.Equal(TaskStates.HumanReview, Find(host).State);
            return;
        }

        Assert.Equal("applied", receipt.Status);
        Assert.Equal(Reason, receipt.Intent.Reason);
        Assert.Equal(detail.Revision, receipt.Intent.SourceRevision);
        Assert.Equal(_clock.GetUtcNow(), receipt.RecordedAtUtc);
        Assert.Equal(TaskStates.Completed, receipt.Effect?.Lane);
        Assert.Equal(receipt.Id, Find(host).CompletionClaim?.OperationId);
        Assert.Contains(Events(host), item => item.Kind == TimelineEventKinds.CompletionContentOverridden);
        Assert.Single(Events(host), item => item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("operationId") == receipt.Id);
        var audit = host.Services.GetRequiredService<AccessSecurityStore>().ControlPlaneAudit
            .Read(receipt.AuditSequence!.Value, 1).Single();
        Assert.Equal(receipt.Id, audit.Details?.GetProperty("operationId").GetString());
        Assert.Equal(receipt.Actor, audit.Actor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_old_epoch_attempt_is_overridable_but_a_different_current_attempt_is_fenced(bool different)
    {
        var sha = Publish();
        WriteCard(mode: TaskModes.Coding, sha: sha);
        ReviewSubjectStore.Write(Card, new ReviewSubjectRecord
        {
            TaskKey = Key, RunAttemptId = "old-epoch-run", ResultSha = sha, AttemptChainId = "old-chain",
        });
        var authorityPath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(authorityPath)!);
        File.WriteAllText(authorityPath, """{"authorityEpoch":2}""");
        using var host = Build(guarded: true);
        SetVerification(host, sha, covered: true);
        var authority = host.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(2, authority.AuthorityEpoch);
        if (different)
            Assert.NotNull(authority.AcquireRun(Key, Project, null, "runner", "host", 60, "other-claim").RunAttempt);
        using var client = Client(host);
        var detail = await Detail(client);
        var receipt = await Receipt(Command(client, "accept-with-reason", detail),
            different ? HttpStatusCode.Conflict : HttpStatusCode.OK);

        Assert.Equal(different ? "refused" : "applied", receipt.Status);
        Assert.Equal(different ? TaskStates.HumanReview : TaskStates.Completed, Find(host).State);
        if (different)
        {
            Assert.Null(receipt.Effect);
            Assert.Contains("is stale; current RunAttempt", receipt.Failure?.GetProperty("error").GetString());
            Assert.DoesNotContain(Events(host), item => item.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
        }
        else
        {
            var lineage = Assert.Single(Events(host), item => item.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
            Assert.Equal("2", lineage.Details!["authorityEpoch"]);
            Assert.Equal("old-epoch-run", lineage.Details["subjectRunAttemptId"]);
        }
    }

    [Fact]
    public async Task Owner_approved_override_with_passing_card_review_refuses_uncovered_publication()
    {
        var sha = Publish();
        WriteCard(mode: TaskModes.Coding, sha: sha);
        using var host = Build(networked: true, guarded: true);
        SetVerification(host, sha, covered: false);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var ownerSession = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
        var owner = security.AuthenticateSession(ownerSession.SessionToken)!;
        var secret = security.BeginTotpEnrollment(owner);
        security.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("desk operator", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), owner.User.Id);
        var session = security.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), owner.User.Id);
        using var client = Client(host, session.Secret);
        var detail = await Detail(client);

        var pending = await Receipt(Command(client, "accept-with-reason", detail), HttpStatusCode.Accepted);
        Assert.Equal("pending-approval", pending.Status);
        Assert.Null(pending.Effect);
        Assert.Equal(pending.Id, (await Receipt(Command(client, "accept-with-reason", detail), HttpStatusCode.Accepted)).Id);
        var approvalId = Assert.Single(security.ListOperatorApprovals()).Id;
        Assert.Equal(approvalId, pending.ApprovalId);

        _clock.Advance(TimeSpan.FromSeconds(30));
        var login = security.Login("desk.owner", Password, "desk-test", SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        owner = security.AuthenticateSession(login.SessionToken)!;
        _clock.Advance(TimeSpan.FromSeconds(30));
        security.VerifyStepUp(owner, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        security.DecideOperatorApproval(approvalId, true, new DecideOperatorApprovalRequest(null), owner);

        var refused = await Receipt(Command(client, "accept-with-reason", detail, approval: approvalId), HttpStatusCode.Conflict);
        Assert.Equal("refused", refused.Status);
        Assert.Equal(pending.Id, refused.Id);
        Assert.Equal(sha, refused.UncoveredPublication);
        Assert.EndsWith("/external-verifications", refused.ProofRoute);
        Assert.Equal(owner.User.Id, refused.ApprovedBy);
        Assert.Equal(TimelineActors.Human(owner.User.Id), refused.DelegatedBy);
        Assert.Equal(pending.Actor, refused.Actor);
        Assert.Null(refused.Effect);
        Assert.Equal(TaskStates.HumanReview, Find(host).State);
        Assert.Null(Find(host).CompletionClaim);
        Assert.Equal(refused.Id, (await Receipt(Command(client, "accept-with-reason", detail, approval: approvalId),
            HttpStatusCode.Conflict)).Id);
    }

    [Fact]
    public async Task Send_back_recovers_the_same_queued_intent_after_a_failed_receipt_write_and_host_restart()
    {
        const string instruction = "Add the restore-duration samples and repeat the smoke test.";
        WriteCard();
        DecisionSource detail;
        string id;
        using (var host = Build(runQueue: true, failAppliedReceipt: true))
        using (var client = Client(host))
        {
            detail = await Detail(client);
            using var lost = await Command(client, "send-back", detail, instruction: instruction);
            Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
            Assert.Equal(TaskStates.Ready, Find(host).State);
            id = Find(host).PendingIntent!.IntentId!;
        }

        using var restarted = Build(runQueue: true);
        using var retry = Client(restarted);
        var receiptPath = $"/api/operator/attention/{Project}/receipts/{id}";
        var recovered = await Receipt(retry.GetAsync(receiptPath), HttpStatusCode.OK);
        Assert.Equal("applied", recovered.Status);
        Assert.Equal(new DecisionDeskEffect(TaskStates.Ready, "queued", id), recovered.Effect);
        Assert.Equal(instruction, recovered.Intent.Instruction);
        Assert.Equal(id, (await Receipt(Command(retry, "send-back", detail, instruction: instruction), HttpStatusCode.OK)).Id);
        Assert.Contains(instruction, Find(restarted).PendingIntent!.Prompt);
        Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("operationId") == id);
        using var changed = await Command(retry, "send-back", detail, instruction: "Replace the delivery.");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Contains("idempotency-key-reused", await changed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Api_token_lease_revision_and_project_scope_are_enforced_before_acceptance()
    {
        WriteCard();
        using var host = Build(networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
        string Token(string role, string project) => security.CreateApiToken(new CreateApiTokenRequest("desk " + project,
            role, [project], _clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.User.Id).Secret;
        using var client = Client(host, Token(StudioRoles.Operator, Project));
        using var other = Client(host, Token(StudioRoles.Operator, "beta"));
        using var viewer = Client(host, Token(StudioRoles.Viewer, Project));
        var detail = await Detail(client);

        var noLease = await Receipt(Command(client, "accept", detail, requestKey: "no-lease"), HttpStatusCode.Conflict);
        Assert.Equal("attention-lease-required", noLease.Failure?.GetProperty("error").GetString());
        using var attention = await client.PostAsync($"/api/tasks/{Key}/attention?project={Project}", null);
        attention.EnsureSuccessStatusCode();
        var noMatch = await Receipt(Command(client, "accept", detail, requestKey: "no-header", ifMatch: ""), (HttpStatusCode)428);
        Assert.Equal("card-revision-required", noMatch.Failure?.GetProperty("error").GetString());
        var stale = await Receipt(Command(client, "accept", detail with { Revision = "earlier-evidence" },
            requestKey: "stale"), HttpStatusCode.PreconditionFailed);
        Assert.Equal("stale-decision-evidence", stale.Failure?.GetProperty("error").GetString());
        using var denied = await Command(viewer, "accept", detail);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(TaskStates.HumanReview, Find(host).State);

        var duplicates = await Task.WhenAll(
            Receipt(Command(client, "accept", detail), HttpStatusCode.OK),
            Receipt(Command(client, "accept", detail), HttpStatusCode.OK));
        var accepted = duplicates[0];
        Assert.Equal(accepted.Id, duplicates[1].Id);
        Assert.Equal(TaskStates.Completed, accepted.Effect?.Lane);
        Assert.Equal("applied", accepted.Status);
        Assert.Single(Events(host), row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        using var hidden = await other.GetAsync($"/api/operator/attention/{Project}/receipts/{accepted.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);
    }

    [Fact]
    public async Task A_failed_follow_up_write_does_not_appear_applied()
    {
        WriteCard();
        using var host = Build(runQueue: true, failPendingIntent: true);
        using var client = Client(host);
        var detail = await Detail(client);
        var receipt = await Receipt(Command(client, "send-back", detail,
            instruction: "Measure the gap again."), HttpStatusCode.InternalServerError);
        Assert.Equal("failed", receipt.Status);
        Assert.Equal(receipt.Id, (await Receipt(Command(client, "send-back", detail,
            instruction: "Measure the gap again."), HttpStatusCode.InternalServerError)).Id);
        Assert.Null(receipt.Effect);
        Assert.Null(Find(host).PendingIntent);
        Assert.Equal(TaskStates.HumanReview, Find(host).State);
    }

    private WebApplicationFactory<Program> Build(bool networked = false, bool guarded = false, bool runQueue = false,
        bool failAppliedReceipt = false, bool failPendingIntent = false)
    {
        Directory.CreateDirectory(Repository);
        var host = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = Path.Combine(Keys, "secrets.kek"),
                ["DeliveryChain:Guarded"] = guarded.ToString(),
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = Store,
                ["WatchPaths:0:RootPath"] = Repository,
                ["WatchPaths:0:RepositoryPath"] = Repository,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddSingleton<TimeProvider>(_clock);
                if (runQueue) services.AddHostedService(provider => provider.GetRequiredService<TaskRunnerService>());
                if (failAppliedReceipt || failPendingIntent)
                    services.AddSingleton<IAtomicJsonFileWriter>(new SelectiveWriteFailure(failAppliedReceipt, failPendingIntent));
            });
        });
        var projects = host.Services.GetRequiredService<ProjectRegistry>();
        projects.EnsureProjectForStorage(Store, Project, "default");
        if (networked) projects.EnsureProjectForStorage(Path.Combine(_root, "beta"), "beta", "default");
        host.Services.GetRequiredService<ProjectSettingsService>().SetIntegrationBranch(Project, "develop");
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        return host;
    }

    private void WriteCard(string mode = TaskModes.Research, string content = "pass", bool report = true, string? sha = null)
    {
        Directory.CreateDirectory(Path.Combine(Card, "results"));
        File.WriteAllText(Path.Combine(Card, "task.json"), JsonSerializer.Serialize(new
        {
            id = Key, key = Key, title = Key, state = TaskStates.HumanReview, mode, kind = "task",
            requiresIntegration = sha is not null, enteredLaneAt = _clock.GetUtcNow(),
            commits = sha is null ? [] : new[] { new TaskCommitInfo { Sha = sha } },
        }, Json));
        File.WriteAllText(Path.Combine(Card, "prompt.md"), Prompt);
        File.WriteAllText(Path.Combine(Card, "status.md"), "Delivery is in review.");
        if (report) File.WriteAllText(Path.Combine(Card, "results", "report.html"),
            "<html><body><p>Restore measurements</p></body></html>");
        CompletionContentEvidence.WriteLocalContext(Card, RunDispositionPolicy.BriefVersion(Prompt), "local-test-run",
            _clock.GetUtcNow().UtcDateTime);
        File.WriteAllText(Path.Combine(Card, "aspect-requirement-fit.json"),
            JsonSerializer.Serialize(new { status = content, summary = "Delivery evidence reviewed." }, Json));
    }

    private string Publish()
    {
        Directory.CreateDirectory(Repository);
        Git("init", "-q", "-b", "develop");
        File.WriteAllText(Path.Combine(Repository, "delivery.txt"), "Measured restore.");
        Git("add", "delivery.txt");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-qm", "Published delivery");
        return Git("rev-parse", "HEAD").Trim();
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repository, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var git = Process.Start(start)!;
        var stdout = git.StandardOutput.ReadToEnd();
        var stderr = git.StandardError.ReadToEnd();
        Assert.True(git.WaitForExit(10_000) && git.ExitCode == 0, stderr);
        return stdout;
    }

    private static void SetVerification(WebApplicationFactory<Program> host, string sha, bool covered)
        => host.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = _ => new TaskIntegrationStatus
        {
            Status = IntegrationStatuses.Integrated, Sha = sha, IntegrationBranch = "develop",
            Verification = new TaskIntegrationVerification
            {
                State = covered ? IntegrationVerificationStates.Verified : IntegrationVerificationStates.Unverified,
                Sha = sha, Reason = covered ? "The published SHA passed the full suite." : "No covering proof for the published tree.",
            },
        };

    private TaskInfo Find(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<TaskScannerService>().FindJob(Key, Store)!;

    private List<TimelineEvent> Events(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<TimelineLog>().ReadAll(Find(host).FolderPath);

    private static HttpClient Client(WebApplicationFactory<Program> host, string? secret = null)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (secret is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }

    private static async Task<DecisionSource> Detail(HttpClient client)
    {
        var attention = await client.GetFromJsonAsync<OperatorAttentionResponse>("/api/operator/attention");
        var occurrence = Assert.Single(attention!.Items, item => item.CardKey == Key).Id;
        using var response = await client.PostAsJsonAsync("/api/operator/attention/detail",
            new DecisionDeskQuery(occurrence, "card", Key, Project));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new DecisionSource(result.GetProperty("occurrenceId").GetString()!,
            result.GetProperty("revision").GetString()!,
            result.GetProperty("delivery").GetProperty("cardRevision").GetString()!);
    }

    private static async Task<HttpResponseMessage> Command(HttpClient client, string action, DecisionSource detail,
        string reason = Reason, string? instruction = null, string requestKey = "desk-command", string? approval = null,
        string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/operator/attention/{Project}/cards/{Key}/{action}")
        {
            Content = JsonContent.Create(new DecisionDeskActionRequest(detail.OccurrenceId, detail.Revision, reason, requestKey, instruction)),
        };
        if (ifMatch != "")
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch ?? detail.CardRevision);
        if (approval is not null) request.Headers.Add(OperatorApprovalHeaders.Approval, approval);
        return await client.SendAsync(request);
    }

    private static async Task<DecisionDeskReceipt> Receipt(Task<HttpResponseMessage> response, HttpStatusCode expected)
    {
        using var answered = await response;
        var body = await answered.Content.ReadAsStringAsync();
        Assert.True(answered.StatusCode == expected, $"Expected {expected}, received {answered.StatusCode}: {body}");
        return JsonSerializer.Deserialize<DecisionDeskReceipt>(body, Json)!;
    }

    private sealed record DecisionSource(string OccurrenceId, string Revision, string CardRevision);

    private sealed class SelectiveWriteFailure(bool appliedReceipt, bool pendingIntent) : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _writer = new();
        public void ReplaceExisting(string path, string content)
        {
            if (pendingIntent && Path.GetFileName(path) == "pending-intent.json")
                throw new IOException("Simulated failure to save the follow-up intent.");
            _writer.ReplaceExisting(path, content);
        }

        public void Write(string path, string content)
        {
            if (appliedReceipt && Path.GetFileName(Path.GetDirectoryName(path)) == "decision-desk"
                && content.Contains("\"Status\":\"applied\"", StringComparison.Ordinal))
                throw new IOException("Simulated failure to return the applied receipt.");
            _writer.Write(path, content);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(Keys)) Directory.Delete(Keys, recursive: true);
    }
}
