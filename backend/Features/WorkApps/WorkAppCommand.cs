namespace AgentStudio.WorkApps;

/// <summary>
/// AGT-5177: the agent CLI of the work app format, run by the backend binary before the host
/// starts (<c>docs/guides/work-apps.md#validate</c>):
/// <c>--work-app validate &lt;file&gt;...</c> checks files with <see cref="WorkAppValidator"/>, and
/// <c>--work-app template &lt;file&gt;</c> writes the engine template to a new file.
/// Exit codes: 0 valid or written, 1 at least one file invalid, 2 usage or file error.
/// </summary>
public static class WorkAppCommand
{
    public const string Flag = "--work-app";
    internal const string TemplateResource = "WorkApps.Template.v1";

    private const string Usage =
        "Usage: --work-app validate <file>... | --work-app template <new-file>";

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        switch (args)
        {
            case ["validate", .. var files] when files.Length > 0:
                return Validate(files, output, error);
            case ["template", var target]:
                return WriteTemplate(target, output, error);
            default:
                error.WriteLine(Usage);
                return 2;
        }
    }

    private static int Validate(IEnumerable<string> files, TextWriter output, TextWriter error)
    {
        var exit = 0;
        foreach (var file in files)
        {
            string html;
            try
            {
                if (new FileInfo(file).Length > WorkAppValidator.MaxBytes * 2L)
                {
                    output.WriteLine($"FAIL {file}\n  error too-large: The file is far above {WorkAppValidator.MaxBytes} bytes.");
                    exit = Math.Max(exit, 1);
                    continue;
                }
                html = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException)
            {
                error.WriteLine($"Cannot read {file}: {ex.Message}");
                exit = 2;
                continue;
            }

            var result = WorkAppValidator.Validate(html);
            output.WriteLine($"{(result.Valid ? "OK" : "FAIL")} {file}");
            foreach (var issue in result.Errors) output.WriteLine($"  error {issue.Code}: {issue.Message}");
            foreach (var issue in result.Warnings) output.WriteLine($"  warning {issue.Code}: {issue.Message}");
            if (!result.Valid) exit = Math.Max(exit, 1);
        }
        return exit;
    }

    private static int WriteTemplate(string target, TextWriter output, TextWriter error)
    {
        var template = Template();
        if (template is null)
        {
            error.WriteLine("This installation carries no work app template.");
            return 2;
        }
        try
        {
            using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(template);
        }
        catch (IOException) when (File.Exists(target))
        {
            error.WriteLine($"{target} exists; the template is written only to a new file.");
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            error.WriteLine($"Cannot write {target}: {ex.Message}");
            return 2;
        }
        output.WriteLine($"Wrote work app engine {WorkAppValidator.SupportedEngine} template to {target}");
        return 0;
    }

    /// <summary>The engine template this installation ships (<c>docs/app/templates/work-app/</c>).</summary>
    public static string? Template()
    {
        using var stream = typeof(WorkAppCommand).Assembly.GetManifestResourceStream(TemplateResource);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
