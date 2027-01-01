using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskActionTests : IDisposable
{
    internal const string Project = "alpha";
    internal const string Key = "ALPHA-1";
    private const string Prompt = "Measure restore time and publish the measurements.";
    internal const string Reason = "The remaining concern is acceptable for this delivery.";
    private const string Password = "An owner password for the desk tests.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "desk-action-" + Guid.NewGuid().ToString("N"));
    internal string Store => Path.Combine(_root, "cards");
    private string Repository => Path.Combine(_root, "repository");
    internal DateTime FixtureTime => _clock.GetUtcNow().UtcDateTime;
    internal string Card => TaskStorageLayout.JobDir(Store, 1, Key);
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
        Assert.Empty(await DecisionDeskJournalTests.Journal(client));

        _clock.Advance(TimeSpan.FromSeconds(30));
        var login = security.Login("desk.owner", Password, "desk-test", SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        owner = security.AuthenticateSession(login.SessionToken)!;
        _clock.Advance(TimeSpan.FromSeconds(30));
        owner = security.ConfirmStepUp(owner, StepUpActions.OperatorApprovalDecide, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        security.DecideOperatorApproval(approvalId, true, new DecideOperatorApprovalRequest(null), owner);

        var refused = await Receipt(Command(client, "accept-with-reason", detail, approval: approvalId), HttpStatusCode.Conflict);
        Assert.Equal("refused", refused.Status);
        Assert.Equal(pending.Id, refused.Id);
        Assert.Equal(sha, refused.UncoveredPublication);
        Assert.EndsWith("/operator-candidate-verifications", refused.ProofRoute);
        Assert.Equal(owner.User.Id, refused.ApprovedBy);
        Assert.Equal(TimelineActors.Human(owner.User.Id), refused.DelegatedBy);
        Assert.Equal(pending.Actor, refused.Actor);
        Assert.Null(refused.Effect);
        Assert.Equal(TaskStates.HumanReview, Find(host).State);
        Assert.Null(Find(host).CompletionClaim);
        Assert.Empty(await DecisionDeskJournalTests.Journal(client));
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
        Assert.Contains(recovered.Evidence, link => link.Label == "Reviews");
        Assert.Contains(recovered.Evidence, link => link.Href == recovered.Timeline);
        Assert.Equal(id, (await Receipt(Command(retry, "send-back", detail, instruction: instruction), HttpStatusCode.OK)).Id);
        Assert.Contains(instruction, Find(restarted).PendingIntent!.Prompt);
        Assert.NotNull(recovered.DecisionId);
        var cost = await retry.GetFromJsonAsync<StudioDecisionCost>($"/api/decision-records/{recovered.DecisionId}/cost");
        var round = Assert.Single(cost!.Consequences.Items);
        Assert.Equal(("round", id), (round.Kind, round.Id));
        Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("operationId") == id);
        using var changed = await Command(retry, "send-back", detail, instruction: "Replace the delivery.");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Contains("idempotency-key-reused", await changed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_back_recovers_the_committed_ready_move_and_finishes_decision_records(bool flat)
    {
        const string instruction = "Repeat the restore test and include the measured durations.";
        WriteCard(flat: flat);
        if (!flat) Directory.CreateDirectory(Path.Combine(Store, TaskStates.Ready));
        DecisionSource detail;
        string id;
        string decisionId;
        string folderAfterMove;
        using (var host = Build(runQueue: true, failEffectCheckpoint: true))
        using (var client = Client(host))
        {
            var orchestration = host.Services.GetRequiredService<MonolithOrchestrationStore>();
            decisionId = orchestration.Create(Project, Key, OrchestrationStage.ReviewDecision,
                "{}", "prior-round", TaskStates.HumanReview, "prior-attempt", 1, 1).RunId;
            detail = await Detail(client);
            Directory.CreateDirectory(TaskPaths.TimelineLog(Find(host).FolderPath));
            using var lost = await Command(client, "send-back", detail, instruction: instruction);
            Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
            var moved = Find(host);
            Assert.Equal(TaskStates.Ready, moved.State);
            id = moved.PendingIntent!.IntentId!;
            folderAfterMove = moved.FolderPath;
            Assert.Equal("pending", orchestration.Get(decisionId)!.Status);
            Assert.Empty(Events(host));
        }
        Directory.Delete(TaskPaths.TimelineLog(folderAfterMove));

        using var restarted = Build(runQueue: true);
        using var retry = Client(restarted);
        var recovered = await Receipt(retry.GetAsync($"/api/operator/attention/{Project}/receipts/{id}"), HttpStatusCode.OK);
        Assert.Equal("applied", recovered.Status);
        Assert.Equal(new DecisionDeskEffect(TaskStates.Ready, "queued", id), recovered.Effect);
        Assert.Equal("cancelled", restarted.Services.GetRequiredService<MonolithOrchestrationStore>().Get(decisionId)!.Status);
        var timeline = Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        Assert.Equal(TimelineActors.Human("local-default"), timeline.Actor);
        Assert.Equal(id, timeline.Details!["operationId"]);
        Assert.Equal(instruction, timeline.Details["note"]);
        var audit = restarted.Services.GetRequiredService<AccessSecurityStore>().ControlPlaneAudit;
        var entry = Assert.Single(audit.Read(0, 1000), row => row.Operation == HumanReviewDecisionEndpoints.SendBackOperation);
        Assert.Equal(timeline.Actor, entry.Actor);
        Assert.Equal(id, entry.Details?.GetProperty("operationId").GetString());
        var replay = await Receipt(Command(retry, "send-back", detail, instruction: instruction), HttpStatusCode.OK);
        Assert.Equal(recovered.ResolvedAtUtc, replay.ResolvedAtUtc);
        Assert.Single(Events(restarted), row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        Assert.Single(audit.Read(0, 1000), row => row.Operation == HumanReviewDecisionEndpoints.SendBackOperation);
    }

    [Fact]
    public async Task Read_persists_the_saved_send_back_even_when_a_later_round_replaces_its_intent()
    {
        const string instruction = "Measure the gap again.";
        WriteCard(flat: false);
        var blockedTarget = Path.Combine(Store, TaskStates.Ready, Key);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedTarget)!);
        File.WriteAllText(blockedTarget, "This path prevents promotion to Ready.");
        DecisionSource detail;
        string id;
        using (var host = Build(runQueue: true, failAppliedReceipt: true))
        using (var client = Client(host))
        {
            detail = await Detail(client);
            using var lost = await Command(client, "send-back", detail, instruction: instruction);
            Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
            Assert.Equal(TaskStates.HumanReview, Find(host).State);
            id = Find(host).PendingIntent!.IntentId!;
        }
        var receiptPath = $"/api/operator/attention/{Project}/receipts/{id}";
        DecisionDeskReceipt saved;
        using (var recovered = Build(runQueue: true))
        using (var client = Client(recovered))
        {
            saved = await Receipt(client.GetAsync(receiptPath), HttpStatusCode.OK);
            Assert.Equal("applied", saved.Status);
            Assert.Equal(new DecisionDeskEffect(TaskStates.HumanReview, "saved", id), saved.Effect);
            Assert.Equal("applied", recovered.Services.GetRequiredService<DecisionDeskReceiptStore>().Read(id)!.Status);
            File.Delete(blockedTarget);
            using var later = await client.PostAsJsonAsync($"/api/tasks/{Key}/human-review/send-back?project={Project}",
                new HumanReviewDecisionRequest("A later instruction for the next run."));
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
            Assert.Equal(TaskStates.Ready, Find(recovered).State);
            Assert.NotEqual(id, Find(recovered).PendingIntent!.IntentId);
        }

        using var restarted = Build(runQueue: true);
        using var retry = Client(restarted);
        var replay = await Receipt(Command(retry, "send-back", detail, instruction: instruction), HttpStatusCode.OK);
        Assert.Equal(saved.Effect, replay.Effect);
        Assert.Equal(saved.ResolvedAtUtc, replay.ResolvedAtUtc);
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
        Assert.Empty(await DecisionDeskJournalTests.Journal(client));

        using var dismissed = await client.PostAsJsonAsync("/api/operator/attention/dismiss",
            new AttentionDismissRequest([detail.OccurrenceId], "The queue item was inspected."));
        Assert.Equal(HttpStatusCode.NoContent, dismissed.StatusCode);
        Assert.Empty(await DecisionDeskJournalTests.Journal(client));
    }

    internal WebApplicationFactory<Program> Build(bool networked = false, bool guarded = false, bool runQueue = false,
        bool failAppliedReceipt = false, bool failPendingIntent = false, bool failEffectCheckpoint = false)
    {
        Directory.CreateDirectory(Repository);
        var host = new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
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
                if (failAppliedReceipt || failPendingIntent || failEffectCheckpoint)
                    services.AddSingleton<IAtomicJsonFileWriter>(
                        new SelectiveWriteFailure(failAppliedReceipt, failPendingIntent, failEffectCheckpoint));
            });
        });
        var projects = host.Services.GetRequiredService<ProjectRegistry>();
        projects.EnsureProjectForStorage(Store, Project, "default");
        if (networked) projects.EnsureProjectForStorage(Path.Combine(_root, "beta"), "beta", "default");
        host.Services.GetRequiredService<ProjectSettingsService>().SetIntegrationBranch(Project, "develop");
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        return host;
    }

    internal void WriteCard(string mode = TaskModes.Research, string content = "pass", bool report = true, string? sha = null,
        bool flat = true, string key = Key, string state = TaskStates.HumanReview)
    {
        TaskStorageLayout.TryParseKeyNumber(key, out var number);
        var folder = flat ? TaskStorageLayout.JobDir(Store, number, key) : Path.Combine(Store, state, key);
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state, mode, kind = "task",
            requiresIntegration = sha is not null, enteredLaneAt = _clock.GetUtcNow(),
            commits = sha is null ? [] : new[] { new TaskCommitInfo { Sha = sha } },
        }, Json));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), Prompt);
        File.WriteAllText(Path.Combine(folder, "status.md"), "Delivery is in review.");
        if (report) File.WriteAllText(Path.Combine(folder, "results", "report.html"),
            "<html><body><p>Restore measurements</p></body></html>");
        CompletionContentEvidence.WriteLocalContext(folder, RunDispositionPolicy.BriefVersion(Prompt), "local-test-run",
            _clock.GetUtcNow().UtcDateTime);
        File.WriteAllText(Path.Combine(folder, "aspect-requirement-fit.json"),
            JsonSerializer.Serialize(new { status = content, summary = "Delivery evidence reviewed." }, Json));
    }

    internal string Publish()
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

    internal static void SetVerification(WebApplicationFactory<Program> host, string sha, bool covered)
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

    internal static HttpClient Client(WebApplicationFactory<Program> host, string? secret = null)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (secret is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }

    private static async Task<DecisionSource> Detail(HttpClient client, string key = Key)
    {
        var attention = await client.GetFromJsonAsync<OperatorAttentionResponse>("/api/operator/attention");
        var occurrence = Assert.Single(attention!.Items, item => item.CardKey == key).Id;
        using var response = await client.PostAsJsonAsync("/api/operator/attention/detail",
            new DecisionDeskQuery(occurrence, "card", key, Project));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new DecisionSource(result.GetProperty("occurrenceId").GetString()!,
            result.GetProperty("revision").GetString()!,
            result.GetProperty("delivery").GetProperty("cardRevision").GetString()!);
    }

    private static async Task<HttpResponseMessage> Command(HttpClient client, string action, DecisionSource detail,
        string reason = Reason, string? instruction = null, string requestKey = "desk-command", string? approval = null,
        string? ifMatch = null, string card = Key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/operator/attention/{Project}/cards/{card}/{action}")
        {
            Content = JsonContent.Create(new DecisionDeskActionRequest(detail.OccurrenceId, detail.Revision, reason, requestKey, instruction)),
        };
        if (ifMatch != "")
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch ?? detail.CardRevision);
        if (approval is not null) request.Headers.Add(OperatorApprovalHeaders.Approval, approval);
        return await client.SendAsync(request);
    }

    internal static async Task<DecisionDeskReceipt> Receipt(Task<HttpResponseMessage> response, HttpStatusCode expected)
    {
        using var answered = await response;
        var body = await answered.Content.ReadAsStringAsync();
        Assert.True(answered.StatusCode == expected, $"Expected {expected}, received {answered.StatusCode}: {body}");
        return JsonSerializer.Deserialize<DecisionDeskReceipt>(body, Json)!;
    }

    private sealed record DecisionSource(string OccurrenceId, string Revision, string CardRevision);

    private sealed class SelectiveWriteFailure(bool appliedReceipt, bool pendingIntent, bool effectCheckpoint) : IAtomicJsonFileWriter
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
            if (Path.GetFileName(Path.GetDirectoryName(path)) == "decision-desk")
            {
                if (appliedReceipt && content.Contains("\"Status\":\"applied\"", StringComparison.Ordinal))
                    throw new IOException("Simulated failure to save the applied receipt.");
                if (effectCheckpoint && content.Contains("\"Status\":\"recorded\"", StringComparison.Ordinal)
                    && content.Contains("\"Effect\":{", StringComparison.Ordinal))
                    throw new IOException("Simulated failure to save the effect checkpoint.");
            }
            _writer.Write(path, content);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(Keys)) Directory.Delete(Keys, recursive: true);
    }
}
