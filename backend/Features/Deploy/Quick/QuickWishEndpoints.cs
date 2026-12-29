using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Deploy;

public sealed record QuickWishRequest(string? Text, string? Target, string? RequestId);

public sealed record QuickUndoRequest(string[]? Above);

internal static class QuickWishEndpoints
{
    internal static void MapQuickWishEndpoints(this RouteGroupBuilder project)
    {
        project.MapGet("/quick-wishes", Read);
        project.MapPost("/quick-changes", Create);
        project.MapPost("/quick-changes/{id}/undo", Undo);
    }

    private static bool Allowed(HttpContext context, string project, string target)
        => TaskCrudEndpoints.MayDeployTo(context, project, target)
            && (context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
                || access.Allows(IamPermissions.ProjectCardsWrite, PermissionTarget.ForProject(project)));

    private static IResult Denied() => Results.Json(new { error = "quick-deploy-right-required",
        message = "You need permission to write cards and deploy to this target." }, statusCode: 403);

    private static string? Problem(QuickChangeService quick, string project, DeploySettingsResponse settings, string target)
        => QuickReleasePolicy.SettingsRefusal(settings, target)
            ?? quick.TargetProblem(project, target)
            ?? (settings.QuickChangesNote == QuickMasterPolicy.NoProgram ? settings.QuickChangesNote : null);

    private static IResult Create(HttpContext context, string projectName, QuickWishRequest request,
        DeployService deploy, QuickChangeService quick, TaskMutationService mutations)
    {
        if (request.Text?.Trim() is not { Length: > 0 and <= 10000 } text
            || request.RequestId?.Trim() is not { Length: > 0 and <= 128 } id || !QuickMarkTargets.IsValid(request.Target))
            return Results.BadRequest(new { message = "Send text, a requestId and target beta or master." });
        if (deploy.ResolveDeploySettingsProject(projectName) is not { } name || deploy.DeploySettings(name) is not { } settings)
            return Results.NotFound();
        if (!Allowed(context, name, request.Target!)) return Denied();
        var card = mutations.QuickWish(name, id, text, request.Target!, TaskCrudEndpoints.OperatorActor(context),
            () => Problem(quick, name, settings, request.Target!), out var problem);
        if (card is null) return Results.Conflict(new { error = "quick-refused",
            message = problem ?? "Studio could not create the card. Retry with the same request ID." });
        return Results.Ok(new { key = QuickChangeService.KeyOf(card), card.Id, card.State, card.Quick, card.CreatedAt });
    }

    private static IResult Undo(HttpContext context, string projectName, string id, QuickUndoRequest? request, QuickChangeService quick,
        QuickChangeLiveService releases, QuickMasterService master, QuickChangeLiveVersion live)
    {
        if (quick.Record(projectName, id) is not { } record) return Results.NotFound();
        if (!Allowed(context, record.Project, record.Target)) return Denied();
        var name = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal user
            ? user.User.DisplayName : DeployEndpoints.Actor(context, record.Project).Id;
        if (string.IsNullOrWhiteSpace(name)) name = TaskCrudEndpoints.OperatorActor(context);
        var above = request?.Above ?? [];
        var saved = record.Target == QuickMarkTargets.Master && live.IsStudio(record.Project)
            ? master.Undo(quick, record.Project, record.CardKey, name, above)
            : releases.Undo(quick, record.Project, record.CardKey, name, above);
        if (saved is null) return Results.Conflict(new { message = "The live version changed. Review the current list before confirming Undo again." });
        return saved.State == QuickChangeStates.TakenBack ? Results.Ok(saved) : Results.Accepted(value: saved);
    }

    private static IResult Read(HttpContext context, string projectName, DeployService deploy, QuickChangeService quick, QuickChangeLiveVersion version)
    {
        if (deploy.ResolveDeploySettingsProject(projectName) is not { } project || deploy.DeploySettings(project) is not { } settings)
            return Results.NotFound();
        var allowed = new[] { QuickMarkTargets.Beta, QuickMarkTargets.Master }
            .Where(target => Allowed(context, project, target)).ToArray();
        if (allowed.Length == 0)
            return Results.Ok(new { project, targets = Array.Empty<string>(), cards = Array.Empty<string>(), changes = Array.Empty<string>() });
        var targets = allowed.Where(target => settings.QuickChanges == QuickChangeModes.BetaAndMaster
            || settings.QuickChanges == QuickChangeModes.Beta && target == QuickMarkTargets.Beta)
            .Select(target => new { target, note = Problem(quick, project, settings, target) }).ToArray();
        var records = quick.Records(project)!.Where(record => allowed.Contains(record.Target)).ToArray();
        var cards = quick.MarkedCards(project).Where(card => allowed.Contains(card.Quick!.Target))
            .Select(card => new { key = QuickChangeService.KeyOf(card), card.Title, card.State, card.Quick });
        var live = records.Where(record => record.State is QuickChangeStates.Live or QuickChangeStates.Tested)
            .Select(record => record.Target).Distinct().ToDictionary(target => target, target => version.Read(project, target));
        var changes = records.Select(record =>
        {
            var stack = record.State is QuickChangeStates.Live or QuickChangeStates.Tested
                ? QuickRollback.Affected(record, records) : [];
            var current = QuickRollback.ContainsTip(stack, live.GetValueOrDefault(record.Target));
            return new { record, current, above = stack.Skip(1).Select(item => item.Record.CardKey) };
        });
        return Results.Ok(new { project, settings.QuickChanges, settings.QuickChangesNote, targets, cards, changes });
    }
}
