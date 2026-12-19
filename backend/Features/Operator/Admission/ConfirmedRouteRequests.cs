using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed record ScopedRoutePreview(string Kind, string Target, string? PipelineType, string Cli,
    string? Model, string? Thinking, string Pin, string Host, int LifetimeMinutes = 60);

internal sealed record CardRouteSnapshot(string Lane, string? AttemptId, long Fence, long Epoch, string Revision,
    string? Cli, Dictionary<string, JsonElement> Tuple);

internal sealed record StepRouteSnapshot(string PipelineType, string Step, string Revision,
    PipelineStepSetting? Setting, ModelSelectionOverride? Selection);

internal sealed record ConfirmedRouteRequest(Guid Id, OperatorFamilyScope Scope, string Kind, string Target,
    ScopedRoute Route, HostModelAcceptanceDto Host, CardRouteSnapshot? Card, StepRouteSnapshot? Step,
    SelectionRoute? PreviousEffectiveRoute, string RequestedBy, DateTimeOffset ExpiresAt);

internal sealed record RouteConfirmation(string Digest, string Target, ScopedRoute Route, string? ReviewAttemptId);

internal sealed record RouteApproval(Guid RequestId, string Operation, string Owner, RouteConfirmation Confirmation,
    DateTimeOffset ExpiresAt, RouteWriteResult? Result = null, string? ApprovalId = null);

internal sealed record RouteWriteResult(string Status, ReviewRouteUsageReceipt? Usage = null);

internal sealed class ConfirmedRouteRequests(OperatorAdmissionJournal journal, ProjectRegistry projects,
    ProjectSettingsService settings, TaskScannerService scanner, TaskMutationService mutations,
    ReviewCapabilityBlockerService capabilities, AttemptAuthorityService attempts, IModelEquivalenceCatalog equivalence,
    AccessSecurityStore security, IConfiguration configuration, TimeProvider clock)
{
    internal ConfirmedRouteRequest Preview(OperatorFamilyScope scope, ScopedRoutePreview preview,
        string actor, CancellationToken ct)
    {
        var project = RequireAuthority(scope);
        if (!OperatorFamilyCatalog.Identity(preview.Target) || !OperatorFamilyCatalog.Identity(preview.Host)
            || !CliTypes.IsValid(preview.Cli) || preview.Pin is not ("preference" or "hard")
            || preview.LifetimeMinutes is < 1 or > 1440)
            throw new OperatorAdmissionException(400, "invalid-route-request");
        var cli = CliTypes.Normalize(preview.Cli);
        CardRouteSnapshot? card = null;
        StepRouteSnapshot? step = null;
        SelectionRoute old;
        var target = preview.Target;
        switch (preview.Kind)
        {
            case "card":
                var known = scanner.FindJob(target, project.StorageLocation)
                    ?? throw new OperatorAdmissionException(404, "card-not-found");
                target = TaskIdentity.AuthorityKey(known);
                card = mutations.PreviewCardRoute(known.Id, project.StorageLocation)
                    ?? throw new OperatorAdmissionException(409, "card-claimed");
                string? Read(string key) => card.Tuple.TryGetValue(key, out var value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                old = new(card.Cli ?? project.CliDefault ?? CliTypes.Claude, Read("model") ?? project.ModelDefault, Read("thinkingLevel"));
                break;
            case "review-step":
                if (!PipelineTypes.IsValid(preview.PipelineType))
                    throw new OperatorAdmissionException(400, "unknown-pipeline-type");
                var type = PipelineTypes.Normalize(preview.PipelineType);
                var definition = ProjectSettingsEndpoints.KnownPipelineSteps(type).FirstOrDefault(candidate =>
                    candidate.Kind == StepKind.Aspect && candidate.Id.Equals(target, StringComparison.OrdinalIgnoreCase))
                    ?? throw new OperatorAdmissionException(400, "unsupported-review-step");
                target = definition.Id;
                step = settings.PreviewStepRoute(project.DisplayName, type, target);
                if (step.Setting?.Enabled == false)
                    throw new OperatorAdmissionException(409, "review-step-disabled");
                var (baseline, _) = PipelineStepModelDefaults.ResolveRoute(
                    PipelineTypeSettings.ForType(settings.Get(project.DisplayName), type), definition, configuration);
                old = step.Selection?.Primary ?? new(baseline.CliType, baseline.Model, baseline.ThinkingLevel);
                break;
            default:
                throw new OperatorAdmissionException(400, "unknown-route-target");
        }

        var equivalent = preview.Model is null && old.CliType is { } source
            ? equivalence.TryGetEquivalent(source, old.Model, old.ThinkingLevel, cli) : null;
        var model = ModelMetadataRegistry.NormalizeForCli(cli, preview.Model ?? equivalent?.Model);
        if (string.IsNullOrWhiteSpace(model) || !OperatorFamilyCatalog.Identity(model))
            throw new OperatorAdmissionException(400, "unsupported-model");
        var desiredThinking = preview.Thinking ?? equivalent?.ThinkingLevel;
        var thinking = ModelMetadataRegistry.ResolveThinkingLevel(cli, model, desiredThinking);
        if (thinking is null || desiredThinking is not null &&
            !string.Equals(thinking, desiredThinking, StringComparison.OrdinalIgnoreCase))
            throw new OperatorAdmissionException(400, "unsupported-thinking-level");
        var route = new ScopedRoute(cli, model, thinking, preview.Pin);
        ct.ThrowIfCancellationRequested();
        var host = SupportedHost(project, preview.Kind, target, route, preview.Host)
            ?? throw new OperatorAdmissionException(409, "host-route-unsupported");
        var request = new ConfirmedRouteRequest(Guid.NewGuid(), scope, preview.Kind, target, route, host,
            card, step, old, actor, clock.GetUtcNow().AddMinutes(preview.LifetimeMinutes));
        return journal.Update(state => { state.RouteRequests.Add(request); return request; });
    }

    internal static string Digest(ConfirmedRouteRequest request, string operation, string? attemptId = null)
        => OperatorAdmissionJournal.Digest(new { request, operation, attemptId });

    internal RouteWriteResult Apply(OperatorFamilyScope scope, Guid id, string operation,
        RouteConfirmation confirmation, string ownerId, string? approvalId, HumanPrincipal? owner, CancellationToken ct)
    {
        var project = RequireAuthority(scope);
        var request = journal.Read(state => state.RouteRequests.Find(row => row.Id == id && row.Scope == scope))
            ?? throw new OperatorAdmissionException(404, "route-request-not-in-scope");
        if (operation is not ("apply" or "undo" or "extend") ||
            (operation == "extend") != (confirmation.ReviewAttemptId is not null) ||
            confirmation.Target != request.Target || confirmation.Route != request.Route ||
            confirmation.Digest != Digest(request, operation, confirmation.ReviewAttemptId))
            throw new OperatorAdmissionException(409, "route-approval-mismatch");
        using var lease = journal.TryEffect(scope.Workspace, id);
        if (lease is null) return new("effect-in-progress");

        var approvals = journal.Read(state => state.RouteApprovals.Where(row => row.RequestId == id).ToArray());
        var prior = approvals.SingleOrDefault(row => row.Operation == operation);
        if (prior is not null && (prior.Owner != ownerId || prior.Confirmation != confirmation))
            return new("route-approval-mismatch");
        if (prior?.Result is { } previous) return previous;
        if (operation != "apply" && !approvals.Any(row => row.Operation == "apply" && row.Result?.Status == "applied"))
            return new("route-not-applied");
        if (operation == "extend" && request.Step is null) return new("unsupported-route-extension");

        var usage = confirmation.ReviewAttemptId is { } attemptId ? ReadUsage(project, request, attemptId) : null;
        if (operation == "extend" && prior is null && !CanExtend(request.Route, usage))
            return new("canary-evidence-unavailable");
        // A prepared approval can reconcile its receiving write after restart, including after expiry.
        if (prior is null)
        {
            if (operation != "undo" && clock.GetUtcNow() >= request.ExpiresAt) return new("request-expired");
            ct.ThrowIfCancellationRequested();
            if (!RouteSupported()) return new("host-route-unsupported");
            if (security.OperatorKillRequested) return new("operator-killed");
            if (owner is not null) security.ConsumeRouteConfirmationStepUp(owner);
            prior = new RouteApproval(id, operation, ownerId, confirmation, clock.GetUtcNow().AddMinutes(15),
                ApprovalId: approvalId);
            journal.Update(state => { state.RouteApprovals.Add(prior); return true; });
        }

        security.RequireActiveRouteApprover(ownerId);
        if (security.OperatorKillRequested) return new("operator-killed");
        bool RouteSupported() => operation == "undo" ||
            SupportedHost(project, request.Kind, request.Target, request.Route, request.Host.RunnerId)?.HostId == request.Host.HostId;

        var expiry = operation == "undo" || prior.ExpiresAt < request.ExpiresAt ? prior.ExpiresAt : request.ExpiresAt;
        var result = request.Card is not null
            ? mutations.WriteCardRoute(request.Target, project.StorageLocation, request, operation, clock, expiry, RouteSupported)
            : settings.WriteStepRoute(project.DisplayName, request, operation, clock, usage, expiry, RouteSupported);
        return journal.Update(state =>
        {
            var index = state.RouteApprovals.FindIndex(row => row.RequestId == id && row.Operation == operation);
            state.RouteApprovals[index] = prior with { Result = result };
            return result;
        });
    }

    internal object Get(OperatorFamilyScope scope, Guid id, string? attemptId)
    {
        var project = RequireAuthority(scope);
        var request = journal.Read(state => state.RouteRequests.Find(row => row.Id == id && row.Scope == scope))
            ?? throw new OperatorAdmissionException(404, "route-request-not-in-scope");
        var actions = journal.Read(state => state.RouteApprovals.Where(row => row.RequestId == id)
            .Select(row => new { row.Operation, status = row.Result?.Status ?? "pending" }).ToArray());
        return Describe(request, attemptId is null ? null : ReadUsage(project, request, attemptId), actions);
    }

    internal object Describe(ConfirmedRouteRequest request, ReviewRouteUsageReceipt? usage = null, object? actions = null)
    {
        var attemptId = usage?.AttemptId;
        return new
        {
            request,
            applyDigest = Digest(request, "apply"),
            undoDigest = Digest(request, "undo"),
            extendDigest = CanExtend(request.Route, usage) ? Digest(request, "extend", attemptId) : null,
            usage,
            actions,
        };
    }

    private ReviewRouteUsageReceipt? ReadUsage(ProjectRecord project, ConfirmedRouteRequest request, string attemptId)
    {
        if (!OperatorFamilyCatalog.Identity(attemptId) || request.Step is not { } target) return null;
        var trial = settings.Get(project.DisplayName).ReviewRouteCanaries?
            .GetValueOrDefault(target.PipelineType + ":" + target.Step);
        if (trial?.RequestId != request.Id || trial.ClaimedAttempt != attemptId) return null;
        if (trial.Usage?.AttemptId == attemptId) return trial.Usage;
        var attempt = attempts.GetReview(attemptId);
        if (attempt is null || !attempt.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted))
            return null;
        var command = attempt.Subject.Plan?.Commands.SingleOrDefault(candidate =>
            candidate.StepId == target.Step && candidate.RouteCanaryOccurrence == request.Id);
        var card = scanner.FindJob(attempt.TaskKey, project.StorageLocation);
        if (command is null || card is null) return null;
        var settlement = RemoteReviewSettlementJournal.Read(card.FolderPath, attemptId);
        if (settlement.Status != RemoteReviewSettlementReadStatus.Ready) return null;
        var evidence = settlement.Entry?.Report.Commands.FirstOrDefault(row => row.StepId == target.Step
            && row.AttemptId == attemptId && row.WorkspaceRole == "candidate" && row.ObservedCliType is not null);
        if (evidence?.ObservedCliType is not { } observed || evidence.ModelUsage is not { Count: > 0 } rows)
            return null;
        return new(attemptId, target.Step, request.Route.Cli, request.Route.Model, observed, rows, evidence.ExitCode == 0);
    }

    internal static bool CanExtend(ScopedRoute route, ReviewRouteUsageReceipt? receipt)
        => receipt is { Succeeded: true, ObservedModels.Count: > 0 } && receipt.ObservedCli == route.Cli
            && receipt.ObservedModels.All(row => row.ModelSource == "observed"
                && ExecutionModelIdentity.Equivalent(route.Model, row.Model));

    private ProjectRecord RequireAuthority(OperatorFamilyScope scope)
    {
        if (TaskServerPlaneProxy.IsConfigured(configuration))
            throw new OperatorAdmissionException(503, "confirmed-route-authority-unavailable");
        return projects.FindByIdOrDisplayName(scope.Project)
            ?? throw new OperatorAdmissionException(404, "unknown-project");
    }

    private HostModelAcceptanceDto? SupportedHost(ProjectRecord project, string kind, string target,
        ScopedRoute route, string host)
    {
        var executor = kind == "card" ? CapabilityProtocol.CodingExecutor : CapabilityProtocol.ReviewExecutor;
        var hosts = capabilities.LocalModelAcceptance(route.Cli, route.Model, project.Id, executor,
            target == "aspect-visual-review");
        var projectSettings = settings.Get(project.DisplayName);
        if (kind == "card" && ProjectExecutionPolicy.ResolveExecutionLocation(projectSettings) != ExecutionLocations.Local)
            hosts = hosts.Where(row => ProjectExecutionPolicy.IsAssignedRemote(projectSettings, row.RunnerId, row.Name)).ToArray();
        var match = hosts.Where(row => row.HostId == host || row.RunnerId == host).ToArray();
        var (error, warning) = HostModelAcceptance.Check(match, route.Cli, route.Model);
        if (error is not null || warning is not null || match.Length != 1) return null;
        return match[0] with { Models = match[0].Models.Where(row =>
            row.Model.Equals(route.Model, StringComparison.OrdinalIgnoreCase)).Select(row => row with { Detail = null }).ToArray() };
    }
}
