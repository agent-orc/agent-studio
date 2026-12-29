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
            && command.IndexOfAny([';', '&', '|', '>', '<', '\n']) < 0)
            return command + $" --logger 'console;verbosity=normal' --logger 'trx;LogFilePrefix={prefix}' --results-directory \"{directory.Replace('\\', '/')}\"";
        return command;
    }
}
