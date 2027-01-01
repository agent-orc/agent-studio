using AgentStudio.OrchestrationDecisions;
using AgentStudio.Operator;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

/// <param name="OwnerFacts"><c>ownerFacts</c> of <c>prepared.json</c>. An empty list means none.</param>
public sealed record StudioVersionQuestionRequest(string? Commit, string? LiveCommit, string? Version, string? Attempt, bool HoldFile,
    IReadOnlyList<StudioVersionOwnerFact?>? OwnerFacts, IReadOnlyList<StudioVersionSwitch?>? Switches);
public sealed record StudioVersionHoldRequest(bool? On, string? Reason = null);
public sealed record StudioVersionRefusalRequest(string? Reason = null);
public sealed record StudioVersionStartRequest(string? Commit);

/// <param name="Decision">Null while the deploy service has not asked about a version.</param>
/// <param name="CanWrite">The caller is the installation Owner.</param>
public sealed record StudioVersionResponse(StudioVersionSettingsResponse Settings, NextStudioVersionResponse? Next,
    StudioVersionStartDecision? Decision, bool CanWrite);

public sealed record StudioVersionSettingsResponse(StudioVersionHold Hold, IReadOnlyList<RefusedStudioVersion> Refused,
    int VersionsPerDay, int DistanceHours, string QuietFrom, string QuietUntil, string TimeZone)
{
    internal static StudioVersionSettingsResponse From(StudioVersionState state, TimeZoneInfo zone)
        => new(state.Hold, state.Refused, state.VersionsPerDay, state.DistanceHours,
            state.QuietFrom.ToString("HH':'mm"), state.QuietUntil.ToString("HH':'mm"), zone.Id);
}

/// <param name="OwnerFacts">What needs the Owner, also after the start by the Owner.</param>
/// <param name="Start">The start by the Owner for exactly this commit.</param>
public sealed record NextStudioVersionResponse(string Commit, string LiveCommit, string? Version, string? Attempt,
    IReadOnlyList<StudioVersionOwnerFact> OwnerFacts, IReadOnlyList<string>? Cards, string? CardsDetail,
    DateTimeOffset AskedAtUtc, StudioVersionOwnerStart? Start)
{
    internal static NextStudioVersionResponse From(NextStudioVersion next, IReadOnlyList<StudioVersionOwnerFact> ownerFacts,
        StudioVersionOwnerStart? start)
        => new(next.Question.Commit, next.Question.LiveCommit, next.Question.Version, next.Question.Attempt, ownerFacts,
            next.Cards, next.CardsDetail, next.AskedAtUtc, start?.Commit == next.Question.Commit ? start : null);
}

/// <summary>AGT-5537: hold, refused versions and start of new versions of Studio itself.</summary>
public static class StudioVersionStartEndpoints
{
    public const string Path = "/api/operations/studio-version";
    private const int MaxReason = 500;

    public static void MapStudioVersionStartEndpoints(this WebApplication app)
    {
        app.MapGet(Path, (HttpContext context, AccessSecurityStore security, StudioVersionService service)
            => Results.Ok(service.View(Actor(context, security).IsOwner)));

        // A POST, because the answer needs the cards of the version from Git. A question changes no setting.
        app.MapPost(Path + "/question", (StudioVersionQuestionRequest request, HttpContext context, StudioVersionService service) =>
        {
            if (!IsDeployService(context)) return DeployServiceRequired();
            if (Sha(request.Commit) is not { } commit || Sha(request.LiveCommit) is not { } live
                || request.OwnerFacts is not { } facts || request.Switches is not { } switches
                || facts.Any(fact => string.IsNullOrWhiteSpace(fact?.Rule) || string.IsNullOrWhiteSpace(fact.Subject))
                || switches.Any(item => string.IsNullOrWhiteSpace(item?.Id) || item.AtUtc == default))
                return Results.BadRequest(new
                {
                    error = "Send commit and liveCommit as full Git commit SHAs, ownerFacts as a list with rule and subject, "
                        + "and switches as a list with id and atUtc.",
                });
            return Results.Ok(service.Ask(new(commit, live, request.Version, request.Attempt, request.HoldFile,
                [.. facts.OfType<StudioVersionOwnerFact>()], [.. switches.OfType<StudioVersionSwitch>()])));
        });

        app.MapStudioVersionMessageEndpoints();

        app.MapPut(Path + "/hold", (StudioVersionHoldRequest request, HttpContext context, AccessSecurityStore security,
            StudioVersionService service) =>
        {
            var actor = Actor(context, security);
            // The deploy service sets the hold after two ways back. Only the Owner turns it off.
            if (!actor.IsOwner && !(request.On == true && IsDeployService(context))) return OwnerRequired();
            if (request.On is not { } on) return Results.BadRequest(new { error = "on must be true or false." });
            return Clean(request.Reason) is { Length: > MaxReason } ? ReasonTooLong()
                : Respond(service.SetHold(on, Clean(request.Reason), actor), service, actor);
        });

        app.MapPut(Path + "/refused/{commit}", (string commit, StudioVersionRefusalRequest? request, HttpContext context,
            AccessSecurityStore security, StudioVersionService service) =>
        {
            var actor = Actor(context, security);
            if (!actor.IsOwner) return OwnerRequired();
            if (Sha(commit) is not { } sha) return ShaRequired();
            return Clean(request?.Reason) is { Length: > MaxReason } ? ReasonTooLong()
                : Respond(service.Refuse(sha, Clean(request?.Reason), actor), service, actor);
        });

        app.MapDelete(Path + "/refused/{commit}", (string commit, HttpContext context, AccessSecurityStore security,
            StudioVersionService service) =>
        {
            var actor = Actor(context, security);
            if (!actor.IsOwner) return OwnerRequired();
            return Sha(commit) is { } sha ? Respond(service.TakeBackRefusal(sha, actor), service, actor) : ShaRequired();
        });

        app.MapPost(Path + "/start", (StudioVersionStartRequest request, HttpContext context, AccessSecurityStore security,
            StudioVersionService service) =>
        {
            var actor = Actor(context, security);
            if (!actor.IsOwner) return OwnerRequired();
            return Sha(request.Commit) is { } sha ? Respond(service.Start(sha, actor), service, actor) : ShaRequired();
        });
    }

    /// <summary>
    /// The credential that may close integration admission: a service account or an API token that
    /// operates the installation. Operator sessions and team members are not the deploy service.
    /// </summary>
    internal static bool IsDeployService(HttpContext context)
        => context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem]
                is ServiceAccountPrincipal { Operator: null, Origin: null or ServiceAccountOrigins.ApiToken }
            && context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            && access.Allows(IamPermissions.WorkspaceOperate, PermissionTarget.WorkspaceWide);

    private static StudioVersionActor Actor(HttpContext context, AccessSecurityStore security)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account)
            return new(account.ActorId, account.AccountName, IsOwner: false);
        var user = DeployApprovalAuthority.SignedInUser(context, security);
        var owner = DeployApprovalAuthority.Resolve(user, project: "", instancePromotion: true) is { ApprovalRole: "Owner" };
        return user is null ? new(OperatorEndpoints.Actor(context), null, IsOwner: false)
            : new(AgentStudio.Shared.TimelineActors.Human(user.Id), user.DisplayName, owner);
    }

    private static IResult Respond(DeployOutcome<StudioVersionState> outcome, StudioVersionService service, StudioVersionActor actor)
        => outcome.Kind switch
        {
            DeployOutcomeKind.Ok => Results.Ok(service.View(actor.IsOwner)),
            DeployOutcomeKind.NotFound => Results.NotFound(new { error = outcome.Error }),
            _ => Results.Conflict(new { error = outcome.Error }),
        };

    internal static string? Sha(string? value)
        => value is { Length: 40 } && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : null;

    internal static string? Clean(string? reason)
        => string.IsNullOrWhiteSpace(reason) ? null : CredentialRedactor.Redact(reason.Trim());

    internal static IResult DeployServiceRequired()
        => Results.Json(new { error = "deploy-service-required", message = "Only the deploy service can do this." }, statusCode: 403);

    private static IResult OwnerRequired()
        => Results.Json(new { error = "owner-required", message = "Only the installation Owner can change this." }, statusCode: 403);

    private static IResult ShaRequired() => Results.BadRequest(new { error = "The commit must be a full Git commit SHA." });

    private static IResult ReasonTooLong() => Results.BadRequest(new { error = $"The reason can have at most {MaxReason} characters." });
}
