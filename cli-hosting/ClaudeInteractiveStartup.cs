using System.Text.RegularExpressions;

namespace AgentStudio.CliHosting;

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

    internal static bool CanSendCommand(string screen)
        => !ClaudeFolderTrust.Prompt.IsMatch(screen) && !Theme.IsMatch(screen)
            && !Upsell.IsMatch(screen) && !OtherDialog.IsMatch(screen);
}
