using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed class OperatorAttentionReadModel(OperatorDecisionPublisher publisher, ProjectRegistry projects,
    TaskScannerService scanner, AttemptAuthorityService attempts, OperatorAttentionDismissals dismissals,
    DecisionDeskPersonSteps personSteps, AccessSecurityStore access,
    AcceptanceHintReader hints, OperatorDecisionLog? decisionLog = null)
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
        var board = scanner.TryGetPublishedBoard()?.Live is { } live
            ? new OperatorAttentionBoard(live,
                card => starts.Value.TryGetValue(OperatorDecisionFacts.CardKey(card), out var started) ? started : null,
                card => BatchGateOwnershipStore.Read(card.FolderPath) is { ContainedInSha: null, FallbackIntegrated: false } ownership
                    ? ownership.BatchId : null, registry, scanner.GetCoreReferenceIndex().Resolve) : null;
        var open = OperatorAttention.Project(facts, OperatorEndpoints.ReaderFor(context, projects),
            project => !archived.Contains(project), board);
        var hidden = dismissals.Hidden();
        var shown = open.Items.Where(item => !hidden.Contains(item.Id)).ToArray();
        var acceptances = installation || board is null ? null : OwnerAcceptances(context, shown, board);
        var visible = shown
            .Select(item => item with
            {
                OwnerAcceptance = acceptances?.GetValueOrDefault(item.Id),
                CanDismiss = !item.RequiresPersonalApproval && CanDismiss(context, item.Project),
                DecisionId = decisionLog?.FindDecisionId(item.Id),
                PendingRelease = item.PendingRelease is { } release
                    ? release with { CanRelease = !installation && CanRelease(context, item.Project) } : null,
            });
        return WithEnrollments(context, visible, installation);
    }

    // AGT-5490: only a reader who may override an acceptance gets the group. An operator
    // token holds that right for one approved request at most, so its list has no such row.
    private Dictionary<string, OwnerAcceptance> OwnerAcceptances(HttpContext context,
        IEnumerable<OperatorAttentionItem> items, OperatorAttentionBoard board)
    {
        var allowed = new Dictionary<string, ProjectRecord?>(StringComparer.OrdinalIgnoreCase);
        ProjectRecord? Allowed(string project)
        {
            if (!allowed.TryGetValue(project, out var record))
                allowed[project] = record = projects.FindByIdOrDisplayName(project) is { } known
                    && ProjectAccessAuthorization.HoldsCardOverride(context, known.Id) ? known : null;
            return record;
        }
        var waiting = new List<(string Item, TaskInfo Card, ProjectRecord Project)>();
        foreach (var item in items.Where(item => item.Type == OperatorDecisionTypes.HumanReviewReady))
            if (item.Project is not null && Allowed(item.Project) is { } project && board.Card(item.Project, item.CardKey) is { } card)
                waiting.Add((item.Id, card, project));
        var facts = hints.ReadPublished(waiting.Select(row => row.Card).ToArray());
        var result = new Dictionary<string, OwnerAcceptance>(StringComparer.Ordinal);
        foreach (var (item, card, project) in waiting)
            if (facts.TryGetValue(card.TaskKey, out var known) && OwnerAcceptancePolicy.Describe(card, known, project.Id) is { } row)
                result[item] = row;
        return result;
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
