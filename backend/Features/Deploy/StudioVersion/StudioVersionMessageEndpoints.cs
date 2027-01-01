using AgentStudio.Operator;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

public sealed record StudioVersionMessageContentRequest(string? Commit, string? LiveCommit);
public sealed record StudioVersionMessageRequest(string? Id, string? Event, string? Text, DateTimeOffset? AtUtc);
public sealed record StudioVersionSummaryRequest(string? Commit, string? Text);

/// <summary>What a message about a version can say. The deploy service writes the message, because Studio may be down then.</summary>
/// <param name="Summary">Text of the Release manager for exactly this commit.</param>
/// <param name="Cards">Null when the cards of the version cannot be read.</param>
public sealed record StudioVersionMessageContentResponse(string TimeZone, string? Summary,
    IReadOnlyList<StudioVersionMessageCardResponse>? Cards, StudioVersionMessageBackupResponse? Backup);

/// <param name="Text">The plain-language text of the card, or null without one.</param>
/// <param name="Repair">A bug or a chore. The message only counts these.</param>
public sealed record StudioVersionMessageCardResponse(string Title, string? Text, bool Repair);

/// <param name="Tested">The archive was opened and checked after it was written.</param>
public sealed record StudioVersionMessageBackupResponse(DateTimeOffset AtUtc, bool Tested);

/// <summary>AGT-5539: the messages of the deploy service about a new version of Studio.</summary>
public static class StudioVersionMessageEndpoints
{
    private const int MaxId = 200;
    private const int MaxText = 4_000;
    private const int MaxSummary = 500;
    private static readonly string[] Events = ["live", "waits-for-owner", "went-back"];

    public static void MapStudioVersionMessageEndpoints(this WebApplication app)
    {
        // A POST, because the answer needs the cards of the version from Git. It changes nothing.
        app.MapPost(StudioVersionStartEndpoints.Path + "/message-content", (StudioVersionMessageContentRequest request,
            HttpContext context, StudioVersionMessages messages) =>
        {
            if (!StudioVersionStartEndpoints.IsDeployService(context)) return StudioVersionStartEndpoints.DeployServiceRequired();
            return StudioVersionStartEndpoints.Sha(request.Commit) is { } commit
                && StudioVersionStartEndpoints.Sha(request.LiveCommit) is { } live
                    ? Results.Ok(messages.Content(commit, live))
                    : Results.BadRequest(new { error = "Send commit and liveCommit as full Git commit SHAs." });
        });

        app.MapPost(StudioVersionStartEndpoints.Path + "/messages", (StudioVersionMessageRequest request, HttpContext context,
            StudioVersionMessages messages) =>
        {
            if (!StudioVersionStartEndpoints.IsDeployService(context)) return StudioVersionStartEndpoints.DeployServiceRequired();
            if (request.Id is not { Length: > 0 and <= MaxId } id || !Events.Contains(request.Event)
                || request.Text?.Trim() is not { Length: > 0 and <= MaxText } text || request.AtUtc is not { } at)
                return Results.BadRequest(new
                {
                    error = $"Send id (at most {MaxId} characters), event ({string.Join(", ", Events)}), "
                        + $"text (at most {MaxText} characters) and atUtc.",
                });
            return messages.Accept(new(id, request.Event!, text, at)) ? Results.Ok(new { id })
                : Results.Json(new { error = "message-not-stored", message = "Studio could not store the message. Send it again." },
                    statusCode: 503);
        });

        // Beside the deploy records of a project, because the Release manager may write there.
        app.MapPost("/api/projects/{projectName}/deploy/version-summary", (string projectName, StudioVersionSummaryRequest request,
            HttpContext context, AccessSecurityStore security, InstanceDeployService instance, StudioVersionMessages messages) =>
        {
            if (!DeployRecordEndpoints.MayRecord(context, security)) return Results.StatusCode(403);
            if (!instance.IsSource(projectName)) return Results.NotFound(new { error = "This project is not the source of Studio." });
            if (StudioVersionStartEndpoints.Sha(request.Commit) is not { } commit
                || StudioVersionStartEndpoints.Clean(request.Text) is not { Length: <= MaxSummary } text)
                return Results.BadRequest(new { error = $"Send commit as a full Git commit SHA and a text of 1 to {MaxSummary} characters." });
            messages.Summarize(commit, text, OperatorEndpoints.Actor(context));
            return Results.Ok(new { commit, text });
        });
    }
}
