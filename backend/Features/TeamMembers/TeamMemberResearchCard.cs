using System.Security.Cryptography;
using System.Text;
using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberResearchCardRequest(string ProjectId, DateOnly Start, DateOnly End, Guid RequestId);

internal static class TeamMemberResearchCard
{
    // Serialize the lookup and intake across requests on the task-owning host.
    // The card itself carries the receipt, including across host restarts.
    private static readonly SemaphoreSlim Intake = new(1, 1);
    private const string Source = "persona-research-card:";

    internal static IResult Projects(string id, HttpContext context, ProjectRegistry projects, TaskScannerService scanner)
    {
        var paths = scanner.GetWatchPaths();
        return Results.Ok(projects.List()
            .Where(project => IsDestination(project, id, paths) && CanCreate(context, project.Id, projects))
            .Select(project => new { project.Id, project.DisplayName }));
    }

    internal static async Task<IResult> Create(string id, string teamMemberId, TeamMemberResearchCardRequest request,
        HttpContext context, TeamMemberCatalogue catalogue, TeamMemberActivationStore activations,
        ProjectRegistry projects, WorkspaceRegistry workspaces, TaskScannerService scanner, CancellationToken ct)
    {
        if (teamMemberId == SteeringPolicy.Id)
            return Results.Conflict(new { error = "Steering uses the workspace build mandate." });
        if (catalogue.Find(teamMemberId) is not { Descriptor: var descriptor })
            return Results.NotFound(new { error = "Choose an Agent role from the built-in catalogue." });
        if (request.RequestId == Guid.Empty || request.Start == default || request.End == default || request.Start > request.End)
            return Results.BadRequest(new { error = "Supply a request ID and an inclusive reporting window." });

        var project = string.IsNullOrWhiteSpace(request.ProjectId) ? null : projects.FindById(request.ProjectId);
        if (project is null || !IsDestination(project, id, scanner.GetWatchPaths()))
            return Results.BadRequest(new { error = "Choose an eligible project in this workspace." });
        if (!CanCreate(context, project.Id, projects)) return Results.StatusCode(StatusCodes.Status403Forbidden);

        var audience = new MagazineDeliverableRequest($"workspace:{project.WorkspaceId}", TeamMemberId: descriptor.Id,
            RoleId: descriptor.Id, ReportingWindow: new(request.Start, request.End));
        var actor = ResearchMagazineDeliverable.Actor(context);
        var identity = Source + Digest($"{actor}\n{project.WorkspaceId}\n{request.RequestId:N}") + ":";
        var source = identity + Digest(FormattableString.Invariant(
            $"{project.Id}\n{teamMemberId}\n{request.Start:yyyy-MM-dd}\n{request.End:yyyy-MM-dd}"));

        await Intake.WaitAsync(ct);
        try
        {
            var existing = FindCommission(scanner, project.StorageLocation, actor, identity);
            if (existing is not null)
            {
                var refusal = ResearchMagazineDeliverable.Authorize(context, audience, projects, workspaces, catalogue).Refusal;
                if (refusal is not null) return refusal;
                if (existing.CreationSource != source)
                    return Results.Conflict(new { error = "This request ID has already been used for a different card." });
                if (!CanCreate(context, existing.ProjectName, projects))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return Results.Ok(new { taskKey = existing.Key });
            }

            var eligibility = AccessSecurityEndpoints.Execute(() =>
                activations.WithSnapshot<IResult?>(project.WorkspaceId, snapshot =>
                    snapshot.TeamMembers.First(entry => entry.Id == teamMemberId).Activation is { State: not TeamMemberStates.Inactive }
                        ? Results.Conflict(new { error = "Choose an Agent role with an inactive workspace Team member or no workspace Team member." })
                        : null) ?? Results.Ok());
            if (eligibility is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }) return eligibility;

            var services = context.RequestServices;
            var result = await TaskCrudEndpoints.CreateTask(Compose(descriptor, project, audience, source),
                context, services.GetRequiredService<TaskMutationService>(), projects,
                services.GetRequiredService<ComponentRoutingService>(), services.GetRequiredService<AgentStudio.Tags.AreaRegistryService>(),
                services.GetRequiredService<ModelRoutingPolicyRegistry>(),
                services.GetRequiredService<IModelRoutingModeProvider>(), services.GetRequiredService<CliRouter>(),
                services.GetRequiredService<QuotaAdmissionService>(), services.GetRequiredService<AgentStudio.Tags.AutoTagCreationWorker>(),
                services.GetRequiredService<IConfiguration>(), ct);
            if (result is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }) return result;

            var created = FindCommission(scanner, project.StorageLocation, actor, source);
            return created is null
                ? Results.Problem("The card could not be confirmed. Retry this request.")
                : Results.Ok(new { taskKey = created.Key });
        }
        finally { Intake.Release(); }
    }

    private static TaskInfo? FindCommission(TaskScannerService scanner, string storage, string actor, string identity)
    {
        bool Matches(TaskInfo task) => task.MagazineDeliverable?.AuthorizedBy == actor
            && task.CreationSource.StartsWith(identity, StringComparison.Ordinal);
        var published = scanner.GetResidentIdentityFacts().FirstOrDefault(Matches);
        if (published is not null) return published;

        // A prior process may have written task.json before publishing the board entry.
        // The receipt lives in that atomic write, independent of task slug reservations.
        var task = scanner.ScanWatchPathRaw(storage).FirstOrDefault(Matches);
        if (task is not null)
            scanner.PublishCreatedFromFolder(task.FolderPath, task.WatchPath, task.ProjectName, task.State);
        return task;
    }

    private static bool IsDestination(ProjectRecord project, string workspaceId, IReadOnlyList<WatchPathEntry> paths)
        => !project.Archived && string.Equals(project.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)
            && paths.Any(path => WatchPathComparison.PathsEqual(path.Path, project.StorageLocation));

    private static bool CanCreate(HttpContext context, string projectId, ProjectRegistry projects)
        => ProjectAccessAuthorization.AllowsTasks(context, [projectId], IamPermissions.ProjectCardsWrite, projects);

    private static string Digest(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static CreateTaskRequest Compose(TeamMemberDescriptorV1 descriptor, ProjectRecord project,
        MagazineDeliverableRequest audience, string source)
    {
        var window = audience.ReportingWindow!;
        var maxWords = descriptor.Report.MaxWords is int words ? $" and {words} words" : "";
        var excluded = descriptor.Scope.ExcludedPaths is { Count: > 0 } paths
            ? string.Join(", ", paths) : "No additional descriptor exclusions";
        var period = FormattableString.Invariant($"{window.Start:yyyy-MM-dd} to {window.End:yyyy-MM-dd}");
        return new CreateTaskRequest
        {
            CreationSource = source,
            Title = $"{descriptor.Title} report · {period}",
            Project = project.Id,
            Mode = TaskModes.Research,
            TargetState = TaskStates.Ready,
            NoBranchExpected = true,
            AllowWebAccess = false,
            MagazineDeliverable = audience,
            PromptMarkdown = $"""
                ## Charter

                {descriptor.Charter}

                {TeamMemberNotesMarkdown.Charter}

                ## Evidence limits

                Cover {period}, inclusive, using evidence available to this research card in the selected project.
                Descriptor revision: `{descriptor.Revision}`. Evidence areas: {string.Join(", ", descriptor.Scope.Areas)}.
                Excluded paths: {excluded}.
                Use authorized read-only evidence. Cite sources, distinguish observations from inferences,
                and identify missing or unverified evidence. Keep all writes in `results/`.
                Do not read secret values, exploit weaknesses, change permissions, or perform teamMember operations.
                Use the `{descriptor.Report.Template}` report template with at most {Math.Min(descriptor.Report.MaxItems, 8)} findings{maxWords}.
                """,
        };
    }
}
