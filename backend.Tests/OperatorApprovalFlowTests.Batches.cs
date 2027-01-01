using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorApprovalFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_confirmation_retry_depends_on_whether_the_decision_was_saved(bool failAudit)
    {
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed));
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (agentId, _, _) = StartSession(factory, installationScope: true);
        var login = store.Login("first.owner", Password, "batch audit failure", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        var start = store.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "batch console", agentId, ["cards.archive-override"]), "127.0.0.1", "test");
        human = store.ConfirmStepUp(human, StepUpActions.OperatorSignInConfirm, CurrentCode());
        store.ConfirmOperatorSignIn(new(start.UserCode, agentId, ["cards.archive-override"], 8), human, "127.0.0.1");
        var principal = store.AuthenticateOperatorSession(store.PollOperatorSignIn(start.PollHandle).Token)!;
        var item = new OperatorBatchItemRequest("alpha-done", TaskStates.Archive, "Duplicate without delivery", "alpha");
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<OperatorBatchService>();
        var batch = service.Submit(principal, new("cards.archive-override", [item], "owner-chat"));
        Assert.Null(Assert.Single(batch.Items).Refusal);
        human = store.ConfirmStepUp(human, StepUpActions.OperatorBatchDecide, CurrentCode());
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var auditPath = store.ControlPlaneAudit.FilePath;
        var backupPath = auditPath + ".backup";
        var statePath = Path.Combine(store.SecurityFolder, "access-state.json");
        var before = File.ReadAllText(statePath);
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;
        // Fail the state write before replacement, or block the audit after replacement.
        if (failAudit)
        {
            File.Move(auditPath, backupPath);
            Directory.CreateDirectory(auditPath);
        }
        else store.StateWriteFailureForTests = () => new IOException("state write blocked by the test");
        Task<OperatorBatch> Confirm() => service.DecideAsync(batch.Id, new([0]), human, context, CancellationToken.None);
        try
        {
            var failure = await Record.ExceptionAsync(Confirm);
            Assert.True(failure is IOException or UnauthorizedAccessException, $"Expected a write failure, got {failure}");
            var visible = Assert.Single(store.ListOperatorBatches());
            var facts = new OperatorApprovalFactSource(store).Collect(_clock.GetUtcNow().UtcDateTime);
            if (failAudit)
            {
                Assert.NotEqual(before, File.ReadAllText(statePath));
                Assert.Equal("confirmed", visible.State);
                Assert.Equal(human.User.Id, visible.ApprovedBy);
                var itemResult = Assert.Single(visible.Items);
                Assert.Equal("skipped", itemResult.State);
                Assert.Contains("Confirmation interrupted", itemResult.ResultReason);
                Assert.Empty(facts);
            }
            else
            {
                Assert.Equal(before, File.ReadAllText(statePath));
                Assert.Equal("pending", visible.State);
                Assert.Null(visible.ApprovedBy);
                Assert.Single(facts);
            }
            Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-done"));
        }
        finally
        {
            store.StateWriteFailureForTests = null;
            if (failAudit)
            {
                Directory.Delete(auditPath);
                File.Move(backupPath, auditPath);
            }
        }
        IEnumerable<ControlPlaneAuditEntry> ConfirmAudits() => store.ControlPlaneAudit.Read(auditStart, 1000)
            .Where(entry => entry.Operation == "operator-batch.confirm");
        Assert.Empty(ConfirmAudits());
        if (failAudit)
        {
            var replay = await Assert.ThrowsAsync<SecurityOperationException>(Confirm);
            Assert.Equal("batch-already-settled", replay.Code);
            Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-done"));
            Assert.Empty(ConfirmAudits());
        }
        else
        {
            var retried = await Confirm();
            Assert.Equal("confirmed", retried.State);
            Assert.Equal("executed", Assert.Single(retried.Items).State);
            Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-done"));
            Assert.Single(ConfirmAudits());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Batch_item_preserves_move_result_when_audit_append_fails(bool executed)
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (agentId, _, _) = StartSession(factory, installationScope: true);
        var login = store.Login("first.owner", Password, "batch audit failure", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        var start = store.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "batch console", agentId, ["cards.archive-override"]), "127.0.0.1", "test");
        human = store.ConfirmStepUp(human, StepUpActions.OperatorSignInConfirm, CurrentCode());
        store.ConfirmOperatorSignIn(new(start.UserCode, agentId, ["cards.archive-override"], 8), human, "127.0.0.1");
        var principal = store.AuthenticateOperatorSession(store.PollOperatorSignIn(start.PollHandle).Token)!;
        var item = new OperatorBatchItemRequest("alpha-done", TaskStates.Archive, "Duplicate without delivery", "alpha");
        var batch = store.SubmitOperatorBatch(principal, new("cards.archive-override", [item], "owner-chat"),
            [new(0, item, "Completed card", "revision", null, null)]);
        human = store.ConfirmStepUp(human, StepUpActions.OperatorBatchDecide, CurrentCode());
        store.DecideOperatorBatch(batch.Id, new([0]), human);

        // A directory at the audit path forces an append failure on every platform.
        var auditPath = store.ControlPlaneAudit.FilePath;
        var backupPath = auditPath + ".backup";
        File.Move(auditPath, backupPath);
        Directory.CreateDirectory(auditPath);
        const string reason = "The guarded move returned its result.";
        try
        {
            var recorded = store.RecordBatchItem(batch.Id, 0, executed, reason);
            Assert.Equal(executed ? "executed" : "skipped", Assert.Single(recorded.Items).State);
            var finished = store.FinishOperatorBatch(batch.Id);
            Assert.Equal(executed ? "executed" : "skipped", Assert.Single(finished.Items).State);
            Assert.Equal(reason, Assert.Single(finished.Items).ResultReason);
            Assert.Equal(finished, Assert.Single(store.ListOperatorBatches()));
        }
        finally
        {
            Directory.Delete(auditPath);
            File.Move(backupPath, auditPath);
        }
    }

    [Fact]
    public async Task Batch_confirmation_runs_once_and_skips_deselected_changed_and_nonqualifying_items()
    {
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed), ("alpha-skip", TaskStates.Completed), ("alpha-stale", TaskStates.Completed));
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (agentId, _, unboundToken) = StartSession(factory, installationScope: true);
        // AGT-4747: a session needs no elevated class to submit; the batch still needs 1 to 25 items.
        using (var unbound = BearerClient(factory, unboundToken))
        using (var empty = await unbound.PostAsJsonAsync(OperatorBatchEndpoints.SessionPath,
                   new SubmitOperatorBatchRequest("cards.archive-override", [], "owner-chat")))
            Assert.Equal((HttpStatusCode.BadRequest, "batch-size-invalid"), (empty.StatusCode, await Error(empty)));
        var login = store.Login("first.owner", Password, "batch confirmation", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        var start = store.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "batch console", agentId, ["cards.archive-override", "cards.accept-override"]), "127.0.0.1", "test");
        human = store.ConfirmStepUp(human, StepUpActions.OperatorSignInConfirm, CurrentCode());
        store.ConfirmOperatorSignIn(new(start.UserCode, agentId, ["cards.archive-override", "cards.accept-override"], 8), human, "127.0.0.1");
        var issued = store.PollOperatorSignIn(start.PollHandle);
        // AGT-4747: a batch waits at the level of its class's operation. The Owner raises the
        // archive override to second-factor here, so deciding the batch needs a step-up.
        human = store.ConfirmStepUp(human, StepUpActions.ConfirmationLevelChange, CurrentCode());
        store.SetOperatorConfirmationLevel(OperatorOperationIds.CardArchiveOverride,
            new SetOperatorConfirmationLevelRequest(OperatorConfirmationLevels.SecondFactor, null), human);
        using var agent = BearerClient(factory, issued.Token!);
        using var owner = await OwnerClientAsync(factory);
        async Task<HttpResponseMessage> SendBatch(string classId, params OperatorBatchItemRequest[] items)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, OperatorBatchEndpoints.SessionPath)
                { Content = JsonContent.Create(new SubmitOperatorBatchRequest(classId, items, "owner-chat")) };
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(key, issued.Token!, "POST",
                new Uri(agent.BaseAddress!, OperatorBatchEndpoints.SessionPath).GetLeftPart(UriPartial.Path), _clock.GetUtcNow()));
            return await agent.SendAsync(request);
        }
        Task<JsonElement> Submit(string classId, params OperatorBatchItemRequest[] items) => ReadOk(SendBatch(classId, items));
        OperatorBatchItemRequest Archive(string card) => new(card, TaskStates.Archive, "Duplicate without delivery", "alpha");
        using (var oversized = await SendBatch("cards.archive-override", Enumerable.Repeat(Archive("alpha-done"), 26).ToArray()))
            Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        var batch = await Submit("cards.archive-override", Archive("alpha-done"), Archive("alpha-skip"), Archive("alpha-stale"), Archive("missing"));
        var id = batch.GetProperty("id").GetString()!;
        Assert.NotEqual(JsonValueKind.Null, batch.GetProperty("items")[3].GetProperty("refusal").ValueKind);
        Assert.Single(new OperatorApprovalFactSource(store).Collect(_clock.GetUtcNow().UtcDateTime));
        await AssertRefused(owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{id}/decide", new { selected = new[] { 0 } }), "step-up-required");
        await ReadOk(owner.PutAsJsonAsync("/api/tasks/alpha-stale/title?project=alpha", new { title = "Changed by Owner" }));
        using (var invalid = await owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{id}/decide", new { selected = new[] { 3 } }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        await StepUpAsync(factory, owner);
        var result = await ReadOk(owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{id}/decide", new { selected = new[] { 0, 2 } }));
        Assert.Equal("confirmed", result.GetProperty("state").GetString());
        var resultPath = OperatorBatchEndpoints.SessionPath + "/" + id;
        using (var read = new HttpRequestMessage(HttpMethod.Get, resultPath))
        {
            read.Headers.Add("DPoP", OperatorDpopTests.Proof(key, issued.Token!, "GET",
                new Uri(agent.BaseAddress!, resultPath).GetLeftPart(UriPartial.Path), _clock.GetUtcNow()));
            Assert.Equal("confirmed", (await ReadOk(agent.SendAsync(read))).GetProperty("state").GetString());
        }
        using (var otherSession = BearerClient(factory, unboundToken))
        using (var hidden = await otherSession.GetAsync(resultPath))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal("executed", result.GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Contains("Deselected", result.GetProperty("items")[1].GetProperty("resultReason").GetString());
        Assert.Contains("changed since submission", result.GetProperty("items")[2].GetProperty("resultReason").GetString());
        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-done"));
        Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-skip"));
        Assert.Empty(new OperatorApprovalFactSource(store).Collect(_clock.GetUtcNow().UtcDateTime));
        using var replay = await owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{id}/decide", new { selected = new[] { 0 } });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-done", ProjectPath("alpha"))!;
        var entry = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath), evt => evt.Kind == "archive_override");
        Assert.Equal(id, entry.Details!["batchId"]);
        Assert.Equal("human:" + human.User.Id, entry.Details["approvedBy"]);
        Assert.StartsWith("operator-agent:", entry.Actor);
        var actionAudit = Assert.Single(store.ControlPlaneAudit.ReadNewest(audit => audit.Operation == OperatorOperationIds.CardArchiveOverride
            && audit.Outcome == "executed", 20));
        Assert.Equal(id, actionAudit.Details!.Value.GetProperty("batchId").GetString());
        Assert.Equal("cards.archive-override", actionAudit.Details.Value.GetProperty("elevationClass").GetString());
        var rejected = await Submit("cards.archive-override", Archive("alpha-skip"));
        var rejectedId = rejected.GetProperty("id").GetString()!;
        await StepUpAsync(factory, owner);
        await ReadOk(owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{rejectedId}/decide", new { selected = new[] { 0 }, approve = false }));
        Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-skip"));
        var expired = await Submit("cards.archive-override", Archive("alpha-skip"));
        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("expired", store.ListOperatorBatches().Single(item => item.Id == expired.GetProperty("id").GetString()).State);
        Assert.Empty(new OperatorApprovalFactSource(store).Collect(_clock.GetUtcNow().UtcDateTime));
        using var late = await owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{expired.GetProperty("id").GetString()}/decide", new { selected = new[] { 0 } });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var nonqualifying = await Submit("cards.accept-override", new OperatorBatchItemRequest("alpha-card", TaskStates.Completed, "Accept with reservation", "alpha", "Naming concern"));
        Assert.NotEqual(JsonValueKind.Null, nonqualifying.GetProperty("items")[0].GetProperty("refusal").ValueKind);
    }
    /// <summary>
    /// AGT-4747: an operator API token submits an override batch without a
    /// terminal session or elevated class; at the default level click the
    /// Owner confirms it with a click, and the card timeline names the token.
    /// </summary>
    [Fact]
    public async Task An_operator_token_submits_a_batch_the_owner_confirms_with_a_click()
    {
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed));
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var (_, secret) = store.CreateApiToken(new CreateApiTokenRequest("ops token", StudioRoles.Operator, ["alpha"]), ownerId);
        var actor = store.AuthenticateServiceAccount(secret, recordOperatorUse: false)!.ActorId;
        using var agent = BearerClient(factory, secret);
        using var owner = await OwnerClientAsync(factory);

        var batch = await ReadOk(agent.PostAsJsonAsync(OperatorBatchEndpoints.SessionPath, new SubmitOperatorBatchRequest("cards.archive-override",
            [new OperatorBatchItemRequest("alpha-done", TaskStates.Archive, "Duplicate without delivery", "alpha")], "owner-chat")));
        var id = batch.GetProperty("id").GetString()!;
        Assert.Equal((OperatorConfirmationLevels.Click, actor),
            (batch.GetProperty("level").GetString(), batch.GetProperty("actor").GetString()));
        Assert.Equal(JsonValueKind.Null, batch.GetProperty("items")[0].GetProperty("refusal").ValueKind);

        // A click: no step-up.
        var result = await ReadOk(owner.PostAsJsonAsync($"/api/auth/iam/operator-batches/{id}/decide", new { selected = new[] { 0 } }));
        Assert.Equal(("confirmed", "executed"),
            (result.GetProperty("state").GetString(), result.GetProperty("items")[0].GetProperty("state").GetString()));
        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-done"));
        Assert.Equal("confirmed", (await ReadOk(agent.GetAsync(OperatorBatchEndpoints.SessionPath + "/" + id))).GetProperty("state").GetString());
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-done", ProjectPath("alpha"))!;
        var entry = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath), evt => evt.Kind == "archive_override");
        Assert.Equal((actor, id), (entry.Actor, entry.Details!["batchId"]));
    }

    /// <summary>
    /// AGT-4743: the 06.12.2026 batch showed every item as unselectable with a
    /// generic text and "Source: Not stated". Each item now names its real
    /// reason with the fix, the batch keeps the source text the agent sent,
    /// and a card that needs no Owner points to the routine archive.
    /// </summary>
    [Fact]
    public void Batch_items_name_the_real_refusal_and_the_batch_keeps_the_stated_source_text()
    {
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed));
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var unbound = store.CreateOperatorAgent(new CreateOperatorAgentRequest("ops console", null, []), ownerId);
        var bound = store.CreateOperatorAgent(new CreateOperatorAgentRequest("ops bound", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject("alpha"))]), ownerId);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<OperatorBatchService>();
        const string source = "Owner chat 06.12.2026: archive the never-run backlog cards";
        OperatorBatch Submit(string agentId, params string[] cards)
        {
            var principal = ElevatedPrincipal(store, agentId);
            return service.Submit(principal, new("cards.archive-override",
                cards.Select(card => new OperatorBatchItemRequest(card, TaskStates.Archive, "Stale card without delivery", "alpha")).ToList(), source));
        }

        var refused = Submit(unbound.Id, "alpha-card", "missing-card");
        Assert.Equal((OperatorInstructionSources.Unstated, source), (refused.InstructionSource, refused.InstructionSourceText));
        Assert.Equal("The operator agent ops console has no role binding for project alpha. Add one in Settings > Access > Role bindings.",
            refused.Items[0].Refusal);
        Assert.Equal("Card missing-card was not found in project alpha.", refused.Items[1].Refusal);

        var routine = Submit(bound.Id, "alpha-card", "alpha-done");
        Assert.StartsWith("alpha-card has no unintegrated delivery, so it needs no Owner confirmation.", routine.Items[0].Refusal);
        Assert.Contains("studio-op archive alpha-card --reason", routine.Items[0].Refusal);
        Assert.Null(routine.Items[1].Refusal);
    }

    /// <summary>
    /// AGT-4743: the status read answered 500 on 06.12.2026. The read
    /// recorded the session use by rewriting the whole access state; a failed
    /// bookkeeping write must not fail the read of the batch.
    /// </summary>
    [Fact]
    public async Task Batch_status_read_answers_when_the_session_use_cannot_be_saved()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (agentId, _, _) = StartSession(factory, installationScope: true);
        var login = store.Login("first.owner", Password, "batch read", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        var start = store.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "batch console", agentId, ["cards.archive-override"]), "127.0.0.1", "test");
        human = store.ConfirmStepUp(human, StepUpActions.OperatorSignInConfirm, CurrentCode());
        store.ConfirmOperatorSignIn(new(start.UserCode, agentId, ["cards.archive-override"], 8), human, "127.0.0.1");
        var issued = store.PollOperatorSignIn(start.PollHandle);
        using var agent = BearerClient(factory, issued.Token!);
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path)
            {
                Content = body is null ? null : body as HttpContent ?? JsonContent.Create(body),
            };
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(key, issued.Token!, method.Method,
                new Uri(agent.BaseAddress!, path).GetLeftPart(UriPartial.Path), _clock.GetUtcNow()));
            return await agent.SendAsync(request);
        }
        var batch = await ReadOk(Send(HttpMethod.Post, OperatorBatchEndpoints.SessionPath, new SubmitOperatorBatchRequest(
            "cards.archive-override", [new("alpha-card", TaskStates.Archive, "Stale card without delivery", "alpha")], "owner-chat")));
        var path = OperatorBatchEndpoints.SessionPath + "/" + batch.GetProperty("id").GetString();
        // Every state write fails while the read runs.
        store.StateWriteFailureForTests = () => new IOException("state write blocked by the test");
        try
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            var read = await ReadOk(Send(HttpMethod.Get, path));
            Assert.Equal("pending", read.GetProperty("state").GetString());
        }
        finally { store.StateWriteFailureForTests = null; }
        using var empty = await Send(HttpMethod.Post, OperatorBatchEndpoints.SessionPath,
            new StringContent("null", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    /// <summary>An operator session confirmed with the archive override class, for direct service calls.</summary>
    private ServiceAccountPrincipal ElevatedPrincipal(AccessSecurityStore store, string agentId)
    {
        var login = store.Login("first.owner", Password, "batch elevation", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        var start = store.StartOperatorSignIn(new(new("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!),
            OperatorDevicePublicKey.Base64Url(point.Y!)), "batch console", agentId, ["cards.archive-override"]), "127.0.0.1", "test");
        human = store.ConfirmStepUp(human, StepUpActions.OperatorSignInConfirm, CurrentCode());
        store.ConfirmOperatorSignIn(new(start.UserCode, agentId, ["cards.archive-override"], 8), human, "127.0.0.1");
        return store.AuthenticateOperatorSession(store.PollOperatorSignIn(start.PollHandle).Token)!;
    }
}
