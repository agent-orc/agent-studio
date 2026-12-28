using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentStudio.Operator;

/// <summary>What the phone shows, and the address in the app that a tap opens.</summary>
internal sealed record PushMessage(string Title, string Body, string Url)
{
    /// <summary>A message with this tag replaces the one before it on the phone.</summary>
    private const string Tag = "decide";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The format of Angular's SwPush, which the service worker shows without own code.</summary>
    internal byte[] ToPayload() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        notification = new
        {
            title = Title,
            body = Body,
            tag = Tag,
            data = new
            {
                onActionClick = new Dictionary<string, object>
                {
                    ["default"] = new { operation = "navigateLastFocusedOrOpen", url = Url },
                },
            },
        },
    }, Json);
}

/// <summary>The exact text of every push message (AGT-5446). At least one item is required.</summary>
internal static class PushMessageComposer
{
    internal const string ListUrl = "/#/m/decide";
    private const string AppName = "Agent Studio";
    private const int TitleLimit = 120;
    /// <summary>An encrypted message holds about 4,000 bytes; a longer address opens the list instead.</summary>
    private const int UrlLimit = 2_000;

    internal static readonly PushMessage Test = new(AppName, "Messages reach this phone.", ListUrl);

    internal static PushMessage Compose(IReadOnlyList<DecisionBriefItem> items, string mode)
    {
        var stuck = items.Count(item => item.Group == DecisionBriefGroups.Stuck);
        var questions = items.Count - stuck;
        if (mode == PushModes.Number) return new(AppName, NumberText(questions, stuck), ListUrl);
        if (items is [var only])
            return new(stuck == 1 ? "A card is stuck" : "A question waits for you",
                DecisionShortText.Cut(only.Title, TitleLimit), ItemUrl(only.OccurrenceId));
        return new($"{items.Count} things wait for you", Counts(questions, stuck), ListUrl);
    }

    private static string NumberText(int questions, int stuck) => (questions, stuck) switch
    {
        (1, 0) => "1 question waits for you",
        (_, 0) => $"{questions} questions wait for you",
        (0, 1) => "1 card is stuck",
        (0, _) => $"{stuck} cards are stuck",
        _ => Counts(questions, stuck),
    };

    private static string Counts(int questions, int stuck)
    {
        var parts = new List<string>();
        if (questions > 0) parts.Add(questions == 1 ? "1 question" : $"{questions} questions");
        if (stuck > 0) parts.Add(stuck == 1 ? "1 stuck card" : $"{stuck} stuck cards");
        return string.Join(", ", parts);
    }

    /// <summary>The address <c>mobileRoutePath</c> in the frontend builds, which uses <c>encodeURIComponent</c>.</summary>
    private static string ItemUrl(string occurrenceId)
    {
        var url = ListUrl + "/" + Uri.EscapeDataString(occurrenceId)
            .Replace("%21", "!").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")").Replace("%2A", "*");
        return url.Length <= UrlLimit ? url : ListUrl;
    }
}
