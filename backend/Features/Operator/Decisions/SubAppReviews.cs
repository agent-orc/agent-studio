using System.Globalization;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Deploy;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed record SubAppRegistration(string Id, string Name, string Owner, string State, DateOnly Since, DateOnly? ReviewOn);

internal sealed record SubAppReview(SubAppRegistration App, DateOnly Day, SubAppAnswer? Last)
{
    internal string Occurrence => SubAppAnswer.Key(App.Id, Day);
    internal string Title => $"Should Studio keep {App.Name}?";
    internal string Reason => $"{App.Name} has been on trial since {App.Since.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}.";
    internal DateOnly ExtendedDay => Day.AddDays(28);
    internal DateTime Due => Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    internal DeskOption[] Options =>
    [
        new("adopt", "Adopt", "Create a Backlog card to make this page permanent."),
        new("extend", "Extend by four weeks", $"Keep the page and review it on {ExtendedDay.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}."),
        new("remove", "Remove", "Create a Backlog card to delete the page, its entry and its documentation."),
    ];

    internal static SubAppReview? Current(SubAppRegistration app, SubAppAnswer? last)
    {
        if (app.State != "experiment" || app.ReviewOn is not { } first) return null;
        if (last is null) return new(app, first, null);
        if (last.Pending) return new(app, last.Day, last);
        return last.NextDay is { } next ? new(app, next, last) : null;
    }

    internal DecisionBriefItem Question() => new(Occurrence, SubAppReviews.Subject, App.Id,
        DecisionBriefGroups.Questions, Title, Reason, Due)
    {
        Choices = Options.Length,
        ChoiceLabels = [.. Options.Select(option => option.Label)],
    };

    internal DecisionDeskDetail Detail()
    {
        var link = new OperatorEvidenceLink(App.Name, "/#/apps/" + App.Id);
        var pending = Last is { Pending: true } ? Last : null;
        var why = pending is null ? "The experiment has reached its review date."
            : "The Backlog card was not confirmed. Repeat your choice to finish the answer.";
        return new(Occurrence, SubAppReviews.Subject, App.Id, null, Occurrence, Title, link, Title,
            DeskEvidence<string>.Known(App.Owner), why, Due, DeskEvidence<IReadOnlyList<DeskWait>>.Known([]),
            DeskEvidence<string>.Known("The page stays available and the question stays open."),
            DeskEvidence<DateTimeOffset?>.Inapplicable(), Options.Where(o => pending is null || o.Id == pending.Choice).ToArray(),
            DeskEvidence<DeskRecommendation>.Unavailable(), [new("review-sub-app", link)],
            DeskEvidence<string>.Unavailable(), [link], DeskEvidence<DeskChoice>.Unavailable())
        {
            PlainReason = pending is null ? Reason : why,
            DecisionKind = "single",
        };
    }
}

internal sealed record SubAppReviewRequest(string OccurrenceId, string Choice, string? Comment);

internal sealed class SubAppReviews(StudioDecisionStore store, TimeProvider clock, AccessSecurityStore security,
    InstanceDeployService instance, ProjectRegistry projects, TaskScannerService scanner, TaskMutationService mutations)
{
    internal const string Subject = "sub-app";
    private static readonly IReadOnlyDictionary<string, SubAppRegistration> Apps = ReadRegistry();

    private static Dictionary<string, SubAppRegistration> ReadRegistry()
    {
        using var source = typeof(SubAppReviews).Assembly.GetManifestResourceStream("Studio.SubApps.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, SubAppRegistration>>(source, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private static IEnumerable<SubAppRegistration> Experiments => Apps.Values.Where(app => app.State == "experiment");

    private SubAppReview? ReviewOf(SubAppRegistration app) => SubAppReview.Current(app, store.LastReview(app.Id));

    internal Dictionary<string, DateOnly?> Dates() => Experiments.ToDictionary(app => app.Id, app => ReviewOf(app)?.Day);

    private IEnumerable<SubAppReview> Current() => Experiments.Select(ReviewOf).OfType<SubAppReview>();

    internal IEnumerable<DecisionBriefItem> Waiting()
        => Current().Where(review => review.Day <= Today).Select(review => review.Question());

    internal DecisionDeskDetail? Detail(HttpContext context, DecisionDeskQuery query)
    {
        if (StudioDecisionContext.Owner(context, security) is null || query.Project is not null) return null;
        return Current().SingleOrDefault(review => review.App.Id == query.SubjectKey && review.Day <= Today
            && review.Occurrence == query.OccurrenceId)?.Detail();
    }

    internal IResult Answer(HttpContext context, SubAppReviewRequest request)
    {
        var owner = StudioDecisionContext.Owner(context, security);
        if (owner is null) return Results.StatusCode(403);
        if (request.Choice is not ("adopt" or "extend" or "remove") || request.Comment?.Length > 4000)
            return Results.BadRequest(new { error = "invalid-sub-app-choice" });
        var review = Current().SingleOrDefault(item => item.Occurrence == request.OccurrenceId && item.Day <= Today);
        if (review is null) return Results.Conflict(new { error = "sub-app-review-changed" });

        var extend = request.Choice == "extend";
        var project = extend ? null : projects.FindByIdOrDisplayName(review.Last is { Pending: true } pending
            ? pending.Project : instance.SourceProject);
        if (!extend && project is not { Archived: false })
            return Results.UnprocessableEntity(new { error = "studio-source-unavailable", message = "Set the Studio source project before creating the card." });
        if (project is not null && !ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectCardsWrite, projects))
            return Results.StatusCode(403);

        var answer = store.AnswerReview(new(review.App.Id, review.Day, request.Choice, request.Comment?.Trim(),
            owner.User.Id, clock.GetUtcNow(), extend ? review.ExtendedDay : null, project?.Id),
            saved => project is not null && saved.Project == project.Id ? CreateCard(project, review.App, saved) : null);
        return answer is null ? Results.Conflict(new { error = "sub-app-review-conflict" })
            : Results.Ok(new { answer.Choice, reviewOn = answer.NextDay, answer.Card });
    }

    internal string? CreateCard(ProjectRecord project, SubAppRegistration app, SubAppAnswer answer)
    {
        var preferredId = FormattableString.Invariant($"sub-app-{app.Id}-{answer.Day:yyyy-MM-dd}");
        var source = FormattableString.Invariant($"sub-app-review:{app.Id}:{answer.Day:yyyy-MM-dd}:{answer.Choice}");
        // Recover a published card before picking a free id. The original collision
        // may have disappeared while confirmation was pending.
        var cards = scanner.ScanAllJobsWithArchive();
        var existing = cards.FirstOrDefault(card => card.CreationSource == source
            && WatchPathComparison.PathsEqual(card.WatchPath, project.StorageLocation)
            && (card.Id == preferredId || card.Id.StartsWith(preferredId + "-", StringComparison.Ordinal)));
        if (existing is not null) return existing.Id;

        bool Taken(string candidate) => mutations.IsReservedIdentity(candidate)
            || cards.Any(card => TaskScannerService.MatchesTaskIdentity(card, candidate));
        var id = preferredId;
        for (var suffix = 2; Taken(id); suffix++)
            id = FormattableString.Invariant($"{preferredId}-{suffix}");

        var adopt = answer.Choice == "adopt";
        var change = adopt
            ? "Set the registry state to `adopted` and reviewOn to null. Keep the page, its entry and documentation."
            : "Delete the page, its registry entry and documentation. Remove its menu links and lazy load route.";
        return mutations.CreateSubAppCard(new()
        {
            Id = id, Project = project.Id, Title = $"{(adopt ? "Adopt" : "Remove")} {app.Name}",
            TargetState = TaskStates.Backlog, Mode = TaskModes.Coding, TaskType = TaskTypes.Feature,
            CreatedBy = answer.Actor, CreationSource = source,
            PromptMarkdown = $"""
                ## Goal

                The Owner chose to {answer.Choice} {app.Name} (`#/apps/{app.Id}`) on review of {answer.Day:yyyy-MM-dd}.
                {change}

                ## Acceptance

                Update the shared sub-app manifest, navigation, tests and user guide for this decision.
                Verify the desktop and phone routes and the way back to Studio.

                Owner comment: {answer.Comment ?? "None."}
                """,
        });
    }
}
