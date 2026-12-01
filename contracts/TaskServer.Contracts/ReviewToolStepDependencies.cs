using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Which tool steps of a review plan read the output of which earlier tool
/// steps (AGT-4654). The plan builder marks
/// <see cref="ReviewCommandDto.DependsOn"/> with this policy, and the review
/// executor reads the marks back through <see cref="Resolve"/> to run steps
/// without a data dependency at the same time inside the attempt's slot.
/// <para>
/// Research card AGT-4644 measured 15.3 of 18.1 minutes per review in tool
/// steps that ran strictly one after another, while the frontend build, the
/// lint and the test runs of different projects read nothing the .NET build
/// writes. The marks are conservative: a step is independent of an earlier
/// one only when both are positively classified and their toolchains cannot
/// share an output. Anything else keeps the serial order.
/// </para>
/// <list type="bullet">
/// <item>A .NET build (also <c>dotnet test</c> without <c>--no-build</c>, and
/// a script that only runs <c>dotnet build</c>) waits for every earlier .NET
/// step, because it rewrites the outputs they read.</item>
/// <item>A <c>dotnet test --no-build</c> waits for every earlier .NET build
/// and for earlier test runs of the same test project, which also makes those
/// runs candidates for one combined run.</item>
/// <item>Node steps (npm, npx, ng and similar, also through a wrapper script)
/// share <c>node_modules</c> and the build cache, so they keep their order
/// among themselves.</item>
/// <item>Every other step, and any step that mixes toolchains, starts a
/// container, publishes or runs end-to-end tests, is opaque: it waits for
/// every earlier step and every later step waits for it.</item>
/// </list>
/// </summary>
public static partial class ReviewToolStepDependencies
{
    public enum StepArea
    {
        Opaque,
        DotNetBuild,
        DotNetTest,
        Node,
    }

    /// <param name="TestProject">For <see cref="StepArea.DotNetTest"/>: the working directory and project path.</param>
    public sealed record StepClass(StepArea Area, string? TestProject = null);

    /// <summary>
    /// Returns <paramref name="commands"/> with <see cref="ReviewCommandDto.DependsOn"/>
    /// set on every tool step. A plan that already carries a mark, or holds
    /// fewer than two tool steps, is returned unchanged.
    /// </summary>
    /// <param name="readScript">
    /// Reads a repository-relative script path at the plan commit, or returns
    /// null. A step that calls a script is classified by the script's text; a
    /// script that cannot be read leaves the step opaque.
    /// </param>
    public static IReadOnlyList<ReviewCommandDto> Mark(
        IReadOnlyList<ReviewCommandDto> commands,
        Func<string, string?>? readScript = null)
    {
        var tools = commands.Where(IsTool).ToArray();
        if (tools.Length < 2 || tools.Any(command => command.DependsOn is not null)
            || tools.Select(command => command.StepId).Distinct(StringComparer.Ordinal).Count() != tools.Length)
            return commands;
        var classes = tools.Select(command => Classify(command, readScript)).ToArray();
        var marks = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        for (var index = 0; index < tools.Length; index++)
        {
            var dependsOn = new List<string>();
            for (var earlier = 0; earlier < index; earlier++)
                if (Depends(classes[index], classes[earlier]))
                    dependsOn.Add(tools[earlier].StepId);
            marks[tools[index].StepId] = dependsOn;
        }
        return commands.Select(command => IsTool(command)
            ? command with { DependsOn = marks[command.StepId] }
            : command).ToArray();
    }

    /// <summary>
    /// The predecessors of every tool step, by step id, in plan order. A step
    /// without a mark, or with a mark that names anything other than an
    /// earlier tool step, waits for every earlier tool step, which is the
    /// serial order every plan had before AGT-4654.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Resolve(IReadOnlyList<ReviewCommandDto> commands)
    {
        var tools = commands.Where(IsTool).ToArray();
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var unique = tools.Select(command => command.StepId).Distinct(StringComparer.Ordinal).Count() == tools.Length;
        var earlier = new List<string>();
        foreach (var command in tools)
        {
            var marked = unique && command.DependsOn is { } dependsOn
                && dependsOn.All(id => earlier.Contains(id, StringComparer.Ordinal));
            result[command.StepId] = marked
                ? command.DependsOn!.Distinct(StringComparer.Ordinal).ToArray()
                : earlier.ToArray();
            earlier.Add(command.StepId);
        }
        return result;
    }

    /// <summary>True when the plan carries a mark that lets at least two tool steps overlap.</summary>
    public static bool AllowsOverlap(IReadOnlyList<ReviewCommandDto> commands)
    {
        var resolved = Resolve(commands);
        var tools = commands.Where(IsTool).Select(command => command.StepId).ToArray();
        for (var index = 1; index < tools.Length; index++)
            if (resolved[tools[index]].Count < index) return true;
        return false;
    }

    public static StepClass Classify(ReviewCommandDto command, Func<string, string?>? readScript = null)
    {
        var invocation = Invocation(command);
        if (invocation is null) return new(StepArea.Opaque);
        var text = invocation;
        foreach (Match script in ScriptCall().Matches(invocation))
        {
            var path = ScriptPath(command.WorkingSubdir, script.Groups["path"].Value);
            var content = path is null ? null : readScript?.Invoke(path);
            if (content is null) return new(StepArea.Opaque);
            text += "\n" + content;
        }
        if (OpaqueMarker().IsMatch(text)) return new(StepArea.Opaque);

        var dotnet = DotNetVerb().Matches(text).Select(match => match.Groups["verb"].Value.ToLowerInvariant()).ToArray();
        var node = NodeTool().IsMatch(text);
        if (dotnet.Length > 0 && node) return new(StepArea.Opaque);
        if (node) return new(StepArea.Node);
        if (dotnet.Length == 0) return new(StepArea.Opaque);
        if (dotnet.Any(verb => verb is not ("build" or "test" or "restore"))) return new(StepArea.Opaque);
        if (dotnet is ["test"] && NoBuild().IsMatch(text))
        {
            var project = TestProject().Match(text);
            var key = (command.WorkingSubdir ?? "").Replace('\\', '/').Trim('/') + "|"
                + (project.Success ? project.Groups["project"].Value.Replace('\\', '/').TrimStart('.', '/') : "");
            return new(StepArea.DotNetTest, key);
        }
        return new(StepArea.DotNetBuild);
    }

    private static bool Depends(StepClass later, StepClass earlier)
        => later.Area == StepArea.Opaque || earlier.Area == StepArea.Opaque
           || (later.Area, earlier.Area) switch
           {
               (StepArea.DotNetBuild, StepArea.DotNetBuild or StepArea.DotNetTest) => true,
               (StepArea.DotNetTest, StepArea.DotNetBuild) => true,
               (StepArea.DotNetTest, StepArea.DotNetTest) => string.Equals(
                   later.TestProject, earlier.TestProject, StringComparison.Ordinal),
               (StepArea.Node, StepArea.Node) => true,
               _ => false,
           };

    private static bool IsTool(ReviewCommandDto command) => !ReviewCommandKinds.IsAgent(command.ExecutionKind);

    /// <summary>The command text a person would type: the shell script of <c>sh -c</c>, else the argv.</summary>
    private static string? Invocation(ReviewCommandDto command)
    {
        var name = Path.GetFileName(command.FileName);
        if (name is "sh" or "bash" or "dash")
        {
            for (var index = 0; index + 1 < command.Arguments.Count; index++)
                if (command.Arguments[index] is "-c" or "-lc") return command.Arguments[index + 1];
            // `bash script.sh args`: the script is the first argument.
            return command.Arguments.Count > 0 ? name + " " + string.Join(' ', command.Arguments) : null;
        }
        return Path.GetFileNameWithoutExtension(command.FileName) + " " + string.Join(' ', command.Arguments);
    }

    private static string? ScriptPath(string? workingSubdir, string path)
    {
        if (Path.IsPathRooted(path) || path.Contains("..", StringComparison.Ordinal)) return null;
        var relative = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        var root = (workingSubdir ?? "").Replace('\\', '/').Trim('/');
        return root.Length == 0 ? relative : root + "/" + relative;
    }

    // `bash scripts/x.sh`, `sh ./x.sh`, `./scripts/x.sh`, `scripts/x.sh`.
    [GeneratedRegex(@"(?:(?<![\w./-])(?:bash|sh|dash)\s+|(?<![\w./-]))(?<path>(?:\./)?[\w./-]*\.sh)(?![\w.-])")]
    private static partial Regex ScriptCall();

    [GeneratedRegex(@"(?<![\w./-])dotnet\s+(?<verb>[a-z][\w-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetVerb();

    [GeneratedRegex(@"(?<![\w-])(?:npm|npx|pnpm|yarn|node|ng|corepack)(?![\w])", RegexOptions.IgnoreCase)]
    private static partial Regex NodeTool();

    [GeneratedRegex(@"(?<![\w-])(?:playwright|e2e|docker|podman|compose|publish)(?![\w])", RegexOptions.IgnoreCase)]
    private static partial Regex OpaqueMarker();

    [GeneratedRegex(@"(?<![\w-])--no-build(?![\w-])")]
    private static partial Regex NoBuild();

    [GeneratedRegex(@"(?<![\w./-])dotnet\s+test\b.*?(?<project>[^\s""']+\.(?:csproj|fsproj|vbproj|slnx?|dll))(?![\w])",
        RegexOptions.IgnoreCase)]
    private static partial Regex TestProject();
}
