using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed class OperatorAttentionReadModel(OperatorDecisionPublisher publisher, ProjectRegistry projects,
    TaskScannerService scanner, AttemptAuthorityService attempts, OperatorAttentionDismissals dismissals,
    DecisionDeskPersonSteps personSteps, AccessSecurityStore access, OperatorDecisionLog? decisionLog = null)
{
    public Task<OperatorAttentionResponse> Read(HttpContext context, CancellationToken ct)
        => Read(context, installation: false, ct);

    internal Task<OperatorAttentionResponse> ReadInstallationAsync(HttpContext context, CancellationToken ct)
        => Read(context, installation: true, ct);

    private async Task<OperatorAttentionResponse> Read(HttpContext context, bool installation, CancellationToken ct)
    {
        if (personSteps.UsesStandalone)
            return WithEnrollments(context, personSteps.StandaloneAttention(context).Items, installation);
        var facts = await publisher.CurrentFactsAsync(ct);
        var registry = projects.List();
        var archived = registry.Where(project => project.Archived)
            .SelectMany(project => new[] { project.Id, project.DisplayName, project.ShortCode })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var starts = new Lazy<IReadOnlyDictionary<string, DateTime>>(attempts.LatestRunStarts);
        var live = scanner.TryGetPublishedBoard()?.Live;
        var board = live is not null
            ? new OperatorAttentionBoard(live,
                card => starts.Value.TryGetValue(OperatorDecisionFacts.CardKey(card), out var started) ? started : null,
                card => BatchGateOwnershipStore.Read(card.FolderPath) is { ContainedInSha: null, FallbackIntegrated: false } ownership
                    ? ownership.BatchId : null, registry, scanner.GetCoreReferenceIndex().Resolve) : null;
        var open = OperatorAttention.Project(facts, OperatorEndpoints.ReaderFor(context, projects),
            project => !archived.Contains(project), board);
        var hidden = dismissals.Hidden();
        var visible = open.Items.Where(item => !hidden.Contains(item.Id))
            .Select(item => item with
            {
                PlainReason = item.Type == OperatorDecisionTypes.HumanReviewReady
                    ? PlainReason.Join(item.PlainReason, MissingForAcceptance(item, live)) : item.PlainReason,
                CanDismiss = !item.RequiresPersonalApproval && CanDismiss(context, item.Project),
                DecisionId = decisionLog?.FindDecisionId(item.Id),
                PendingRelease = item.PendingRelease is { } release
                    ? release with { CanRelease = !installation && CanRelease(context, item.Project) } : null,
            });
        return WithEnrollments(context, visible, installation);
    }

    // The candidate observer keeps the current completion checks of every Human Review card.
    private string? MissingForAcceptance(OperatorAttentionItem item, IReadOnlyList<TaskInfo>? live)
    {
        var project = item.Project is null ? null
            : projects.FindByIdOrDisplayName(item.Project) ?? projects.FindByShortCode(item.Project);
        if (project is null || item.CardKey is null) return null;
        var card = live?.FirstOrDefault(card => card.State == TaskStates.HumanReview && card.ProjectName == item.Project
            && OperatorDecisionFacts.CardKey(card) == item.CardKey);
        return card is null ? null : PlainReason.Missing(card, decisionLog?.FindOpenAcceptanceCandidate(project.Id,
            AcceptanceReadinessService.CandidateTaskKey(card)));
    }

    private OperatorAttentionResponse WithEnrollments(HttpContext context, IEnumerable<OperatorAttentionItem> visible, bool installation)
    {
        // Device requests contain machine facts and belong only to the Owner's attention list.
        var enrollments = installation || AccessSecurityEndpoints.FindHuman(context, access, touch: false) is
            { User.Role: StudioRoles.Owner, Session.SecondFactorEnrollmentOnly: false }
            ? access.PendingRunnerEnrollmentRequests().Select(request => new OperatorAttentionItem(
                $"runner-enrollment|{request.Id}", OperatorAttentionItem.RunnerEnrollmentPending, null, null, [],
                "Compare the request code with the code shown on the host.", request.RequestedAt, [],
                [new("Host enrollment request", $"/workspace/settings/access?enrollmentRequest={request.Id}")], request.Name)
            {
                EnrollmentRequest = request,
            })
            : [];
        var items = enrollments.Concat(visible).ToArray();
        return new(items, items.Length);
    }

    // The permission RoutePermissionCatalog names for PUT /api/tasks/{id}/release. The local profile
    // captures no RequestAccess and leaves that route open to its person, never to a token.
    private static bool CanRelease(HttpContext context, string? project)
        => project is not null && (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            ? access.Allows(IamPermissions.EnvironmentProductionDeployApprove,
                PermissionTarget.ForProject(project, IamEnvironments.Production))
            : context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal);

    private bool CanDismiss(HttpContext context, string? project)
        => project is not null
            ? ProjectAccessAuthorization.AllowsTasks(context, [project], IamPermissions.ProjectRunsOperate, projects)
            : context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                ? access.Allows(IamPermissions.ProjectRunsOperate, PermissionTarget.WorkspaceWide)
                : OperatorEndpoints.ReaderFor(context, projects).Unrestricted;
}
