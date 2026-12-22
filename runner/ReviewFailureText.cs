namespace AgentRunner;

/// <summary>
/// AGT-5336: shortens an operator-facing failure text in the middle. The head
/// names the failing step and the tail usually holds the real cause, so both
/// stay, and a mark between them names how many characters were left out.
/// </summary>
internal static class ReviewFailureText
{
    internal static string Shorten(string text, int maximumLength)
    {
        if (text.Length <= maximumLength) return text;
        // The mark for the whole length is never shorter than the final mark,
        // so sizing with it keeps the result within the limit.
        var keep = Math.Max(0, maximumLength - Mark(text.Length).Length);
        var head = (keep + 1) / 2;
        var tail = keep - head;
        return text[..head] + Mark(text.Length - head - tail) + text[^tail..];
    }

    private static string Mark(int omitted) => $" … [truncated {omitted} chars] … ";
}
