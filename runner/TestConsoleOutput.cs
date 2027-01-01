using System.Text.RegularExpressions;

namespace AgentRunner;

/// <summary>Plain text for test readers. Command artifacts keep the original streams.</summary>
internal static partial class TestConsoleOutput
{
    internal static string Read(ProcessResult result) => Read(result.StdOut, result.StdErr);

    internal static string Read(string stdout, string stderr) => StripAnsi(stdout + "\n" + stderr);

    internal static string StripAnsi(string text) => AnsiEscapeSequence().Replace(text, string.Empty);

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeSequence();
}
