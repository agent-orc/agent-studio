using System.Text.RegularExpressions;

namespace AgentStudio.CliHosting;

/// <summary>Answers Claude's startup trust dialog in the directory chosen by the caller.</summary>
internal static class ClaudeFolderTrust
{
    internal static readonly Regex Prompt = new(
        @"trust\s*this\s*folder\?|Quick\s*safety\s*check|do\s*you\s*want\s*to\s*proceed",
        RegexOptions.IgnoreCase);
    private static readonly Regex NumberedYes = new(
        @"1\.\s*Yes,?\s*(?:I\s*trust\s*this\s*folder|proceed)", RegexOptions.IgnoreCase);
    private static readonly Regex SelectedNo = new(
        @"[❯>]\s*No,\s*exit", RegexOptions.IgnoreCase);
    private static readonly Regex SelectedYes = new(
        @"[❯>]\s*Yes,?\s*I\s*trust\s*this\s*folder", RegexOptions.IgnoreCase);
    private static readonly Regex Yes = new(
        @"Yes,?\s*I\s*trust\s*this\s*folder", RegexOptions.IgnoreCase);

    // Claude 2.1.305 redraws only the two marker cells after Down. The
    // recorded sequence erases the old marker, then draws it one row below.
    private static readonly Regex AdjacentOptions = new(
        @"[❯>]\s*No,\s*exit[^\S\r\n]*[\r\n]+[^\S\r\n]*Yes,?\s*I\s*trust\s*this\s*folder",
        RegexOptions.IgnoreCase);
    private static readonly Regex DownMarkerRedraw = new(
        @" \r\x1b\[1C\x1b\[1B❯");
    private static readonly Regex Ansi = new(
        @"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[()][A-Za-z0-9]");

    internal static async Task<bool> AcceptAsync(
        Func<string> snapshot, Action clear, Func<string, CancellationToken, Task> send,
        Func<int?> exitCode, CancellationToken ct, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        bool sawPrompt = false;
        bool moved = false;
        bool adjacentOptions = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfExited(exitCode());
            var raw = snapshot();
            var screen = Ansi.Replace(raw, "");
            sawPrompt |= Prompt.IsMatch(screen);
            if (sawPrompt)
            {
                if (!moved && NumberedYes.IsMatch(screen))
                {
                    clear();
                    await send("1\r", ct);
                    return true;
                }

                // The PTY buffer contains a transcript. After moving, only a fresh
                // selection marker is evidence that the trust option is selected.
                if (!SelectedNo.IsMatch(screen) && (SelectedYes.IsMatch(screen)
                    || (moved && adjacentOptions && DownMarkerRedraw.IsMatch(raw))))
                {
                    clear();
                    await send("\r", ct);
                    return true;
                }
                if (!moved && SelectedNo.IsMatch(screen) && Yes.IsMatch(screen))
                {
                    adjacentOptions = AdjacentOptions.IsMatch(screen);
                    clear();
                    await send("\x1b[B", ct);
                    moved = true;
                    deadline = Environment.TickCount64 + timeoutMs;
                }
            }

            if (Environment.TickCount64 >= deadline)
            {
                if (sawPrompt)
                    throw new ClaudeStartupException("Claude folder trust selection could not be confirmed.");
                return false;
            }
            await Task.Delay(100, ct);
        }
    }

    internal static void ThrowIfExited(int? exitCode)
    {
        if (exitCode is { } code)
            throw new ClaudeStartupException($"Claude CLI exited before the requested panel appeared (exit code {code}).");
    }
}

internal sealed class ClaudeStartupException(string message) : Exception(message);
