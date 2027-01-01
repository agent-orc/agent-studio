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
        var (executable, arguments) = Invocation(command);
        if (executable is null || arguments.Any(OpaqueMarker().IsMatch)) return new(StepArea.Opaque);

        var script = executable is "sh" or "bash" or "dash" ? arguments.FirstOrDefault() : executable;
        if (script is not null && ScriptName().IsMatch(script))
        {
            var path = ScriptPath(command.WorkingSubdir, script);
            var content = path is null ? null : readScript?.Invoke(path);
            if (content is not null)
            {
                if (ReleaseBuildScript().IsMatch(content)) return new(StepArea.DotNetBuild);
                if (FrontendScript().IsMatch(content)) return new(StepArea.Node);
            }
            return new(StepArea.Opaque);
        }

        if (executable is "npm" or "npx" or "pnpm" or "yarn" or "node" or "ng" or "corepack")
            return new(StepArea.Node);
        if (executable != "dotnet" || arguments.FirstOrDefault() is not ("build" or "test" or "restore"))
            return new(StepArea.Opaque);
        if (arguments[0] == "test" && arguments.Contains("--no-build", StringComparer.Ordinal))
        {
            var project = arguments.Skip(1).FirstOrDefault(TestProject().IsMatch);
            if (project is null) return new(StepArea.Opaque);
            var key = (command.WorkingSubdir ?? "").Replace('\\', '/').Trim('/') + "|"
                + project.Replace('\\', '/').TrimStart('.', '/');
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

    /// <summary>
    /// Outputs required in a fresh checkout. Resolve honors explicit independence
    /// and falls back to serial order for old or invalid dependency marks.
    /// </summary>
    public static IReadOnlyList<ReviewCommandDto> PrerequisiteBuilds(ReviewPlanDto? plan, string stepId)
        => plan?.Commands.FirstOrDefault(command => command.StepId == stepId) is { } test
            ? PrerequisiteBuilds(plan, test) : [];

    public static IReadOnlyList<ReviewCommandDto> PrerequisiteBuilds(ReviewPlanDto plan, ReviewCommandDto test)
    {
        if (!IsTool(test)) return [];
        var noBuild = RequiresExternalBuild(test);
        var isTest = test.VerifyKind is { } kind
            ? kind == nameof(ProjectStageKind.Test)
            : noBuild || test.Aspect == "test" || test.Aspect == "build-tests"
                && test.CompareToBaseline && !ReviewBaselineModes.IsExitStatus(test.BaselineMode);
        if (!isTest) return [];

        var (executable, arguments) = Invocation(test);
        if (!noBuild && executable == "dotnet" && arguments.FirstOrDefault() == "test") return [];

        var dependencies = Resolve(plan.Commands);
        if (!dependencies.TryGetValue(test.StepId, out var earlier)) return [];
        var needed = earlier.ToHashSet(StringComparer.Ordinal);
        var builds = new List<ReviewCommandDto>();
        // Walk backwards so a marked build can itself require an earlier build.
        foreach (var command in plan.Commands.Reverse())
        {
            if (!needed.Contains(command.StepId) || !IsTool(command) || !IsBuild(command)) continue;
            builds.Add(command);
            needed.UnionWith(dependencies[command.StepId]);
        }
        builds.Reverse();
        return builds;
    }

    public static bool RequiresExternalBuild(ReviewCommandDto command)
        => command.Arguments.Any(argument => argument.Contains("--no-build", StringComparison.Ordinal));

    // Before VerifyKind, the planner encoded the distinction in the comparison
    // mode. Uncompared legacy steps used the literal dotnet build invocation.
    private static bool IsBuild(ReviewCommandDto command)
        => command.VerifyKind is { } kind ? kind == nameof(ProjectStageKind.Build)
            : command.Aspect == "build"
              || command.Aspect == "build-tests" && command.CompareToBaseline
                 && ReviewBaselineModes.IsExitStatus(command.BaselineMode)
              || Path.GetFileName(command.FileName) is "dotnet" or "sh" or "bash" or "dash"
                 && command.Arguments.Any(argument => argument.Contains("dotnet build", StringComparison.Ordinal)
                     || argument == "build");

    private static bool IsTool(ReviewCommandDto command) => !ReviewCommandKinds.IsAgent(command.ExecutionKind);

    // Classify only a whole, literal invocation. Operators or expansions
    // outside that grammar may read or write another toolchain's outputs.
    private static (string? Executable, IReadOnlyList<string> Arguments) Invocation(ReviewCommandDto command)
    {
        var name = Path.GetFileName(command.FileName);
        if (name is not ("sh" or "bash" or "dash"))
            return (Path.GetFileNameWithoutExtension(command.FileName), command.Arguments);
        if (command.Arguments is not ["-c" or "-lc", var shell])
            return (name, command.Arguments);

        var match = SimpleCommand().Match(shell);
        if (!match.Success) return (null, []);
        return (match.Groups["executable"].Value, match.Groups["argument"].Captures
            .Select(capture => capture.Value[0] is '\'' or '"' ? capture.Value[1..^1] : capture.Value)
            .ToArray());
    }

    private static string? ScriptPath(string? workingSubdir, string path)
    {
        if (Path.IsPathRooted(path) || path.Contains("..", StringComparison.Ordinal)) return null;
        var relative = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        var root = (workingSubdir ?? "").Replace('\\', '/').Trim('/');
        return root.Length == 0 ? relative : root + "/" + relative;
    }

    [GeneratedRegex("""\A[ \t]*(?<executable>[\w./-]+)(?:[ \t]+(?<argument>[\w./:=+,-]+|'[^'\r\n]*'|"[^"$`\\\r\n]*"))*[ \t]*\z""")]
    private static partial Regex SimpleCommand();

    [GeneratedRegex(@"\A[\w./-]+\.sh\z")]
    private static partial Regex ScriptName();

    // The full wrapper body must match. Allow comments, layout, and project
    // list changes without inferring the behavior of arbitrary shell scripts.
    [GeneratedRegex("""
        \A (?: [ \t]* (?: \# [^\r\n]* )? \r?\n )*
        set[ ]-euo[ ]pipefail\r?\n
        (?: [ \t]* (?: \# [^\r\n]* )? \r?\n )*
        for[ ]project[ ]in (?: [ \t]+ | [ \t]* \\ \r?\n [ \t]* )+
        [\w./-]+\.csproj (?: (?: [ \t]+ | [ \t]* \\ \r?\n [ \t]* )+ [\w./-]+\.csproj )*
        ;[ ]do\r?\n
        [ \t]* dotnet[ ]build[ ]"\$project"[ ]--configuration[ ]Release[ ]--no-restore(?:[ ]-p:UseSharedCompilation=false)?\r?\n
        done\s*\z
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking)]
    private static partial Regex ReleaseBuildScript();

    [GeneratedRegex("""
        \A (?: [ \t]* (?: \# [^\r\n]* )? \r?\n )*
        set[ ]-eu\r?\n[ \t\r\n]*
        repo_root=\$\(CDPATH=[ ]cd[ ]--[ ]"\$\(dirname[ ]--[ ]"\$0"\)/\.\."[ ]&&[ ]pwd\)\r?\n
        cd[ ]"\$repo_root/frontend"\r?\n
        exec[ ]corepack[ ]npm[ ]"\$@"\s*\z
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking)]
    private static partial Regex FrontendScript();

    [GeneratedRegex(@"(?<![\w-])(?:playwright|e2e|docker|podman|compose|publish)(?![\w])", RegexOptions.IgnoreCase)]
    private static partial Regex OpaqueMarker();

    [GeneratedRegex(@"\A[\w./\\-]+\.(?:csproj|fsproj|vbproj|slnx?|dll)\z", RegexOptions.IgnoreCase)]
    private static partial Regex TestProject();
}
