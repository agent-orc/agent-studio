using System.Text;

namespace AgentStudio.ChatSessions;

/// <summary>
/// Hides proposals (CH-7) and a question (CH-9) that follow an answer from its
/// live text deltas. A possible opening fence is held until it is
/// disambiguated, including when its text arrives across several deltas.
/// </summary>
internal sealed class ChatAnswerFilter
{
    private static readonly string[] HiddenFences = ["studio-action", "studio-question"];
    private readonly StringBuilder _linePrefix = new();
    private bool _inText;
    private bool _hide;

    /// <summary>The visible part of <paramref name="delta"/>.</summary>
    internal string Append(string delta)
    {
        var visible = new StringBuilder();
        foreach (var character in delta)
        {
            if (_hide) break;
            if (_inText)
            {
                visible.Append(character);
                if (character == '\n') _inText = false;
                continue;
            }

            _linePrefix.Append(character);
            var prefix = _linePrefix.ToString().TrimStart(' ', '\t').AsSpan();
            if (prefix.StartsWith("```", StringComparison.Ordinal))
            {
                prefix = prefix[3..].TrimStart(" \t".AsSpan());
                if (StartsWithHiddenFence(prefix))
                {
                    _hide = true;
                    break;
                }
                if (MayBecomeHiddenFence(prefix)) continue;
            }
            else if ("```".AsSpan().StartsWith(prefix, StringComparison.Ordinal)) continue;

            visible.Append(_linePrefix);
            _linePrefix.Clear();
            _inText = character != '\n';
        }
        return visible.ToString();
    }

    private static bool StartsWithHiddenFence(ReadOnlySpan<char> prefix)
    {
        foreach (var fence in HiddenFences)
            if (prefix.StartsWith(fence, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool MayBecomeHiddenFence(ReadOnlySpan<char> prefix)
    {
        foreach (var fence in HiddenFences)
            if (fence.AsSpan().StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }
}
