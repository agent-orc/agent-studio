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
    AcceptanceHintReader hints, AgentStudio.TeamMembers.TeamStandstillReader standstills,
    OperatorDecisionLog? decisionLog = null)
{
    public Task<OperatorAttentionResponse> Read(HttpContext context, CancellationToken ct)
        => Read(context, SeesEnrollments(AccessSecurityEndpoints.FindHuman(context, access, touch: false)), installation: false, ct);

    /// <summary>The list of a person who sends no request (AGT-5446).</summary>
    internal Task<OperatorAttentionResponse> Read(AccessViewer viewer, CancellationToken ct)
        => Read(viewer, SeesEnrollments(viewer.Human), installation: false, ct);

    internal Task<OperatorAttentionResponse> ReadInstallationAsync(HttpContext context, CancellationToken ct)
        => Read(context, enrollments: true, installation: true, ct);

    private async Task<OperatorAttentionResponse> Read(AccessViewer viewer, bool enrollments, bool installation,
        CancellationToken ct)
    {
        if (personSteps.UsesStandalone)
            return WithEnrollments(personSteps.StandaloneAttention(viewer).Items, enrollments);
        // The facts are cached for one sweep; a renewed team must leave the list at once.
        var facts = (await publisher.CurrentFactsAsync(ct)).Select(fact => fact.TeamStandstill is { } team
            ? standstills.Fact(team.WorkspaceId) : fact).OfType<OperatorDecisionFact>();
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
        var reader = OperatorEndpoints.ReaderFor(viewer, projects);
        // A team belongs to its workspace: who may read the team in one of its projects sees that it stands still.
        var open = OperatorAttention.Project(facts, reader, project => !archived.Contains(project), board,
            workspace => registry.Any(project => project.WorkspaceId == workspace && !project.Archived && reader.AllowsProject(project.DisplayName)
                && viewer.Access?.HoldsInProject(IamPermissions.WorkspaceRead, project.DisplayName) != false));
        var hidden = dismissals.Hidden();
        var shown = open.Items.Where(item => !hidden.Contains(item.Id)).ToArray();
        var acceptances = installation || board is null ? null : OwnerAcceptances(viewer, shown, board);
        var visible = shown
            .Select(item => item with
            {
                OwnerAcceptance = acceptances?.GetValueOrDefault(item.Id),
                // The sentence of the Owner's group already names the gap.
                PlainReason = item.Type == OperatorDecisionTypes.HumanReviewReady && acceptances?.ContainsKey(item.Id) != true
                    ? PlainReason.Join(item.PlainReason, MissingForAcceptance(item, live)) : item.PlainReason,
                CanDismiss = !item.RequiresPersonalApproval && CanDismiss(viewer, item.Project),
                DecisionId = decisionLog?.FindDecisionId(item.Id),
                TeamStandstill = item.TeamStandstill is { } team
                    ? team with { CanRenew = !installation && standstills.CanRenew(viewer) } : null,
                PendingRelease = item.PendingRelease is { } release
                    ? release with { CanRelease = !installation && CanRelease(viewer, item.Project) } : null,
            });
        return WithEnrollments(visible, enrollments);
    }

    // AGT-5490: only a reader who may override an acceptance gets the group. An operator
    // token holds that right for one approved request at most, so its list has no such row.
    private Dictionary<string, OwnerAcceptance> OwnerAcceptances(AccessViewer viewer,
        IEnumerable<OperatorAttentionItem> items, OperatorAttentionBoard board)
    {
        var allowed = new Dictionary<string, ProjectRecord?>(StringComparer.OrdinalIgnoreCase);
        ProjectRecord? Allowed(string project)
        {
            if (!allowed.TryGetValue(project, out var record))
                allowed[project] = record = projects.FindByIdOrDisplayName(project) is { } known
                    && ProjectAccessAuthorization.HoldsCardOverride(viewer, known.Id) ? known : null;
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

    // Device requests contain machine facts and belong only to the Owner's attention list.
    private static bool SeesEnrollments(HumanPrincipal? person)
        => person is { User.Role: StudioRoles.Owner, Session.SecondFactorEnrollmentOnly: false };

    private OperatorAttentionResponse WithEnrollments(IEnumerable<OperatorAttentionItem> visible, bool enrollments)
    {
        var requests = enrollments
            ? access.PendingRunnerEnrollmentRequests().Select(request => new OperatorAttentionItem(
                $"runner-enrollment|{request.Id}", OperatorAttentionItem.RunnerEnrollmentPending, null, null, [],
                "Compare the request code with the code shown on the host.", request.RequestedAt, [],
                [new("Host enrollment request", $"/workspace/settings/access?enrollmentRequest={request.Id}")], request.Name)
            {
                EnrollmentRequest = request,
            })
            : [];
        var items = requests.Concat(visible).ToArray();
        return new(items, items.Length);
    }

    // The permission RoutePermissionCatalog names for PUT /api/tasks/{id}/release. The local profile
    // captures no RequestAccess and leaves that route open to its person, never to a token.
    private static bool CanRelease(AccessViewer viewer, string? project)
        => project is not null && (viewer.Access is { } access
            ? access.Allows(IamPermissions.EnvironmentProductionDeployApprove,
                PermissionTarget.ForProject(project, IamEnvironments.Production))
            : !viewer.IsServiceAccount);

    private bool CanDismiss(AccessViewer viewer, string? project)
        => project is not null
            ? ProjectAccessAuthorization.AllowsTasks(viewer, [project], IamPermissions.ProjectRunsOperate, projects)
            : viewer.Access is { } access
                ? access.Allows(IamPermissions.ProjectRunsOperate, PermissionTarget.WorkspaceWide)
                : OperatorEndpoints.ReaderFor(viewer, projects).Unrestricted;
}
