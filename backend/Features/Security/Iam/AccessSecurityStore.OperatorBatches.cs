using AgentStudio.Shared;

namespace AgentStudio.Security;

public sealed partial class AccessSecurityStore
{
    private readonly HashSet<string> _executingBatches = [];
    public IReadOnlyList<OperatorBatch> ListOperatorBatches()
    {
        lock (_gate)
        {
            var state = StateLocked();
            return state.OperatorBatches.Select(batch => batch.State == "executing" && !_executingBatches.Contains(batch.Id)
                ? batch with { State = "confirmed", Items = InterruptedBatchItems(batch) } : batch.State == "pending" && batch.ExpiresAt <= Now
                ? batch with { State = "expired", Items = batch.Items.Select(item => item with
                    { State = "skipped", ResultReason = "Batch lapsed after 30 minutes." }).ToList() }
                : batch.State == "pending" && !BatchSessionLive(state, batch)
                    ? batch with { State = "cancelled", Items = batch.Items.Select(item => item with
                        { State = "skipped", ResultReason = "The session or token ended." }).ToList() } : batch).ToList();
        }
    }

    /// <summary>
    /// True while the batch's principal may still act: a live operator
    /// session, or a live operator API token whose creator is active
    /// (AGT-4747). The elevated class a session armed is no longer required:
    /// the Owner's confirmation level of the class's operation decides what
    /// the batch asks. An armed class still limits its hourly items.
    /// </summary>
    private bool BatchSessionLive(SecurityState state, OperatorBatch batch)
    {
        if (OperatorKillRequested) return false;
        var account = state.ServiceAccounts.FirstOrDefault(agent => agent.Id == batch.PrincipalId && agent.DisabledAt is null);
        if (account is null) return false;
        if (account.Origin == ServiceAccountOrigins.ApiToken)
            return account.Tokens.Any(token => token.Id == batch.SessionId && token.RevokedAt is null && token.ExpiresAt > Now)
                   && state.Users.Any(user => user.Id == account.CreatedBy && !user.Disabled);
        return IsOperatorAgent(account)
               && account.Sessions?.Any(session => session.Id == batch.SessionId && !SessionEnded(state, session, Now)) == true;
    }

    public void RequireBatchSession(string agentId, string sessionId, string classId)
    {
        lock (_gate)
        {
            if (ElevatedActionClasses.Find(classId)?.Mode != ElevatedActionClasses.Batch)
                throw new SecurityOperationException(400, "batch-class-invalid", "Choose an override batch class.");
            if (!BatchSessionLive(StateLocked(), new("", agentId, sessionId, "", "", classId, "", Now, Now, [])))
                throw new SecurityOperationException(403, "operator-principal-ended", "This operator session or token is no longer live.");
        }
    }

    /// <summary>The level a batch of this class is confirmed at: the level of the class's operation (AGT-4747).</summary>
    public string BatchConfirmationLevel(string classId)
    {
        lock (_gate) return BatchLevelLocked(StateLocked(), classId);
    }

    private static string BatchLevelLocked(SecurityState state, string classId)
        => ElevatedActionClasses.Find(classId)?.Operations is [{ } operation, ..]
            ? ConfirmationLevelLocked(state, operation) : OperatorConfirmationLevels.SecondFactor;

    public OperatorBatch SubmitOperatorBatch(ServiceAccountPrincipal principal, SubmitOperatorBatchRequest request,
        IReadOnlyList<OperatorBatchItem> items)
    {
        lock (_gate)
        {
            RequireBatchSession(principal.AccountId, principal.TokenId, request.Class);
            var next = Copy(StateLocked());
            if (ListOperatorBatches().Count(pendingBatch => pendingBatch.SessionId == principal.TokenId && pendingBatch.State == "pending") >= MaxOpenApprovalsPerSession)
                throw new SecurityOperationException(429, "approval-queue-full", "Decide the open batches first.");
            next.OperatorBatches.RemoveAll(batch => batch.SubmittedAt < Now.AddDays(-30));
            var actor = BatchActor(principal);
            var batch = new OperatorBatch("opb_" + Guid.NewGuid().ToString("N"), principal.AccountId, principal.TokenId,
                actor.OwnerId, principal.ActorId, request.Class, OperatorInstructionSources.Normalize(request.InstructionSource),
                Now, Now.AddMinutes(30), items)
                {
                    PrincipalName = principal.AccountName, InstructionSourceText = OperatorBatchService.SourceText(request.InstructionSource),
                    Level = BatchLevelLocked(next, request.Class),
                };
            next.OperatorBatches.Add(batch);
            SaveLocked(next);
            using var scope = OperatorActorScope.Enter(actor);
            AppendIamAudit(batch.Actor, "operator-batch.submit", "operator-batch", batch.Id, batch);
            return batch;
        }
    }

    public OperatorBatch DecideOperatorBatch(string id, DecideOperatorBatchRequest request, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireSignInOwnerLocked(next, owner);
            var batch = ListOperatorBatches().FirstOrDefault(candidate => candidate.Id == id)
                ?? throw new SecurityOperationException(404, "batch-not-found", "Batch not found.");
            if (batch.State != "pending")
                throw new SecurityOperationException(409, "batch-already-settled", "This batch has ended or was already decided.");
            if (request.Selected is null || request.Selected.Distinct().Count() != request.Selected.Count
                || request.Selected.Any(index => !batch.Items.Any(item => item.Index == index && item.Refusal is null)))
                throw new SecurityOperationException(400, "batch-selection-invalid", "Only qualifying items can be selected.");
            // AGT-4747: a batch waits at the level of its class's operation, or the stricter level it was submitted at.
            var level = OperatorConfirmationLevels.Stricter(batch.Level, BatchLevelLocked(next, batch.Class));
            if (level == OperatorConfirmationLevels.SecondFactor)
                ConsumeStepUpLocked(next, owner, StepUpActions.OperatorBatchDecide, "Verify a second factor before deciding a batch.");
            var decided = batch with { State = request.Approve ? "executing" : "rejected", ApprovedBy = owner.User.Id, DecidedAt = Now,
                Items = batch.Items.Select(item => item with
                {
                    State = request.Approve && item.Refusal is null && request.Selected.Contains(item.Index) ? "waiting" : "skipped",
                    ResultReason = item.Refusal ?? (!request.Approve ? "Batch rejected." : !request.Selected.Contains(item.Index)
                        ? "Deselected by the Owner." : "Waiting for Studio execution."),
                }).ToList() };
            next.OperatorBatches[next.OperatorBatches.FindIndex(candidate => candidate.Id == id)] = decided;
            SaveLocked(next);
            AppendIamAudit(owner.User.Id, request.Approve ? "operator-batch.confirm" : "operator-batch.reject", "operator-batch", id,
                new { request.Selected, decided.ApprovedBy, level });
            // A saved decision without a successful audit has no live executor.
            if (request.Approve) _executingBatches.Add(id);
            return decided;
        }
    }

    public string? ConsumeBatchItem(OperatorBatch batch, string? project)
    {
        lock (_gate)
        {
            if (!BatchSessionLive(StateLocked(), batch)) return "The operator session or token ended.";
            var next = Copy(StateLocked());
            var agent = next.ServiceAccounts.First(account => account.Id == batch.PrincipalId);
            var session = agent.Sessions?.FirstOrDefault(candidate => candidate.Id == batch.SessionId);
            // Only a class a session armed carries an hourly item limit (ES); a token or an unarmed session has none.
            if (session?.Elevation is not { } elevation
                || elevation.Classes.FirstOrDefault(item => item.Id == batch.Class) is not { } entry) return null;
            var now = Now;
            var uses = entry.Uses.Where(use => use.At > now.AddHours(-1) && use.At <= now).ToList();
            if (uses.Count >= ElevatedActionClasses.Find(batch.Class)!.RatePerHour)
            {
                var refusals = elevation.RateRefusals.Where(at => at > now.AddMinutes(-10) && at <= now).Append(now).ToList();
                var ended = refusals.Count >= 3;
                var refused = ended ? EndElevationForRate(next, agent.Id, session, entry.Id, now)
                    : session with { Elevation = elevation with { RateRefusals = refusals } };
                next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
                    { Sessions = agent.Sessions!.Select(item => item.Id == session.Id ? refused : item).ToList() };
                SaveLocked(next);
                if (ended) FlushOperatorElevationAuditsLocked(next);
                return ended ? "Elevation ended after three hourly-rate refusals in ten minutes." : "The batch class reached its hourly item limit.";
            }
            var used = entry with { Uses = [.. uses, new(now, project)] };
            var updated = session with { Elevation = elevation with { Classes = elevation.Classes.Select(item => item.Id == entry.Id ? used : item).ToList() } };
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
                { Sessions = agent.Sessions!.Select(item => item.Id == session.Id ? updated : item).ToList() };
            SaveLocked(next);
            return null;
        }
    }

    /// <summary>The actor scope of a batch's principal: its operator session, or its operator API token (AGT-4747).</summary>
    private static OperatorActor BatchActor(ServiceAccountPrincipal principal)
        => principal.Operator ?? OperatorActor.ForApiToken(principal.AccountId, principal.TokenId, principal.CreatedBy ?? string.Empty);

    /// <summary>The actor scope a batch's items execute in, from the batch record.</summary>
    public OperatorActor BatchExecutionActor(OperatorBatch batch)
    {
        lock (_gate)
        {
            var origin = StateLocked().ServiceAccounts.FirstOrDefault(account => account.Id == batch.PrincipalId)?.Origin;
            return origin == ServiceAccountOrigins.ApiToken
                ? OperatorActor.ForApiToken(batch.PrincipalId, batch.SessionId, batch.OwnerId)
                : new OperatorActor(batch.PrincipalId, batch.SessionId, batch.OwnerId);
        }
    }

    private static IReadOnlyList<OperatorBatchItem> InterruptedBatchItems(OperatorBatch batch)
        => batch.Items.Select(item => item.State == "waiting" ? item with
            { State = "skipped", ResultReason = "Confirmation interrupted before an execution result was recorded; inspect the card timeline." } : item).ToList();

    public OperatorBatch FinishOperatorBatch(string id)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var index = next.OperatorBatches.FindIndex(candidate => candidate.Id == id);
            var finished = next.OperatorBatches[index] with { State = "confirmed", Items = InterruptedBatchItems(next.OperatorBatches[index]) };
            next.OperatorBatches[index] = finished;
            SaveLocked(next);
            _executingBatches.Remove(id);
            return finished;
        }
    }

    public OperatorBatch RecordBatchItem(string id, int index, bool executed, string reason)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var position = next.OperatorBatches.FindIndex(candidate => candidate.Id == id);
            var batch = next.OperatorBatches[position];
            var updated = batch with { Items = batch.Items.Select(item => item.Index == index
                ? item with { State = executed ? "executed" : "skipped", ResultReason = reason } : item).ToList() };
            next.OperatorBatches[position] = updated;
            SaveLocked(next);
            // The move outcome is durable before either audit append is attempted.
            try
            {
                using var scope = OperatorActorScope.Enter(BatchExecutionActor(batch) with { ApprovalId = batch.Id, ApprovedBy = batch.ApprovedBy, BatchId = batch.Id });
                AppendIamAudit(batch.Actor, "operator-batch.item", "operator-batch", id, new { index, executed, reason, batchId = id, approvedBy = batch.ApprovedBy, elevationClass = batch.Class, batch.InstructionSource });
                var recordedItem = updated.Items.First(candidate => candidate.Index == index);
                var device = next.ServiceAccounts.FirstOrDefault(agent => agent.Id == batch.PrincipalId)
                    ?.Sessions?.FirstOrDefault(session => session.Id == batch.SessionId)?.Device;
                ControlPlaneAudit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.OperatorAgent, batch.Actor,
                    ElevatedActionClasses.Find(batch.Class)!.Operations[0], executed ? "executed" : "skipped",
                    Target: $"card:{recordedItem.Request.Card}", Session: batch.SessionId,
                    Details: new { elevationClass = batch.Class, batchId = id, approvedBy = batch.ApprovedBy,
                        deviceThumbprint = device?.DeviceKeyThumbprint ?? device?.KeyThumbprint,
                        reason = recordedItem.Request.Reason, instructionSource = batch.InstructionSource, result = reason, index }, At: Now));
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Operator batch {BatchId} item {Index} audit failed; saved outcome {Outcome} is unchanged",
                    id, index, executed ? "executed" : "skipped");
            }
            return updated;
        }
    }
}
