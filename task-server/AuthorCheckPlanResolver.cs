using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static class AuthorCheckPlanResolver
{
    internal static AuthorCheckPlan Resolve(string path, AuthorCheckProfile profile, string name, AuthorCheckSelection selection)
    {
        var read = ReadApprovedDefinition(path, profile.PlanRevision);
        var commands = read.Commands;
        var limit = Math.Min(profile.TimeoutSeconds, AuthorCheckProtocol.DefaultExecutionSeconds);
        if (selection.TimeoutSeconds > limit)
            throw new ArgumentException($"Execution timeout exceeds the approved plan limit of {limit} seconds.");

        var steps = new List<AuthorCheckPlanStep> { new("prepare", "exec ./" + commands.Prepare) };
        switch (name)
        {
            case "build" when commands.Build.Count > 0:
                Add("build", commands.Build);
                break;
            case "test" when commands.Test.Count > 0:
                Add("build", commands.Build);
                Add("test", commands.Test);
                if (selection.TestClass is not null && !steps.Any(step => step.TestProject is not null))
                    throw new ArgumentException("The approved test plan has no supported exact test class adapter.");
                break;
            case "lint" when commands.Lint.Count > 0:
                Add("lint", commands.Lint);
                break;
            case "prepare":
                break;
            default:
                throw new ArgumentException($"The approved project plan does not define '{name}'.");
        }
        if (!SafePath(commands.Prepare) || steps.Count > AuthorCheckProtocol.MaxPlanSteps || steps.Any(step => step.Command.Length > 4096))
            throw Unavailable();
        return new(name, selection.ProfileDigest, selection.TimeoutSeconds ?? limit, steps, selection.TestClass);

        void Add(string kind, IReadOnlyList<string> declared)
        {
            for (var index = 0; index < declared.Count; index++)
            {
                var command = declared[index];
                var id = $"{kind}-{index + 1}";
                if (kind != "test" || selection.TestClass is null)
                    steps.Add(new(id, command));
                else if (TestAdapter(id, command) is { } adapter)
                    steps.Add(adapter);
            }
        }
    }

    private static AuthorCheckPlanStep? TestAdapter(string id, string command)
    {
        // Class selection supports the single-target VSTest project command.
        // Other test commands remain available in the unfiltered plan.
        var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args is not (["dotnet", "test", _, "--no-build"]
            or ["dotnet", "test", _, "--no-build", "--filter", "Category!=MachineBound"])
            || !SafePath(args[2]) || !args[2].EndsWith(".csproj", StringComparison.Ordinal))
            return null;
        return new(id, command, args[2], args.Length == 6 ? args[5] : null);
    }

    internal static bool SafePath(string path)
        => path.Split('/').All(part => part.Length > 0 && part is not ("." or "..")
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    private static ProjectExecutionDefinition ReadApprovedDefinition(string path, string? revision)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 256 * 1024)
            {
                // Bound concurrent growth as well as the initial file length.
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                if (file.ReadByte() == -1 && Convert.ToHexStringLower(SHA256.HashData(bytes)) == revision)
                {
                    var definition = ProjectDefinitionReader.Parse(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
                    if (definition.Definition is { } approved)
                        return approved;
                    throw new TaskServerConflictException("author-check-plan-unavailable",
                        ProjectDefinitionIssueText.InvalidReason(definition.Issues));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { }
        throw Unavailable();
    }

    private static TaskServerConflictException Unavailable()
        => new("author-check-plan-unavailable", "The approved author-check project definition is unavailable or invalid.");
}
