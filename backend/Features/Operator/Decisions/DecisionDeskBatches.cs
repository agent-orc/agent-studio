using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Persistence;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed record DecisionBatchPreviewRequest(IReadOnlyList<string>? OccurrenceIds);
internal sealed record DecisionBatchSelection(string OccurrenceId, string Key, string Revision, string CardRevision, string Reason);
internal sealed record DecisionBatchSubmitRequest(IReadOnlyList<DecisionBatchSelection>? Members, string? InstructionSource = null);
internal sealed record DecisionBatchGroup(string Project, string Kind, string Action, string RefusalSubtype, string AuthorityPath);
internal sealed record DecisionBatchMember(string OccurrenceId, string Key, string Title, string Revision, string CardRevision,
    string? Reservation, string ProposedReason, IReadOnlyList<OperatorEvidenceLink> Evidence);
internal sealed record DecisionBatchPreview(string? Id, DecisionBatchGroup Group, IReadOnlyList<DecisionBatchMember> Members);
internal sealed record DecisionBatchRecord(DecisionBatchPreview Preview, string Actor, string? TokenId,
    IReadOnlyList<DecisionBatchSelection>? Selection = null, string? Digest = null, string? InstructionSource = null);
internal sealed record DecisionBatchOutcome(string OccurrenceId, string State, string? Reason = null,
    string? Cause = null, string? OperationId = null);
internal sealed record DecisionBatchResult(DecisionBatchPreview Preview, string State,
    IReadOnlyList<DecisionBatchOutcome> Outcomes, string? JobId = null, string? ApprovalLink = null, string? ApprovedBy = null);

internal static class DecisionDeskBatchEndpoints
{
    internal const string Path = "/api/operator/attention/batches";

    internal static void MapDecisionDeskBatchEndpoints(this WebApplication app)
    {
        app.MapPost(Path + "/preview", (DecisionBatchPreviewRequest request, HttpContext context,
            DecisionDeskBatches batches, CancellationToken ct) => batches.Preview(request, context, ct))
            .RequirePermission(IamPermissions.ProjectRead);
        app.MapPost(Path + "/{id}", (string id, DecisionBatchSubmitRequest request, HttpContext context,
            DecisionDeskBatches batches, CancellationToken ct) => batches.Submit(id, request, context, ct))
            .RequirePermission(IamPermissions.ProjectCardsWrite)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        app.MapGet(Path + "/{id}", (string id, HttpContext context, DecisionDeskBatches batches)
            => batches.Read(id, context)).RequirePermission(IamPermissions.ProjectRead);
    }
}

internal sealed class DecisionDeskBatchStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private readonly ConcurrentDictionary<string, byte> _submitting = new(StringComparer.Ordinal);
    internal bool IsApplying(string id) => _submitting.ContainsKey(id);
    internal void StartApplying(string id) => _submitting.TryAdd(id, 0);
    internal void FinishApplying(string id) => _submitting.TryRemove(id, out _);

    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal static bool ValidId(string id) => Guid.TryParseExact(id, "N", out _) && id == id.ToLowerInvariant();
    internal SemaphoreSlim Gate(string id) => _gates[Convert.ToInt32(id[..2], 16) % _gates.Length];
    internal DecisionBatchRecord? Read(string id) => ValidId(id) ? ReadFile<DecisionBatchRecord>(id) : null;
    internal void Save(DecisionBatchRecord record) => writer.WriteJson(PathFor(record.Preview.Id!), record);
    internal void Checkpoint(string id, BatchMoveJobItemResult receipt)
        => writer.WriteJson(PathFor(id + "." + receipt.Index), receipt);
    internal BatchMoveJobItemResult? Receipt(string id, int index) => ReadFile<BatchMoveJobItemResult>(id + "." + index);

    private T? ReadFile<T>(string name) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(PathFor(name)))
                ?? throw new IOException("The decision batch record is empty.");
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    private string PathFor(string name) => System.IO.Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), ".operator", "decision-batches", name + ".json");
}

internal sealed class DecisionDeskBatches(
    DecisionDeskBatchStore store, OperatorAttentionReadModel attention, TaskScannerService scanner,
    ProjectRegistry projects, DecisionBatchEligibility eligibility, BatchMoveJobCoordinator jobs,
    OperatorCoordinationStore coordination, AccessSecurityStore security, OperatorBatchService approvals,
    OperatorApprovalNotifier notifier, TimelineLog timeline, IHostApplicationLifetime lifetime)
{
    private const string Routine = "routine";
    private const string CardLease = "card-lease";
    private const string OwnerApproval = "owner-approval";
    private const string Individual = "individual";

    internal async Task<IResult> Preview(DecisionBatchPreviewRequest request, HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (request.OccurrenceIds is not { Count: > 0 and <= AcceptanceReadinessEndpoints.MaxItems } ids
            || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 512) || ids.Distinct().Count() != ids.Count)
            return Error(400, "invalid-occurrences", "Choose up to 500 distinct decision occurrences.");
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        var open = await attention.Read(context, ct);
        var members = new List<(DecisionBatchGroup Group, DecisionBatchMember Member)>();
        foreach (var item in open.Items.Where(item => selected.Contains(item.Id) && item.Type == OperatorDecisionTypes.HumanReviewReady))
        {
            ct.ThrowIfCancellationRequested();
            var project = ResolveProject(item.Project);
            if (project is null || item.CardKey is not { } key || !Allows(context, project.Id, IamPermissions.ProjectRead)
                || scanner.FindJob(key, project.StorageLocation) is not { } card || card.Fixture
                || !DecisionBatchEligibility.MatchesOccurrence(card, item.Id))
                continue;
            var evidence = eligibility.Inspect(card, ct);
            if (OperatorCoordinationStore.Revision(card.FolderPath) != evidence.CardRevision) continue;
            var path = Authority(context, project.Id, evidence.Action);
            var group = new DecisionBatchGroup(project.Id, item.Type, evidence.Action, evidence.RefusalSubtype, path);
            var links = item.Evidence.ToList();
            var task = $"/api/tasks/{Uri.EscapeDataString(card.Id)}";
            string TaskUrl(string suffix) => task + "/" + suffix + "?project=" + Uri.EscapeDataString(project.Id);
            links.Add(new("Timeline", TaskUrl("timeline")));
            links.Add(new("Reviews", TaskUrl("review-projection")));
            if (DecisionDeskDelivery.ReportLink(evidence.ReportRef, TaskUrl) is { } report) links.Add(report);
            members.Add((group, new DecisionBatchMember(item.Id, key, card.Title, evidence.Revision,
                evidence.CardRevision, evidence.Reservation, evidence.Reason, links.Distinct().ToArray())));
        }
        var previews = new List<DecisionBatchPreview>();
        foreach (var group in members.GroupBy(item => item.Group))
        {
            var id = group.Key.AuthorityPath == Individual ? null : Guid.NewGuid().ToString("N");
            var preview = new DecisionBatchPreview(id, group.Key, group.Select(pair => pair.Member).ToArray());
            if (id is not null)
                store.Save(new(preview, OperatorEndpoints.Actor(context), Principal(context)?.TokenId));
            previews.Add(preview);
        }
        return Results.Ok(previews);
    }

    internal async Task<IResult> Submit(string id, DecisionBatchSubmitRequest request, HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!DecisionDeskBatchStore.ValidId(id)) return Results.NotFound();
        var gate = store.Gate(id);
        await gate.WaitAsync(ct);
        try
        {
            var record = store.Read(id);
            if (record is null || record.Actor != OperatorEndpoints.Actor(context) || record.TokenId != Principal(context)?.TokenId
                || ResolveProject(record.Preview.Group.Project) is not { } project || !Allows(context, project.Id, IamPermissions.ProjectRead))
                return Results.NotFound();
            var group = record.Preview.Group;
            var resume = request.Members is null && (group.AuthorityPath is CardLease or OwnerApproval)
                && record.Selection is not null;
            var source = OperatorInstructionSources.Normalize(resume ? record.InstructionSource : request.InstructionSource);
            var selection = record.Selection ?? [];
            var digest = record.Digest;
            if (!resume)
            {
                if (ValidateSelection(record.Preview, request.Members, out selection) is { } refusal) return refusal;
                digest = ControlPlaneAuditLog.Sha256Hex(JsonSerializer.Serialize(new { selection, source }));
                if (record.Digest is not null && record.Digest != digest)
                    return Error(409, "selection-already-submitted", "This preview already has a submitted selection.");
            }
            if (record.Selection is not null)
            {
                var known = Result(record, project);
                if (known.State is not ("resumable" or "submitting")) return Results.Ok(known);
            }
            if (Authority(context, project.Id, group.Action) != group.AuthorityPath)
                return Error(403, "batch-authority-changed", "This account no longer has the authority shown in the preview.");

            store.StartApplying(id);
            if (record.Selection is null)
            {
                record = record with
                {
                    Selection = selection.Select(member => member with { Reason = OperatorCoordinationStore.Redact(member.Reason) }).ToArray(),
                    Digest = digest,
                    InstructionSource = source,
                };
                store.Save(record);
            }
            var bound = record.Selection!.Select(member => Bind(id, group, member)).ToArray();
            switch (group.AuthorityPath)
            {
                case Routine:
                    var owner = Principal(context) is null && context.Items[AccessSecurityMiddleware.HumanPrincipalItem]
                        is HumanPrincipal { User.Role: StudioRoles.Owner } ? record.Actor : null;
                    jobs.Enqueue(JobId(id), record.Selection!.Zip(bound, (member, binding) => new BatchMoveItem
                    {
                        JobId = member.Key, WatchPath = project.StorageLocation, TargetState = TaskStates.Completed,
                        Reason = member.Reason, OperationId = binding.OperationId, OwnerActor = owner,
                        CompareCompletion = card => eligibility.Compare(card, binding, group.Action, lifetime.ApplicationStopping),
                    }).ToArray(), [project.Id], BatchMoveEndpoints.Actor(context), receipt => store.Checkpoint(id, receipt));
                    break;
                case CardLease:
                    await ApplyPerCard(id, record, project, group.Action, bound, context, lifetime.ApplicationStopping);
                    break;
                case OwnerApproval:
                    try
                    {
                        var reservations = record.Preview.Members.ToDictionary(member => member.OccurrenceId, member => member.Reservation);
                        var batch = approvals.SubmitDesk(Principal(context)!, new(DecisionBatchEligibility.AcceptClass,
                            record.Selection!.Select(member => new OperatorBatchItemRequest(member.Key, TaskStates.Completed,
                                member.Reason, project.Id, reservations[member.OccurrenceId])).ToArray(), source), id, bound);
                        notifier.EnqueueBatch(batch);
                    }
                    catch (SecurityOperationException exception)
                    {
                        return AccessSecurityEndpoints.Execute(() => throw exception);
                    }
                    break;
            }
            store.FinishApplying(id);
            return Results.Ok(Result(record, project));
        }
        finally
        {
            store.FinishApplying(id);
            gate.Release();
        }
    }

    internal IResult Read(string id, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var record = store.Read(id);
        return record is not null && ResolveProject(record.Preview.Group.Project) is { } project
            && Allows(context, project.Id, IamPermissions.ProjectRead)
            ? Results.Ok(Result(record, project))
            : Results.NotFound();
    }

    private async Task ApplyPerCard(string id, DecisionBatchRecord record, ProjectRecord project, string action,
        IReadOnlyList<DecisionBatchBinding> bindings, HttpContext context, CancellationToken ct)
    {
        var originalHeader = context.Request.Headers.IfMatch;
        try
        {
            for (var index = 0; index < bindings.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var member = record.Selection![index];
                var binding = bindings[index];
                if (store.Receipt(id, index) is not null) continue;
                var applied = WasApplied(project, member.Key, binding.OperationId);
                string? cause = null;
                if (!applied)
                {
                    context.Request.Headers.IfMatch = member.CardRevision;
                    var result = await HumanReviewDecisionEndpoints.AcceptAsync(member.Key, project.StorageLocation,
                        member.Reason, context, ct, operationId: binding.OperationId, compareCompletion: card =>
                        {
                            if (coordination.Current(card.TaskKey)?.Holder != record.Actor)
                                return "The card attention lease is missing or expired.";
                            return eligibility.Compare(card, binding, action, ct);
                        });
                    var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 500;
                    applied = status == 200 || WasApplied(project, member.Key, binding.OperationId);
                    if (!applied) cause = OperatorBatchService.MoveRefusal(result, status);
                }
                store.Checkpoint(id, new()
                {
                    Index = index, JobId = member.Key, OperationId = binding.OperationId,
                    Reason = member.Reason, Status = applied ? "moved" : "skipped", Message = cause,
                });
            }
        }
        finally { context.Request.Headers.IfMatch = originalHeader; }
    }

    private DecisionBatchResult Result(DecisionBatchRecord record, ProjectRecord project)
    {
        var preview = record.Preview;
        if (record.Selection is null) return new(preview, "preview", []);
        var id = preview.Id!;
        var routine = preview.Group.AuthorityPath == Routine;
        var elevated = preview.Group.AuthorityPath == OwnerApproval;
        // Observe the handoff first so a request that overlaps enqueue or
        // approval persistence keeps polling instead of reporting interruption.
        var submitting = store.IsApplying(id);
        var jobId = routine ? JobId(id) : null;
        BatchMoveJobResponse? job = null;
        if (jobId is not null) jobs.TryGet(jobId, out job);
        var active = job?.Status is BatchMoveJobStates.Queued or BatchMoveJobStates.Running;
        var approval = elevated ? security.ListOperatorBatches().FirstOrDefault(batch => batch.Id == "opb_" + id) : null;
        var approvalPending = approval?.State is "pending" or "executing";
        var selected = record.Selection.Select((member, index) => (member, index)).ToDictionary(pair => pair.member.OccurrenceId);
        var outcomes = preview.Members.Select(member =>
        {
            if (!selected.TryGetValue(member.OccurrenceId, out var pair)) return new DecisionBatchOutcome(member.OccurrenceId, "deselected");
            var (sent, index) = pair;
            var operation = OperationId(id, sent.OccurrenceId);
            DecisionBatchOutcome Outcome(string state, string? cause = null) =>
                new(member.OccurrenceId, state, sent.Reason, cause, operation);

            if (approval?.Items.FirstOrDefault(item => item.Index == index) is { } approvalItem)
            {
                if (approvalItem.State == "executed") return Outcome("applied");
                if (approvalItem.State == "skipped") return WasApplied(project, sent.Key, operation)
                    ? Outcome("applied") : Outcome("skipped", approvalItem.ResultReason);
                return approvalItem.Refusal is { } refused ? Outcome("skipped", refused) : Outcome("waiting");
            }
            if (store.Receipt(id, index) is { } receipt)
                return receipt.Status == "moved" ? Outcome("applied") : Outcome("skipped", receipt.Message ?? receipt.Status);
            if (active || elevated || submitting) return Outcome("waiting");
            if (WasApplied(project, sent.Key, operation)) return Outcome("applied");
            return routine ? Outcome("skipped", job?.Message ?? "The queued job ended before this card was processed.")
                : Outcome("waiting", "Resume this selection to process this card.");
        }).ToArray();
        var state = active ? job!.Status : approvalPending ? approval!.State : approval?.State
            ?? (submitting ? "running" : elevated ? "submitting"
                : outcomes.Any(outcome => outcome.State == "waiting") ? "resumable" : "completed");
        return new(preview, state, outcomes, jobId, approval is null ? null : "#" + approval.Link, approval?.ApprovedBy);
    }

    private static IResult? ValidateSelection(DecisionBatchPreview preview, IReadOnlyList<DecisionBatchSelection>? submitted,
        out IReadOnlyList<DecisionBatchSelection> ordered)
    {
        ordered = [];
        var elevated = preview.Group.AuthorityPath == OwnerApproval;
        if (submitted is not { Count: > 0 } || submitted.Count > (elevated ? 25 : preview.Members.Count))
            return Error(400, "invalid-selection-size", elevated ? "Select up to 25 cards." : "Select cards from this preview.");
        var members = new Dictionary<string, DecisionBatchSelection>(StringComparer.Ordinal);
        var frozen = preview.Members.ToDictionary(member => member.OccurrenceId);
        foreach (var member in submitted)
        {
            if (member is null || member.OccurrenceId is null || !frozen.TryGetValue(member.OccurrenceId, out var expected)
                || member.Key != expected.Key || member.Revision != expected.Revision || member.CardRevision != expected.CardRevision
                || !members.TryAdd(member.OccurrenceId, member with { Reason = member.Reason?.Trim() ?? "" }))
                return Error(409, "invalid-preview-member", "A member key or revision differs from the frozen preview.");
        }
        if (members.Values.Any(member => string.IsNullOrWhiteSpace(member.Reason)
            || member.Reason.Length > (elevated ? 2000 : HumanReviewDecisionEndpoints.MaxNoteLength)))
            return Error(400, "reason-required", "Write a reason for every selected card.");
        if (elevated && (members.Values.Any(member => !CompletionContractPolicy.IsUsableReason(member.Reason))
            || members.Values.Select(member => member.Reason).Distinct().Count() != 1))
            return Error(400, "incompatible-reasons", "Select exceptions with the same written reason of at least eight characters.");
        ordered = preview.Members.Where(member => members.ContainsKey(member.OccurrenceId))
            .Select(member => members[member.OccurrenceId]).ToArray();
        return null;
    }

    private string Authority(HttpContext context, string project, string action)
    {
        if (!Allows(context, project, IamPermissions.ProjectCardsWrite) || ProjectAccessAuthorization.IsProductRoleIn(context, project))
            return Individual;
        var principal = Principal(context);
        if (action == DecisionDeskActionEndpoints.Override && principal is { Operator: not null, Origin: ServiceAccountOrigins.OperatorAgent })
        {
            try { security.RequireBatchSession(principal.AccountId, principal.TokenId, DecisionBatchEligibility.AcceptClass); }
            catch (SecurityOperationException) { return Individual; }
            return OwnerApproval;
        }
        if (action != DecisionDeskActionEndpoints.Accept || principal?.Operator is not null) return Individual;
        if (principal is { Origin: ServiceAccountOrigins.ApiToken }) return CardLease;
        return Routine;
    }

    private ProjectRecord? ResolveProject(string? handle) => handle is not null
        && (projects.FindByIdOrDisplayName(handle) ?? projects.FindByShortCode(handle) ?? projects.FindByStorageLocation(handle))
            is { Archived: false } project ? project : null;

    private bool Allows(HttpContext context, string project, string permission)
        => ProjectAccessAuthorization.AllowsTasks(context, [project], permission, projects);

    private bool WasApplied(ProjectRecord project, string key, string operation)
        => DecisionBatchEligibility.Applied(scanner.FindJob(key, project.StorageLocation), timeline, operation);

    private static DecisionBatchBinding Bind(string id, DecisionBatchGroup group, DecisionBatchSelection member)
        => new(member.OccurrenceId, member.CardRevision, member.Revision, group.RefusalSubtype, OperationId(id, member.OccurrenceId));

    private static string JobId(string id) => "batch-" + id;
    private static string OperationId(string id, string occurrence) => DecisionDeskReceiptStore.Id(id, occurrence);
    private static ServiceAccountPrincipal? Principal(HttpContext context)
        => context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
    private static IResult Error(int status, string error, string message) => Results.Json(new { error, message }, statusCode: status);
}
