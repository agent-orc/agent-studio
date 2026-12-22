using System.Text.RegularExpressions;

namespace AgentStudio.CliHosting;

/// <summary>Recognizes Claude's interactive prompt across permission modes.</summary>
internal static class ClaudeInteractivePrompt
{
    internal static readonly Regex Ready = new(
        @"for\s*shortcuts|esc\s*to\s*interrupt|shift\s*\+\s*tab\s*to\s*cycle|❯[ \t]*(?:Try\b|(?=[\r\n]|$))",
        RegexOptions.IgnoreCase);

    private static readonly Regex StartupDialog = new(
        @"trust\s*this\s*folder\?|Quick\s*safety\s*check|do\s*you\s*want\s*to\s*proceed|Choose\s*the\s*text\s*style|match\s*terminal|Let'?s\s*get\s*started|fullscreen\s*renderer|Flicker-?free|What'?s\s*new|Try\s*the\s*new|Not\s*now|Enter\s*to\s*confirm|Esc\s*to\s*cancel|Select\s*login\s*method",
        RegexOptions.IgnoreCase);

    internal static bool CanSendCommand(string snapshot)
    {
        // Snapshots include earlier screens. A ready prompt after a dialog
        // is evidence that it closed; without either marker, try the command.
        var dialogs = StartupDialog.Matches(snapshot);
        var ready = Ready.Matches(snapshot);
        return dialogs.Count == 0 || (ready.Count > 0 && ready[^1].Index > dialogs[^1].Index);
    }
}
