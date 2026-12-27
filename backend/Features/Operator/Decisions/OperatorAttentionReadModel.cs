using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed class OperatorAttentionReadModel(OperatorDecisionPublisher publisher, ProjectRegistry projects,
    TaskScannerService scanner, AttemptAuthorityService attempts, OperatorAttentionDismissals dismissals,
    DecisionDeskPersonSteps personSteps, AccessSecurityStore access,
    AgentStudio.TeamMembers.TeamStandstillReader standstills, OperatorDecisionLog? decisionLog = null)
{
    public Task<OperatorAttentionResponse> Read(HttpContext context, CancellationToken ct)
        => Read(context, installation: false, ct);

    internal Task<OperatorAttentionResponse> ReadInstallationAsync(HttpContext context, CancellationToken ct)
        => Read(context, installation: true, ct);

    private async Task<OperatorAttentionResponse> Read(HttpContext context, bool installation, CancellationToken ct)
    {
        if (personSteps.UsesStandalone)
            return WithEnrollments(context, personSteps.StandaloneAttention(context).Items, installation);
        // The facts are cached for one sweep; a renewed team must leave the list at once.
        var facts = (await publisher.CurrentFactsAsync(ct)).Select(fact => fact.TeamStandstill is { } team
            ? standstills.Fact(team.WorkspaceId) : fact).OfType<OperatorDecisionFact>();
        var registry = projects.List();
        var archived = registry.Where(project => project.Archived)
            .SelectMany(project => new[] { project.Id, project.DisplayName, project.ShortCode })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var starts = new Lazy<IReadOnlyDictionary<string, DateTime>>(attempts.LatestRunStarts);
        var board = scanner.TryGetPublishedBoard()?.Live is { } live
            ? new OperatorAttentionBoard(live,
                card => starts.Value.TryGetValue(OperatorDecisionFacts.CardKey(card), out var started) ? started : null,
                card => BatchGateOwnershipStore.Read(card.FolderPath) is { ContainedInSha: null, FallbackIntegrated: false } ownership
                    ? ownership.BatchId : null, registry, scanner.GetCoreReferenceIndex().Resolve) : null;
        var reader = OperatorEndpoints.ReaderFor(context, projects);
        // A team belongs to its workspace: who may read the team in one of its projects sees that it stands still.
        var rights = context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess;
        var open = OperatorAttention.Project(facts, reader, project => !archived.Contains(project), board,
            workspace => registry.Any(project => project.WorkspaceId == workspace && !project.Archived && reader.AllowsProject(project.DisplayName)
                && rights?.HoldsInProject(IamPermissions.WorkspaceRead, project.DisplayName) != false));
        var hidden = dismissals.Hidden();
        var visible = open.Items.Where(item => !hidden.Contains(item.Id))
            .Select(item => item with
            {
                CanDismiss = !item.RequiresPersonalApproval && CanDismiss(context, item.Project),
                DecisionId = decisionLog?.FindDecisionId(item.Id),
                TeamStandstill = item.TeamStandstill is { } team
                    ? team with { CanRenew = !installation && standstills.CanRenew(context) } : null,
                PendingRelease = item.PendingRelease is { } release
                    ? release with { CanRelease = !installation && CanRelease(context, item.Project) } : null,
            });
        return WithEnrollments(context, visible, installation);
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
