using System.Diagnostics;

namespace AgentRunner.Tests;

internal static class ExecutableScript
{
    public static void Write(string path, string script)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, script);
            return;
        }

        // A concurrent fork could inherit a writer in the test host and cause ETXTBSY.
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", path },
            UseShellExecute = false,
            RedirectStandardInput = true,
        };
        using var writer = Process.Start(start) ?? throw new InvalidOperationException("Could not start the script writer.");
        try
        {
            using var input = writer.StandardInput;
            input.Write(script);
        }
        finally
        {
            writer.WaitForExit();
        }

        if (writer.ExitCode != 0)
            throw new IOException($"Writing executable script '{path}' failed with exit code {writer.ExitCode}.");
    }
}
