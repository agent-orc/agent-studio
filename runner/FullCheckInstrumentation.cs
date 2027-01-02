using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class FullCheckInstrumentation
{
    public static string Instrument(string command, string directory, string prefix, IDictionary<string, string?> environment)
    {
        if (FullCheckReport.IsFrontend(command))
            environment[FullCheckReport.FrontendVariable] = Path.Combine(directory, prefix + ".json");
        else if (FullCheckReport.SuiteFor(command) is not null && !command.Contains("--logger", StringComparison.Ordinal)
            && !command.Contains("--list-tests", StringComparison.Ordinal)
            && IsSingleCommand(command))
            return command + $" --logger 'console;verbosity=normal' --logger 'trx;LogFilePrefix={prefix}' --results-directory \"{directory.Replace('\\', '/')}\"";
        return command;
    }

    // A quoted test filter can contain & and |. Check for operators outside quotes
    // and decline ambiguous escapes and command substitutions.
    private static bool IsSingleCommand(string command)
        => command.IndexOfAny([';', '&', '|', '>', '<', '\n']) < 0
            || !command.Contains("$(", StringComparison.Ordinal)
                && Regex.IsMatch(command, """\A(?:[^;&|<>'"\\`\r\n]|'[^'\r\n]*'|"[^"\\`\r\n]*")+\z""",
                    RegexOptions.NonBacktracking);
}
