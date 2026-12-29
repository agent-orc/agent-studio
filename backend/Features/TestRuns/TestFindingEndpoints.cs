using AgentStudio.Gates;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.TestRuns;

internal static class TestFindingEndpoints
{
    private static bool MayWrite(HttpContext context, string id)
        => context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            ? access.AllowsProject(IamPermissions.ProjectCardsWrite, id)
            : context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                || human.User.Role is StudioRoles.Owner or StudioRoles.Operator;

    internal static IResult List(string project, HttpContext context, TestRunService runs, FullCheckStore store,
        TaskScannerService scanner, PostMergeRunStore incidents, TestQuarantineStore quarantine, TimeProvider clock)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var facts = store.Failures(record.Id);
        IReadOnlyList<PostMergeIncident> repairs = facts.Count == 0 ? [] : incidents.Read(record.Id).Incidents ?? [];
        IReadOnlyList<ProjectTestQuarantine> active = facts.Count == 0 ? [] : quarantine.Active(record.Id, record.RepositoryPath, clock.GetUtcNow());
        var needCards = facts.Any(fact => fact.Notes.Card is not null) || repairs.Count > 0 || active.Count > 0;
        List<TaskInfo> cards = needCards ? scanner.ScanAutomationJobsWithArchive(record.StorageLocation) : [];
        var byId = cards.SelectMany(card => new[] { (Id: card.Id, Card: card), (Id: card.Key ?? card.Id, Card: card) })
            .ToLookup(item => item.Id, item => item.Card, StringComparer.OrdinalIgnoreCase);
        var items = facts.Select(fact =>
        {
            var test = QualifiedName(fact);
            var repair = repairs.LastOrDefault(item => item.TestId == test && item.SuiteId == fact.Suite
                && (item.ResolvedAtUtc is null || item.ResolvedAtUtc >= fact.LastRed));
            var mute = active.FirstOrDefault(entry => entry.Test == test
                && (entry.SuiteId is null || entry.SuiteId == fact.Suite));
            var id = fact.Notes.Card ?? repair?.RepairCardId ?? mute?.Card;
            var card = id is null ? null : byId[id].FirstOrDefault() ?? scanner.FindJob(id, record.StorageLocation);
            var decision = FindingPolicy.Judge(card, fact);
            return new FindingResponse(fact.TestId, fact.Suite, fact.ClassName, fact.Name, fact.Message,
                fact.RedCount, fact.RunId, fact.LastRed, fact.Recent, fact.Notes.TakenBy, fact.Notes.Cause,
                test, card?.Key ?? card?.Id ?? id, card?.Title, mute?.ExpiresAtUtc, decision.Judgment, decision.Open);
        }).ToArray();
        var canMute = TestQuarantineEndpoints.Owner(context)
            && (context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
                || access.Allows(IamPermissions.WorkspaceAdminister, PermissionTarget.WorkspaceWide));
        return Results.Ok(new FindingsResponse(items, store.SuiteNames(record.Id), MayWrite(context, record.Id), canMute));
    }

    private static string QualifiedName(FailureFacts test) => string.IsNullOrEmpty(test.ClassName)
        || test.Name.StartsWith(test.ClassName + ".", StringComparison.Ordinal) ? test.Name : $"{test.ClassName}.{test.Name}";

    internal static IResult Update(string project, long testId, UpdateFindingRequest request, HttpContext context,
        TestRunService runs, FullCheckStore store, TaskMutationService mutations, TaskScannerService scanner)
    {
        if (testId <= 0 || !FindingPolicy.Valid(request))
            return Results.BadRequest(new { error = "Choose a positive test id, an action and up to 2,000 characters for a cause." });
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        if (!MayWrite(context, record.Id)) return Results.StatusCode(403);
        var actor = AccessSecurityMiddleware.ActorId(context, "owner");
        var name = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && !string.IsNullOrWhiteSpace(human.User.DisplayName) ? human.User.DisplayName : actor;
        try
        {
            var saved = store.UpdateFinding(record.Id, testId, fact =>
            {
                var plan = FindingPolicy.Decide(fact.Notes, request, name)
                    ?? throw new InvalidOperationException("Someone has already taken this test.");
                return plan.CreateCard
                    ? plan.Notes with { Card = CreateCard(record, fact, actor, mutations, scanner) }
                    : plan.Notes;
            });
            return Results.Ok(new UpdateFindingResponse(saved.TakenBy, saved.Cause, saved.Card));
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    }

    private static string CreateCard(ProjectRecord project, FailureFacts fact, string actor,
        TaskMutationService mutations, TaskScannerService scanner)
    {
        // A crash after publication but before the annotation commits must recover the same card.
        var slug = $"test-repair-{project.Id.ToLowerInvariant()}-{fact.TestId}";
        var source = "full-check:" + slug;
        var existing = scanner.FindJob(slug, project.StorageLocation);
        if (existing is not null)
        {
            if (existing.CreationSource == source) return existing.Id;
            throw new InvalidOperationException("The repair card identifier is already in use.");
        }
        var test = QualifiedName(fact);
        var title = $"Repair {test}";
        return mutations.CreateTestFindingCard(new AgentStudio.Shared.CreateTaskRequest
        {
            Id = slug, Project = project.Id, Title = title.Length <= 120 ? title : title[..117] + "...",
            TaskType = TaskTypes.Bug, CreationSource = source, CreatedBy = actor,
            PromptMarkdown = $"Investigate {test} in {fact.Suite}.\n\nFull check: {fact.RunId}\n\n{fact.Message}\n\n"
                + $"Recorded cause: {fact.Notes.Cause ?? "Unknown"}.\n\nVerify the repair with the failing test.",
        }) ?? throw new InvalidOperationException("Studio could not create the repair card.");
    }

    internal static IResult Cards(string project, string runId, TestRunService runs, FullCheckStore store,
        TaskScannerService scanner)
    {
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var window = store.CheckWindow(record.Id, runId);
        if (window is null) return Results.NotFound();
        var (from, to) = window.Value;
        var cards = scanner.ScanAutomationJobsWithArchive(record.StorageLocation)
            .Where(task => task.IntegrationRecords.Any(item => item.Classification == IntegrationRecordClasses.IntegratedVerified
                && item.AcceptedAtUtc > from && item.AcceptedAtUtc <= to)
                || task.Commits.Any(commit => commit.At > from && commit.At <= to))
            .Select(task => new CheckCardResponse(task.Key ?? task.Id, task.Title)).ToArray();
        return Results.Ok(cards);
    }
}
