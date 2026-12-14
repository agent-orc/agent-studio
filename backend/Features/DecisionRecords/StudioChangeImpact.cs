namespace AgentStudio.DecisionRecords;

/// <summary>Who or what uses an object: a team member, team template, pipeline step, relation, goal or decision right.</summary>
public sealed record StudioChangeUser(string Kind, string Id, string Label, string? Detail = null, DateTime? LastReadUtc = null);

/// <summary>
/// A team relation or decision right the change would leave without a holder: <c>Holder</c> leaves,
/// <c>Subject</c> is the member that loses it, or the decision kind of a right.
/// </summary>
public sealed record StudioChangeRelation(string Kind, string Holder, string Subject, string Team, string Text);

/// <summary>An open card the team member claimed (<c>claimed</c>) or that waits on it (<c>waiting</c>).</summary>
public sealed record StudioChangeCard(string Project, string Key, string Title, string State, string Reason);

/// <summary>An open decision record. It finishes on the version it started with (E33).</summary>
public sealed record StudioChangeDecision(string Id, string Question, DateTime AtUtc);

/// <summary>Weekly cost before and after the change, and what the figure rests on.</summary>
public sealed record StudioChangeCost(decimal BeforeUsd, decimal AfterUsd, string Basis);

/// <summary>A fixed-limit violation from the existing team checks. Only these block saving (E55).</summary>
public sealed record StudioChangeLimit(string Code, string Message, IReadOnlyList<string> MemberIds);

/// <summary>
/// The consequences of a watched change shown before it is saved (owner decision E55, AGT-4977).
/// The save stores the preview it showed on its change record as <c>consequencesShown</c>.
/// </summary>
public sealed record StudioChangePreview(string Id, string Kind, string ObjectId, string? Action, DateTime AtUtc,
    IReadOnlyList<StudioChangeUser> UsedBy, IReadOnlyList<StudioChangeRelation> UnheldRelations,
    IReadOnlyList<StudioChangeCard> OpenCards, IReadOnlyList<StudioChangeDecision> RunningDecisions,
    StudioChangeCost? WeeklyCost, IReadOnlyList<StudioChangeLimit> Violations)
{
    /// <summary>Lists longer than this are cut; the stored preview stays small.</summary>
    internal const int MaxRows = 50;

    /// <summary>A retirement's possible successors: serving members of the same Agent role in its team (AGT-4984).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StudioChangeUser>? Successors { get; init; }

    public bool Blocked => Violations.Count > 0;
}

/// <summary>
/// The preview a save request names in its <c>X-Change-Preview</c> header. The version store
/// attaches it to the change record of the object the preview is about, whichever save path
/// writes the new version.
/// </summary>
public static class StudioChangePreviewScope
{
    public const string Header = "X-Change-Preview";
    private static readonly AsyncLocal<string?> Shown = new();

    /// <summary>A shown preview is attached when it is younger than this.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    internal static string? Current => Shown.Value;

    internal static IDisposable Enter(string? previewId)
    {
        var previous = Shown.Value;
        Shown.Value = string.IsNullOrWhiteSpace(previewId) ? null : previewId.Trim();
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Shown.Value = previous;
    }

    internal static IApplicationBuilder UseChangePreviewHeader(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var header = context.Request.Headers[Header].FirstOrDefault();
            // A preview id is 32 hex characters; anything else names no preview.
            if (header is not { Length: > 0 and <= 64 })
            {
                await next(context);
                return;
            }
            using (Enter(header)) await next(context);
        });
}
