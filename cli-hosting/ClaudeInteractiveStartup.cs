using System.Text.RegularExpressions;

namespace AgentStudio.CliHosting;

internal enum ClaudeUsagePanelState { Absent, Loading, Failed, Numbers }

/// <summary>Screen patterns and waiting rules shared by the host quota reader and the Studio probe.</summary>
internal static class ClaudeInteractiveStartup
{
    internal static readonly Regex Ready = new(
        @"for\s*shortcuts|esc\s*to\s*interrupt|shift\+tab\s*to\s*cycle|←\s*for\s*agents",
        RegexOptions.IgnoreCase);
    internal static readonly Regex Theme = new(
        @"Choose\s*the\s*text\s*style|text\s*style\s*that\s*looks\s*best|match\s*terminal",
        RegexOptions.IgnoreCase);
    internal static readonly Regex Upsell = new(
        @"fullscreen\s*renderer|Flicker-?free|Try\s*the\s*new|What'?s\s*new|Not\s*now",
        RegexOptions.IgnoreCase);
    private static readonly Regex OtherDialog = new(
        @"Let'?s\s*get\s*started|Select\s*(?:a\s*)?login\s*method|enter\s*to\s*confirm",
        RegexOptions.IgnoreCase);
    private static readonly Regex ChoiceList = new(@"❯\s*\d+\.|^\s*>\s*\d+\.", RegexOptions.Multiline);
    // The input line is one row between two rules. A choice list has more rows.
    private static readonly Regex InputLine = new(@"─{20,}\s*❯[^\r\n]*\s*─{20,}");

    /// <summary>The usage panel or its tab line, with or without numbers.</summary>
    internal static readonly Regex UsagePanel = new(
        @"Current\s*session|Current\s*week|Settings\s*Status\s*Config\s*Usage\s*Stats",
        RegexOptions.IgnoreCase);
    private static readonly Regex UsageNumbers = new(@"\d\s*%\s*used", RegexOptions.IgnoreCase);
    private static readonly Regex UsageFailed = new(
        @"(?:Couldn.?t|Failed\s*to)\s*load\s*usage\s*data", RegexOptions.IgnoreCase);
    private static readonly Regex UsageLoading = new(
        @"(?:Loading|Refreshing)\s*usage", RegexOptions.IgnoreCase);
    private static readonly Regex RetryKey = new(
        @"(?<![A-Za-z])(?<key>enter|[A-Za-z])\s+to\s+retry", RegexOptions.IgnoreCase);

    private static readonly Regex Words = new(@"\p{L}{2,}");
    private static readonly Regex CloseHint = new(@"esc\s*to\s*(?:close|cancel)", RegexOptions.IgnoreCase);
    private static readonly Regex AccountData = new(
        @"@|account|organi[sz]ation|e-?mail|welcome|(?:logged|signed)\s*in\s*as"
        + @"|Claude\s*(?:Pro|Max|Team|Enterprise)|[/\\](?:home|Users)[/\\]"
        + @"|[0-9a-f]{8}-[0-9a-f]{4}|[A-Za-z0-9_-]{32,}",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// A dialog always blocks. News and offers block only while no input line or footer is
    /// visible, because the start screen can show them permanently.
    /// </summary>
    internal static bool CanSendCommand(string screen)
        => !ClaudeFolderTrust.Prompt.IsMatch(screen) && !Theme.IsMatch(screen)
            && !OtherDialog.IsMatch(screen) && !ChoiceList.IsMatch(screen)
            && (!Upsell.IsMatch(screen) || PromptVisible(screen));

    /// <summary>
    /// Decides on the output since the last key when it shows the prompt. Without that proof the
    /// rendered screen must be free of dialogs too: a dialog that ignored the key prints nothing.
    /// </summary>
    internal static bool CanSendCommand(string outputSinceKey, string screen)
        => CanSendCommand(outputSinceKey) && (PromptVisible(outputSinceKey) || CanSendCommand(screen));

    private static bool PromptVisible(string screen) => Ready.IsMatch(screen) || InputLine.IsMatch(screen);

    internal static ClaudeUsagePanelState PanelState(string screen)
        => UsageNumbers.IsMatch(screen) ? ClaudeUsagePanelState.Numbers
            : UsageFailed.IsMatch(screen) ? ClaudeUsagePanelState.Failed
            : UsageLoading.IsMatch(screen) ? ClaudeUsagePanelState.Loading
            : ClaudeUsagePanelState.Absent;

    /// <summary>The reason to report when the panel ended without numbers, or null when its text decides.</summary>
    internal static string? PanelFailure(ClaudeUsagePanelState state) => state switch
    {
        ClaudeUsagePanelState.Loading => "The usage panel was still loading.",
        ClaudeUsagePanelState.Failed => "The usage panel could not load its data.",
        _ => null
    };

    /// <summary>
    /// Waits after <c>/usage</c> until numbers or a load error are on the rendered screen. The
    /// tab line alone does not end the wait. A load error is retried once.
    /// </summary>
    internal static async Task<ClaudeUsagePanelState> WaitForUsageAsync(
        Func<string> screen, Func<string, CancellationToken, Task> send, Func<bool> ended,
        CancellationToken ct, int timeoutMs = 25_000)
    {
        static bool Settled(ClaudeUsagePanelState state)
            => state is ClaudeUsagePanelState.Numbers or ClaudeUsagePanelState.Failed;

        var state = await WaitForStateAsync(Settled, timeoutMs);
        if (state != ClaudeUsagePanelState.Failed || ended()) return state;

        if (RetryKey.Match(screen()) is { Success: true } retry)
        {
            var key = retry.Groups["key"].Value;
            await send(key.Length == 1 ? key : "\r", ct);
        }
        else
        {
            await send("\x1b", ct);
            await Task.Delay(500, ct);
            await send("/usage\r", ct);
        }
        // The old error stays visible until the CLI has handled the key.
        await WaitForStateAsync(next => next != ClaudeUsagePanelState.Failed, 2_000);
        return await WaitForStateAsync(Settled, timeoutMs);

        async Task<ClaudeUsagePanelState> WaitForStateAsync(Func<ClaudeUsagePanelState, bool> done, int limitMs)
        {
            var deadline = Environment.TickCount64 + limitMs;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Observe the end of the output before taking the final screen.
                var last = ended() || Environment.TickCount64 >= deadline;
                var current = PanelState(screen());
                if (last || done(current)) return current;
                await Task.Delay(100, ct);
            }
        }
    }

    /// <summary>
    /// The last text line of a screen for a log, at most 80 characters. Rules, spinners and the
    /// close hint are not text. Returns null when the line can hold account data.
    /// </summary>
    internal static string? LastTextLine(string screen)
    {
        var line = screen.Split('\r', '\n').LastOrDefault(row => Words.IsMatch(row) && !CloseHint.IsMatch(row));
        if (line is null || AccountData.IsMatch(line)) return null;
        line = Regex.Replace(line, @"\s+", " ").Trim();
        return line.Length <= 80 ? line : line[..80];
    }

    /// <summary>Adds the last text line to a log message when that line is safe to log.</summary>
    internal static string DescribeFailure(string reason, string screen)
        => LastTextLine(screen) is { } line ? $"{reason} Last screen line: \"{line}\"" : reason;
}
