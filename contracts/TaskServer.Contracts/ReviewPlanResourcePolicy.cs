using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Canonical resource bounds for immutable review plans. Applying the limits
/// before a subject is stored keeps the executed command and its fenced
/// evidence identical while preventing one .NET review from occupying the
/// entire host.
/// <para>
/// AGT-2820 (2026-09-15): the cap now covers <c>dotnet build</c>, not only
/// <c>dotnet test</c>. Four parallel reviews each ran an uncapped
/// <c>dotnet build agent-taskboard.sln --no-restore</c>; the host carried 46
/// dotnet processes at load 38 on 12 cores and killed a run with exit 143,
/// while the test step immediately after was careful to pass
/// <c>-maxcpucount:2</c>. Capping the build deterministically was chosen over
/// admitting reviews against measured host load: the plan is frozen before an
/// executor claims it, so a load-derived cap would make the fenced command
/// depend on when it happened to be built, and the host's load is already a
/// separate admission gate (<c>ReviewSlotAdmissionPolicy</c>).
/// </para>
/// <para>
/// The same pass turns MSBuild node reuse off. A reused node outlives the build
/// that created it and is reparented to init when its review worker goes away:
/// 26 orphaned <c>/nodemode:1</c> nodes, the oldest idle for eight days, held
/// 2963 MB on one host. A review is a one-shot build; it has nothing to gain
/// from a persistent node pool.
/// </para>
/// <para>
/// AGT-2851: <c>dotnet test</c> also gets a normal-verbosity console logger. The
/// default console logger prints nothing between test classes, and a suite run
/// with only a few active xUnit collections can sit quiet for the whole
/// length of one long integration class; the review host's silence watchdog
/// then has no output to reset its clock against. Per-test progress lines give
/// the watchdog something real to watch, so it only fires on genuine silence.
/// </para>
/// <para>
/// AGT-4654: the frozen cap stays the plan's deterministic value, and the
/// executor rewrites only its number when the command starts
/// (<see cref="ForEnvelope"/>). The number is the share of the attempt's
/// test envelope that the step holds, so a build that runs alone uses every
/// core of the envelope and steps that run side by side split it. The
/// plan, its library digest and the evidence keep the frozen arguments.
/// </para>
/// </summary>
public static partial class ReviewPlanResourcePolicy
{
    public const int DefaultDotNetMaxCpuCount = 2;

    /// <summary>
    /// The arguments with every frozen <c>-maxcpucount:N</c> cap set to
    /// <paramref name="cores"/>; the same instance when there is none.
    /// </summary>
    public static IReadOnlyList<string> ForEnvelope(IReadOnlyList<string> arguments, int cores)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cores, 1);
        var replacement = $"-maxcpucount:{cores}";
        string[]? rewritten = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var value = FrozenCap().Replace(arguments[index], replacement);
            if (string.Equals(value, arguments[index], StringComparison.Ordinal)) continue;
            rewritten ??= arguments.ToArray();
            rewritten[index] = value;
        }
        return rewritten ?? arguments;
    }

    public static ReviewPlanDto Apply(
        ReviewPlanDto plan,
        int dotNetMaxCpuCount = DefaultDotNetMaxCpuCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dotNetMaxCpuCount, 1);
        var changed = false;
        var commands = plan.Commands.Select(command =>
        {
            var limited = Apply(command, dotNetMaxCpuCount);
            changed |= !ReferenceEquals(limited, command);
            return limited;
        }).ToArray();
        var preparation = (plan.Preparation ?? []).Select(command =>
        {
            var limited = Apply(command, dotNetMaxCpuCount);
            changed |= !ReferenceEquals(limited, command);
            return limited;
        }).ToArray();
        if (changed && plan.Commands.Any(command => command.LibraryStep is not null))
            throw new ArgumentException("A leased review-library plan cannot be modified by resource normalization.");
        return changed
            ? plan with { Commands = commands, Preparation = preparation }
            : plan;
    }

    private static ReviewPreparationCommandDto Apply(
        ReviewPreparationCommandDto command,
        int maxCpuCount)
    {
        if (!IsShell(command.FileName)) return command;
        var arguments = command.Arguments.ToArray();
        var changed = false;
        for (var index = 0; index + 1 < arguments.Length; index++)
        {
            if (arguments[index] is not ("-c" or "-lc")) continue;
            var limited = LimitShellCommand(arguments[index + 1], maxCpuCount);
            if (string.Equals(limited, arguments[index + 1], StringComparison.Ordinal)) continue;
            arguments[index + 1] = limited;
            changed = true;
        }
        return changed ? command with { Arguments = arguments } : command;
    }

    private static ReviewCommandDto Apply(ReviewCommandDto command, int maxCpuCount)
    {
        if (IsDotNet(command.FileName)
            && command.Arguments.FirstOrDefault() is { } verb
            && IsCappedVerb(verb))
        {
            var directArguments = LimitDirectArguments(command.Arguments, maxCpuCount);
            return command.Arguments.SequenceEqual(directArguments, StringComparer.Ordinal)
                ? command
                : command with { Arguments = directArguments };
        }

        if (!IsShell(command.FileName)) return command;
        var arguments = command.Arguments.ToArray();
        var changed = false;
        for (var index = 0; index + 1 < arguments.Length; index++)
        {
            if (arguments[index] is not ("-c" or "-lc")) continue;
            var limited = LimitShellCommand(arguments[index + 1], maxCpuCount);
            if (string.Equals(limited, arguments[index + 1], StringComparison.Ordinal)) continue;
            arguments[index + 1] = limited;
            changed = true;
        }
        return changed ? command with { Arguments = arguments } : command;
    }

    private static IReadOnlyList<string> LimitDirectArguments(
        IReadOnlyList<string> source,
        int maxCpuCount)
    {
        var isTest = string.Equals(source[0], "test", StringComparison.OrdinalIgnoreCase);
        var filtered = new List<string>(source.Count + 5) { source[0] };
        for (var index = 1; index < source.Count; index++)
        {
            var argument = source[index];
            if (MaxCpuArgument().IsMatch(argument)
                || NodeReuseArgument().IsMatch(argument)
                || TestCollectionParallelismArgument().IsMatch(argument))
                continue;
            if (argument is "--maxcpucount" or "-maxcpucount"
                && index + 1 < source.Count
                && int.TryParse(source[index + 1], out _))
            {
                index++;
                continue;
            }
            if (argument is "--logger" or "-logger" && index + 1 < source.Count)
            {
                index++;
                continue;
            }
            if (argument.StartsWith("--blame-hang-timeout=", StringComparison.OrdinalIgnoreCase))
                continue;
            if (argument == "--blame-hang-timeout" && index + 1 < source.Count)
            {
                index++;
                continue;
            }
            if (argument.StartsWith("--blame-hang-dump-type=", StringComparison.OrdinalIgnoreCase))
                continue;
            if (argument == "--blame-hang-dump-type" && index + 1 < source.Count)
            {
                index++;
                continue;
            }
            filtered.Add(argument);
        }
        filtered.InsertRange(1, LimitArguments(maxCpuCount, isTest));
        return filtered;
    }

    private static string LimitShellCommand(string shellCommand, int maxCpuCount)
    {
        if (!DotNetBuildOrTest().IsMatch(shellCommand)) return shellCommand;
        var limited = MaxCpuShellArgument().Replace(shellCommand, string.Empty);
        limited = NodeReuseShellArgument().Replace(limited, string.Empty);
        limited = TestCollectionParallelismShellArgument().Replace(limited, string.Empty);
        limited = LoggerShellArgument().Replace(limited, string.Empty);
        limited = BlameHangTimeoutShellArgument().Replace(limited, string.Empty);
        limited = BlameHangDumpTypeShellArgument().Replace(limited, string.Empty);
        limited = CollapseUnquotedHorizontalWhitespace(limited);
        return DotNetBuildOrTest().Replace(
            limited,
            match =>
            {
                var isTest = match.Value.EndsWith("test", StringComparison.OrdinalIgnoreCase);
                var arguments = LimitArguments(maxCpuCount, isTest).Select(QuoteForShell);
                return $"{match.Value} {string.Join(' ', arguments)}";
            });
    }

    /// <summary>
    /// The bounds, in one place so the shell form and the argv form cannot
    /// drift. The verbose logger is test-only;
    /// knobs; the CPU cap and the node-reuse switch apply to every MSBuild
    /// invocation a review makes.
    /// </summary>
    private static string[] LimitArguments(int maxCpuCount, bool isTest)
        => isTest
            ? [
                $"-maxcpucount:{maxCpuCount}", "-nodeReuse:false",
                .. TestLoggerArguments,
                "--blame-hang-timeout", "10m", "--blame-hang-dump-type", "none",
              ]
            : [$"-maxcpucount:{maxCpuCount}", "-nodeReuse:false"];

    /// <summary>
    /// The console logger feeds the review silence watchdog. The TRX logger
    /// gives every .NET review step complete per-test timings for its evidence
    /// summary. Both values contain semicolons, so shell commands quote them.
    /// </summary>
    private static readonly string[] TestLoggerArguments =
        ["--logger", "console;verbosity=normal", "--logger", "trx;LogFilePrefix=review-timing"];

    private static string QuoteForShell(string value)
        => value.IndexOfAny(ShellMetacharacters) >= 0
            ? $"\"{value.Replace("\"", "\\\"")}\""
            : value;

    private static readonly char[] ShellMetacharacters =
        [' ', '\t', ';', '|', '&', '<', '>', '(', ')', '$', '`', '"', '\''];

    private static bool IsCappedVerb(string verb)
        => string.Equals(verb, "test", StringComparison.OrdinalIgnoreCase)
           || string.Equals(verb, "build", StringComparison.OrdinalIgnoreCase);

    private static string CollapseUnquotedHorizontalWhitespace(string value)
    {
        var result = new StringBuilder(value.Length);
        var quote = '\0';
        var escaped = false;
        foreach (var current in value)
        {
            if (escaped)
            {
                result.Append(current);
                escaped = false;
                continue;
            }
            if (current == '\\' && quote != '\'')
            {
                result.Append(current);
                escaped = true;
                continue;
            }
            if (current is '\'' or '"')
            {
                if (quote == '\0') quote = current;
                else if (quote == current) quote = '\0';
                result.Append(current);
                continue;
            }
            if (quote == '\0' && current is ' ' or '\t')
            {
                if (result.Length > 0 && result[^1] is not (' ' or '\t'))
                    result.Append(' ');
                continue;
            }
            result.Append(current);
        }
        return result.ToString().Trim();
    }

    private static bool IsDotNet(string fileName)
        => string.Equals(
            Path.GetFileNameWithoutExtension(fileName),
            "dotnet",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsShell(string fileName)
        => Path.GetFileName(fileName) is "sh" or "bash" or "dash";

    [GeneratedRegex(@"^(?:-{1,2}maxcpucount|/maxcpucount|-[mM]):\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex MaxCpuArgument();

    [GeneratedRegex(@"^(?:-[pP]:|/[pP]:|--property:?)ParallelizeTestCollections=(?:true|false)$", RegexOptions.IgnoreCase)]
    private static partial Regex TestCollectionParallelismArgument();

    [GeneratedRegex(@"(?<![\w./-])dotnet\s+(?:test|build)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetBuildOrTest();

    [GeneratedRegex(@"^(?:-{1,2}nodeReuse|/nodeReuse):(?:true|false)$", RegexOptions.IgnoreCase)]
    private static partial Regex NodeReuseArgument();

    [GeneratedRegex(@"(?<!\S)(?:-{1,2}nodeReuse|/nodeReuse):(?:true|false)", RegexOptions.IgnoreCase)]
    private static partial Regex NodeReuseShellArgument();

    [GeneratedRegex(@"(?<!\S)(?:-{1,2}maxcpucount|/maxcpucount|-[mM])(?::\d+|\s+\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MaxCpuShellArgument();

    [GeneratedRegex(@"(?<!\S)(?:-[pP]:|/[pP]:|--property:?)ParallelizeTestCollections=(?:true|false)", RegexOptions.IgnoreCase)]
    private static partial Regex TestCollectionParallelismShellArgument();

    [GeneratedRegex(@"(?<!\S)(?:--logger|-logger)\s+(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex LoggerShellArgument();

    [GeneratedRegex(@"(?<!\S)--blame-hang-timeout(?:\s+|=)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BlameHangTimeoutShellArgument();

    [GeneratedRegex(@"(?<!\S)--blame-hang-dump-type(?:\s+|=)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BlameHangDumpTypeShellArgument();

    [GeneratedRegex(@"(?<!\S)-maxcpucount:\d+(?!\S)")]
    private static partial Regex FrozenCap();

}
