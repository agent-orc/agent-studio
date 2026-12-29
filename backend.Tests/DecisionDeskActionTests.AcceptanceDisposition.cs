using System.Net;
using System.Net.Http.Json;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Runner;
using System.Text.Json.Serialization;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskActionTests
{
    [Fact]
    public async Task AcceptanceDisposition_waits_without_immutable_result_identity()
    {
        WriteCard(content: "concerns", key: Key, state: TaskStates.HumanReview);
        using var host = Build(networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var ownerSession = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
        var owner = security.AuthenticateSession(ownerSession.SessionToken)!;
        var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("desk operator", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), owner.User.Id);
        var session = security.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), owner.User.Id);
        using var client = Client(host, session.Secret);
        var card = Find(host);
        var report = Path.Combine(card.FolderPath, "results", "report.html");
        Assert.True(File.Exists(report));
        File.Delete(report);
        Directory.CreateDirectory(report);

        var disposition = await ReadDisposition(host, client, Key);

        Assert.Equal(AcceptanceDispositionKind.Wait, disposition.Kind);
        Assert.Null(disposition.Command);
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("approve")]
    [InlineData("pickup")]
    public async Task AcceptanceDisposition_exact_approval_withdrawal_or_pickup(string outcome)
    {
        var key = outcome == "pickup" ? "AGT-4122" : Key;
        WriteCard(content: "concerns", key: key, state: outcome == "withdraw" ? TaskStates.HumanReview : TaskStates.Ready);
        using var host = Build(networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var ownerSession = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
        var owner = security.AuthenticateSession(ownerSession.SessionToken)!;
        var secret = security.BeginTotpEnrollment(owner);
        security.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("desk operator", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), owner.User.Id);
        var session = security.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), owner.User.Id);
        using var client = Client(host, session.Secret);
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        if (outcome != "withdraw")
            Assert.NotNull(host.Services.GetRequiredService<TaskMutationService>().SavePendingIntent(
                key, ContinueModes.Continue, "Measure cold-host recovery.", "fixture", null, Store));
        var disposition = await ReadDisposition(host, client, key);
        Assert.Equal(AcceptanceDispositionKind.DraftOverride, disposition.Kind);
        Assert.Equal("owner", disposition.Owner);
        var family = OperatorFamilyCatalog.Find(disposition.Command!.Acceptance!.Family);
        Assert.NotNull(family);
        Assert.False(family.Delegable);
        Assert.Equal(OperatorTier.T2, family.Operation.Tier);
        Assert.Equal("concerns", disposition.Command!.Acceptance!.Concern.Verdict);
        Assert.Equal("results/report.html", disposition.Command.Acceptance.ResultRef);
        Assert.Equal(64, disposition.Command.Acceptance.ResultDigest?.Length);

        var pending = await Receipt(SubmitDisposition(client, disposition), HttpStatusCode.Accepted);
        Assert.Equal("pending-approval", pending.Status);
        Assert.Null(pending.Effect);
        var approval = Assert.Single(security.ListOperatorApprovals());
        Assert.Contains("Record the missing measurement", approval.Parameters);

        var receiptUrl = $"/api/operator/attention/{Project}/receipts/{pending.Id}";
        _clock.Advance(TimeSpan.FromSeconds(30));
        var login = security.Login("desk.owner", Password, "desk-test",
            SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        owner = security.AuthenticateSession(login.SessionToken)!;
        using var ownerClient = Client(host);
        ownerClient.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        ownerClient.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        ownerClient.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        if (outcome == "withdraw")
        {
            var withdrawn = await Receipt(ownerClient.PostAsync(receiptUrl + "/withdraw", null), HttpStatusCode.OK);
            Assert.Equal("withdrawn", withdrawn.Status);
            Assert.Equal(approval.Id, withdrawn.ApprovalId);
            Assert.Equal(OperatorApprovalStates.Cancelled,
                OperatorApprovalPolicy.State(Assert.Single(security.ListOperatorApprovals()), _clock.GetUtcNow().UtcDateTime));
            Assert.Equal("withdrawn", (await Receipt(SubmitDisposition(client, disposition), HttpStatusCode.OK)).Status);
            Assert.Equal(TaskStates.HumanReview, Find(host).State);
            return;
        }

        _clock.Advance(TimeSpan.FromSeconds(30));
        owner = security.ConfirmStepUp(owner, StepUpActions.OperatorApprovalDecide, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        security.DecideOperatorApproval(approval.Id, true, new DecideOperatorApprovalRequest(null), owner);

        if (outcome == "pickup")
        {
            // Hold the real claim gate until the new run generation has been
            // granted authority, while the Ready lane is still unchanged.
            await LeaseEndpoints.ClaimGate.WaitAsync();
            Task<HttpResponseMessage> submitting;
            try
            {
                submitting = SubmitDisposition(client, disposition, approval.Id);
                using var raceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (security.ListOperatorApprovals().Single().UsedAt is null && !submitting.IsCompleted)
                    await Task.Delay(TimeSpan.FromMilliseconds(20), raceTimeout.Token);
                Assert.False(submitting.IsCompleted);
                Assert.NotNull(security.ListOperatorApprovals().Single().UsedAt);
                var authority = host.Services.GetRequiredService<AttemptAuthorityService>();
                var claim = authority.AcquireRun(key, "fixture-repo", null, "fixture-runner", "fixture-host",
                    60, "pickup-claim", briefVersion: disposition.Candidate.BriefVersion);
                Assert.True(claim.Accepted);
                Assert.Equal(TaskStates.Ready, scanner.FindJob(key, Store)!.State);
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }
            var stale = await Receipt(submitting, HttpStatusCode.PreconditionFailed);
            Assert.Null(stale.Effect);
            Assert.Null(scanner.FindJob(key, Store)!.CompletionClaim);
            return;
        }

        var altered = disposition with { Command = disposition.Command with { Reason = "Accept for a different reason." } };
        using var refused = await SubmitDisposition(client, altered, approval.Id);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var completed = await Receipt(SubmitDisposition(client, disposition, approval.Id), HttpStatusCode.OK);
        Assert.Equal("applied", completed.Status);
        Assert.Equal(owner.User.Id, completed.ApprovedBy);
        Assert.Equal(disposition.Command.Acceptance, completed.Intent.Acceptance);
        Assert.Equal(pending.Id, completed.Id);
        Assert.Equal(completed.Id, Find(host).CompletionClaim?.OperationId);
        Assert.Null(Find(host).PendingIntent);
        var duplicate = disposition with { Command = disposition.Command with { IdempotencyKey = "second-command" } };
        Assert.Null((await Receipt(SubmitDisposition(client, duplicate), HttpStatusCode.PreconditionFailed)).Effect);
        Assert.Single(Events(host), item => item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("operationId") == completed.Id);

        var correction = new AcceptanceCorrection("The missing measurement matters to the next release.",
            "Measure cold-host recovery before deploying.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var recorded = await ownerClient.PostAsJsonAsync(receiptUrl + "/corrective-follow-up", correction);
            Assert.True(recorded.IsSuccessStatusCode, await recorded.Content.ReadAsStringAsync());
        }
        var corrective = Assert.Single(Events(host), item => item.Kind == TimelineEventKinds.AcceptanceCorrectionRecorded);
        Assert.Equal(completed.Id, corrective.Details!["originalReceiptId"]);
        Assert.Equal(correction.FollowUp, corrective.Details["followUp"]);
        Assert.Equal(completed.Id, Find(host).CompletionClaim?.OperationId);
        Assert.Equal("applied", (await ownerClient.GetFromJsonAsync<DecisionDeskReceipt>(receiptUrl, Json))!.Status);
    }

    private async Task<AcceptanceDisposition> ReadDisposition(WebApplicationFactory<Program> host, HttpClient client, string key)
    {
        var card = host.Services.GetRequiredService<TaskScannerService>().FindJob(key, Store)!;
        var project = host.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Store)!;
        var readiness = host.Services.GetRequiredService<AcceptanceReadinessService>();
        var candidate = readiness.EvaluateCandidate(host.Services.GetRequiredService<TaskScannerService>(), card, default);
        var opportunity = candidate with { OpportunityId = $"fixture.{candidate.EvidenceFingerprint}" };
        host.Services.GetRequiredService<OperatorDecisionLog>().Append([
            new OperatorDecisionFact(OperatorDecisionTypes.AcceptanceCandidateChanged, opportunity.OpportunityId!,
                project.Id, candidate.TaskKey, candidate.Reason, candidate.ObservedAtUtc, [])
            { AcceptanceCandidate = opportunity },
        ]);
        using var response = await client.PostAsJsonAsync("/api/operator/attention/acceptance-disposition",
            new AcceptanceDispositionRequest(Project, key, opportunity.OpportunityId!, Reason,
                "The cold-host restore time is unknown.", "Record the missing measurement before rollout."));
        response.EnsureSuccessStatusCode();
        var wire = new System.Text.Json.JsonSerializerOptions(Json);
        wire.Converters.Add(new JsonStringEnumConverter());
        return (await response.Content.ReadFromJsonAsync<AcceptanceDisposition>(wire))!;
    }

    private static async Task<HttpResponseMessage> SubmitDisposition(HttpClient client, AcceptanceDisposition disposition,
        string? approval = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, disposition.Route)
        {
            Content = JsonContent.Create(disposition.Command),
        };
        request.Headers.TryAddWithoutValidation("If-Match", disposition.CardRevision);
        if (approval is not null) request.Headers.Add(OperatorApprovalHeaders.Approval, approval);
        return await client.SendAsync(request);
    }
}
