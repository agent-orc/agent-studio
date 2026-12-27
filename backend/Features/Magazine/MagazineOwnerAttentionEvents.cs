using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Diagnostics;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Magazine;

/// <summary>
/// One request for the owner that an article revision carries: the stable
/// item ID and the fingerprint of the item's normalized proposal. A change
/// to the headline, the score or the body leaves the ask unchanged.
/// </summary>
public sealed record MagazineOwnerAsk(string ItemId, string Fingerprint);

/// <summary>
/// The typed owner-attention event (ED-11): a revision at which at least one
/// validated <c>needsOwner</c> item first appeared, changed materially or
/// reopened after it was cleared. <see cref="Id"/> is
/// <c>scope/slug@revision</c>, so a replay of the same revision derives the
/// same identity. <see cref="Closure"/> records when a later revision
/// superseded the ask or cleared it; the article remains the authority.
/// </summary>
public sealed record MagazineOwnerAttentionEvent
{
    public required string Id { get; init; }
    public required string Scope { get; init; }
    public required string Slug { get; init; }
    public required int Revision { get; init; }
    public required DateTime At { get; init; }
    public required string Title { get; init; }
    public required string Kind { get; init; }
    /// <summary>The highest item importance of the cited revision.</summary>
    public int? Score { get; init; }
    public required IReadOnlyList<MagazineOwnerAsk> Asks { get; init; }
    /// <summary><c>first</c>, <c>changed</c> or <c>reopened</c>.</summary>
    public required string Reason { get; init; }
    public int? ClosedAtRevision { get; init; }
    /// <summary>Null while actionable; otherwise <c>superseded</c> or <c>cleared</c>.</summary>
    public string? Closure { get; init; }
}

/// <summary>
/// The owner-attention projection of one article, kept in its head and
/// advanced at each revision boundary. <see cref="ThroughRevision"/> makes the
/// fold idempotent: a revision at or below it changes nothing.
/// </summary>
public sealed record MagazineOwnerAttentionState
{
    public int ThroughRevision { get; init; }
    public IReadOnlyList<MagazineOwnerAsk> OpenAsks { get; init; } = [];
    /// <summary>The newest <see cref="MagazineOwnerAttention.MaxEventsPerArticle"/> events, oldest first.</summary>
    public IReadOnlyList<MagazineOwnerAttentionEvent> Events { get; init; } = [];
}

/// <summary>One article's owner-attention events with the head facts a reader needs.</summary>
public sealed record MagazineOwnerAttentionArticle(
    MagazineScope Scope, string Slug, int CurrentRevision, DateTime? ArchivedAt, MagazineOwnerAttentionState State);

/// <summary>Derives owner-attention events from revisions (ED-11).</summary>
public static class MagazineOwnerAttention
{
    public const int MaxEventsPerArticle = 20;
    public const string First = "first";
    public const string Changed = "changed";
    public const string Reopened = "reopened";
    public const string Superseded = "superseded";
    public const string Cleared = "cleared";

    public static readonly MagazineOwnerAttentionState Empty = new();

    /// <summary>Replays a revision history, oldest first, into its projection.</summary>
    public static MagazineOwnerAttentionState Rebuild(MagazineScope scope, string slug, IEnumerable<MagazineRevision> revisions)
        => revisions.OrderBy(revision => revision.Revision)
            .Aggregate(Empty, (state, revision) => Advance(state, scope, slug, revision));

    /// <summary>
    /// Applies one committed revision. An event is appended only when the
    /// revision carries an ask that was not open before: the first ask of the
    /// article, a new or materially changed ask, or an ask after a clearing.
    /// Removing one of several asks narrows the open set without an event.
    /// </summary>
    public static MagazineOwnerAttentionState Advance(
        MagazineOwnerAttentionState? previous, MagazineScope scope, string slug, MagazineRevision revision)
    {
        var state = previous ?? Empty;
        if (revision.Revision <= state.ThroughRevision) return state;

        var asks = AsksOf(revision.Items);
        var open = state.OpenAsks.ToHashSet();
        var events = state.Events.ToList();
        var hasNewAsk = asks.Any(ask => !open.Contains(ask));

        if ((asks.Count == 0 && open.Count > 0) || hasNewAsk)
            CloseLatest(events, revision.Revision, asks.Count == 0 ? Cleared : Superseded);

        if (hasNewAsk)
        {
            events.Add(new MagazineOwnerAttentionEvent
            {
                Id = $"{scope}/{slug}@{revision.Revision.ToString(CultureInfo.InvariantCulture)}",
                Scope = scope.ToString(),
                Slug = slug,
                Revision = revision.Revision,
                At = revision.At,
                Title = revision.Title,
                Kind = revision.Kind,
                Score = revision.Items.Count == 0 ? null : revision.Items.Max(item => item.Importance),
                Asks = asks,
                Reason = state.Events.Count == 0 ? First : open.Count == 0 ? Reopened : Changed,
            });
            if (events.Count > MaxEventsPerArticle) events.RemoveRange(0, events.Count - MaxEventsPerArticle);
        }

        return new MagazineOwnerAttentionState
        {
            ThroughRevision = revision.Revision,
            OpenAsks = asks,
            Events = events,
        };
    }

    /// <summary>The validated <c>needsOwner</c> items as asks, ordered by item ID.</summary>
    public static IReadOnlyList<MagazineOwnerAsk> AsksOf(IReadOnlyList<MagazineEditorialItem> items)
        => items.Where(item => item.NeedsOwner)
            .Select(item => new MagazineOwnerAsk(item.Id, Fingerprint(item.Proposal)))
            .OrderBy(ask => ask.ItemId, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// SHA-256 of the proposal after Unicode compatibility normalization, case
    /// folding, whitespace collapsing and trimming of closing punctuation, so
    /// a cosmetic correction keeps the fingerprint.
    /// </summary>
    public static string Fingerprint(string proposal)
    {
        var text = proposal.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd('.', '!', ';', ':', ',', ' ');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(collapsed)))[..32];
    }

    /// <summary>
    /// The reader-facing status of an event: <c>open</c> only for the latest
    /// unclosed event of an unarchived article.
    /// </summary>
    public static string Status(MagazineOwnerAttentionEvent evt, MagazineOwnerAttentionArticle article)
        => evt.Closure ?? (article.ArchivedAt is not null ? "archived" : "open");

    private static void CloseLatest(List<MagazineOwnerAttentionEvent> events, int revision, string closure)
    {
        var index = events.FindLastIndex(evt => evt.Closure is null);
        if (index >= 0) events[index] = events[index] with { ClosedAtRevision = revision, Closure = closure };
    }
}

/// <summary>The Magazine part of one owner-attention Feed row.</summary>
public sealed record MagazineOwnerAttentionLink(
    string EventId, string Scope, string Slug, int Revision, int CurrentRevision, string Title,
    int? Score, int OwnerItems, string Reason, string Status, int? ClosedAtRevision);

/// <summary>One owner-attention row in the shape of the workspace Feed entries.</summary>
public sealed record MagazineOwnerAttentionFeedEntry(
    string? Project, string? WatchPath, DateTime Ts, string Kind, string Topic, string Summary, string? Reasoning,
    MagazineOwnerAttentionLink Magazine) : IFeedRow
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Truncated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextId { get; init; }

    IFeedRow IFeedRow.Shortened(string summary, string? reasoning, string textId)
        => this with { Summary = summary, Reasoning = reasoning, Truncated = true, TextId = textId };
}

/// <summary>
/// Projects owner-attention events into the workspace Feed. Each scope is
/// authorized with the Magazine read rule before any of its titles or counts
/// is read, and the limit applies to the authorized rows only.
/// </summary>
public static class MagazineOwnerAttentionFeed
{
    public const string Topic = "magazine-owner-attention";
    public const int DefaultLimit = 100;

    public static IReadOnlyList<MagazineOwnerAttentionFeedEntry> Read(HttpContext context, MagazineStore store,
        ProjectRegistry projects, WorkspaceRegistry workspaces, int limit = DefaultLimit)
        => Read(store, projects, scope => MagazineAccess.Resolve(context, scope.ToString(), IamPermissions.MagazineRead,
            projects, workspaces), limit);

    internal static IReadOnlyList<MagazineOwnerAttentionFeedEntry> Read(MagazineStore store, ProjectRegistry projects,
        Func<MagazineScope, MagazineAccess.Resolution> authorize, int limit = DefaultLimit)
    {
        var rows = new List<MagazineOwnerAttentionFeedEntry>();
        foreach (var scope in store.Scopes())
        {
            var resolution = authorize(scope);
            // A folder whose id the registry canonicalizes differently is not
            // the store's own scope; skipping it keeps one row per event.
            if (resolution.Refusal is not null || resolution.Scope != scope) continue;
            var project = scope.Kind == MagazineScopeKind.Project ? projects.FindById(scope.Id!)?.DisplayName : null;
            IReadOnlyList<MagazineOwnerAttentionArticle> articles;
            try
            {
                articles = store.OwnerAttention(scope);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // One unreadable article folder must not take the whole Feed down.
                SilentCatch.Note(exception, "MagazineOwnerAttentionFeed: scope skipped");
                continue;
            }
            foreach (var article in articles)
                foreach (var evt in article.State.Events)
                    rows.Add(Row(project, article, evt));
        }
        return rows.OrderByDescending(row => row.Ts)
            .ThenBy(row => row.Magazine.EventId, StringComparer.Ordinal)
            .Take(Math.Max(0, limit))
            .ToArray();
    }

    private static MagazineOwnerAttentionFeedEntry Row(string? project, MagazineOwnerAttentionArticle article,
        MagazineOwnerAttentionEvent evt)
    {
        var status = MagazineOwnerAttention.Status(evt, article);
        var count = evt.Asks.Count;
        var items = count == 1 ? "1 owner item" : $"{count.ToString(CultureInfo.InvariantCulture)} owner items";
        var score = evt.Score is { } value ? $", score {value.ToString(CultureInfo.InvariantCulture)}" : "";
        var revision = evt.Revision.ToString(CultureInfo.InvariantCulture);
        var reasoning = status switch
        {
            "open" => $"{items}{score} in revision {revision}.",
            "archived" => $"{items}{score} in revision {revision}. The article is archived; no action is open.",
            MagazineOwnerAttention.Cleared => $"{items}{score} in revision {revision}. Revision {evt.ClosedAtRevision} cleared the request.",
            _ => $"{items}{score} in revision {revision}. Revision {evt.ClosedAtRevision} changed the request.",
        };
        var summary = status == "open"
            ? $"Owner attention: {evt.Title}"
            : $"Owner attention ({status}): {evt.Title}";
        return new MagazineOwnerAttentionFeedEntry(project, null, DateTime.SpecifyKind(evt.At, DateTimeKind.Utc),
            status == "open" ? "alert" : "observation", Topic, summary, reasoning,
            new MagazineOwnerAttentionLink(evt.Id, evt.Scope, evt.Slug, evt.Revision, article.CurrentRevision,
                evt.Title, evt.Score, count, evt.Reason, status, evt.ClosedAtRevision));
    }
}
