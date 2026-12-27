using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Shared;

/// <summary>A row of the workspace feed whose text the list can shorten.</summary>
internal interface IFeedRow
{
    string? Project { get; }
    DateTime Ts { get; }
    string Topic { get; }
    string Summary { get; }
    string? Reasoning { get; }

    /// <summary>A copy with shortened text that names the full text it stands for.</summary>
    IFeedRow Shortened(string summary, string? reasoning, string textId);
}

/// <summary>
/// The text limits of the workspace feed list (AGT-5413). A shortened row says
/// so and carries the identity of its full text, because project, time and
/// topic alone can name more than one row.
/// </summary>
internal static class FeedText
{
    public const int SummaryLimit = 200;
    public const int ReasoningLimit = 240;

    public static T Shorten<T>(T row) where T : IFeedRow
    {
        var summary = Cut(row.Summary, SummaryLimit);
        var reasoning = Cut(row.Reasoning, ReasoningLimit);
        return ReferenceEquals(summary, row.Summary) && ReferenceEquals(reasoning, row.Reasoning)
            ? row
            : (T)row.Shortened(summary ?? "", reasoning, Identity(row));
    }

    public static string Identity(IFeedRow row)
        => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(row.Summary + "\n\0" + row.Reasoning)), 0, 8).ToLowerInvariant();

    /// <summary>At most <paramref name="limit"/> characters including the ellipsis, never half a surrogate pair.</summary>
    private static string? Cut(string? text, int limit)
    {
        if (text is null || text.Length <= limit) return text;
        var end = limit - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }
}
