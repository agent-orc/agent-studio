namespace AgentStudio.TaskServer.Contracts;

public static class TaskSummaryText
{
    public const int MaxLength = 1000;
    public const string TooLongCode = "summary-too-long";
    public const string TooLongMessage = "Summary must be at most 1,000 characters.";

    private const string Heading = "## Summary";

    public static bool IsTooLong(string? summary) => summary?.Length > MaxLength;

    public static string? Normalize(string? summary) => string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();

    public static bool StartsWithSection(string brief)
    {
        var text = brief.AsSpan().TrimStart();
        var endOfLine = text.IndexOfAny('\r', '\n');
        var firstLine = (endOfLine < 0 ? text : text[..endOfLine]).TrimEnd();
        return firstLine.SequenceEqual(Heading);
    }

    public static string PrependToLaunch(string prompt, string? summary) =>
        Normalize(summary) is { } text && !StartsWithSection(prompt)
            ? $"{Heading}\n\n{text}\n\n{prompt}"
            : prompt;
}
