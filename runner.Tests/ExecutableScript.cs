using System.Diagnostics;
using System.Text;

namespace AgentRunner.Tests;

/// <summary>
/// Creates files that a test starts afterwards. A child process writes them, because a concurrent
/// fork could inherit a writer in the test host and cause ETXTBSY.
/// </summary>
internal static class ExecutableScript
{
    public static void Write(string path, string script)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, script);
            return;
        }

        RunWriter(path, script, "cat > \"$1\" && chmod 700 \"$1\"", path);
    }

    /// <summary>Copies an existing program and keeps its file mode.</summary>
    public static void Copy(string source, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Copy(source, path);
            return;
        }

        RunWriter(path, "", "cp -p -- \"$1\" \"$2\"", source, path);
    }

    private static void RunWriter(string path, string input, string command, params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", command, "sh" },
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var writer = Process.Start(start) ?? throw new InvalidOperationException("Could not start the script writer.");
        try
        {
            using var stdin = writer.StandardInput;
            stdin.Write(input);
        }
        finally
        {
            writer.WaitForExit();
        }

        if (writer.ExitCode != 0)
            throw new IOException($"Writing executable file '{path}' failed with exit code {writer.ExitCode}.");
    }
}
