using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Limits a clean repeat to the classes that produced the original red test results.</summary>
internal static partial class ReviewTargetedRerunPolicy
{
    internal static ReviewCommandDto Select(
        ReviewCommandDto command, IReadOnlyList<string> failures, string output = "", string? signal = null, bool exactTest = false)
    {
        if (signal is not null || ReviewTestFailureAttribution.TestHostAborted(output)
            || InterruptedRun().IsMatch(TestConsoleOutput.StripAnsi(output))) return command;
        var names = failures
            .Select(name => name.Split('(', 2)[0])
            .ToArray();
        if (failures.Count is 0 or > 10 || names.Any(name => !TestName().IsMatch(name)))
            return command;
        var classes = names
            .Select(name => name[..name.LastIndexOf('.')])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (classes.Length is 0 or > 5)
            return command;

        var classFilter = exactTest
            ? failures.Count == 1 ? ReviewRepeatFilterPolicy.ExactTestFilter(failures[0], allowTheoryRows: true) : null
            : ClassFilter(failures);
        if (classFilter is null) return command;
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && command.Arguments.FirstOrDefault() == "test")
        {
            var args = command.Arguments.ToList();
            var original = RemoveFilter(args);
            args.Add("--filter");
            args.Add(Combine(original, classFilter));
            return command with { Arguments = args };
        }

        if (Path.GetFileName(command.FileName) is not ("sh" or "bash" or "dash")) return command;
        var arguments = command.Arguments.ToArray();
        for (var index = 0; index + 1 < arguments.Length; index++)
        {
            if (arguments[index] is not ("-c" or "-lc")) continue;
            var shell = arguments[index + 1].Trim();
            if (!shell.StartsWith("dotnet test ", StringComparison.OrdinalIgnoreCase)
                || ShellWords.SimpleCommands(shell).Count != 1) return command;
            var filter = ShellFilter().Match(shell);
            var original = filter.Success ? filter.Groups["value"].Value.Trim('"', '\'') : null;
            if (original is not null && original.IndexOfAny(['"', '\'', '`', '$']) >= 0)
                return command;
            var rerun = filter.Success ? shell.Remove(filter.Index, filter.Length) : shell;
            arguments[index + 1] = rerun.TrimEnd() + $" --filter \"{Combine(original, classFilter)}\"";
            return command with { Arguments = arguments };
        }
        return command;
    }

    /// <summary>
    /// AGT-3650: <c>dotnet test</c> names a passed test only at normal console
    /// verbosity; its default prints the summary alone. A clean repeat asks
    /// for the names, so its output can show the failed tests passed. Any
    /// other command, or one that already chose a console logger, is returned
    /// unchanged.
    /// </summary>
    internal static ReviewCommandDto WithPassedTestNames(ReviewCommandDto command)
    {
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && command.Arguments.FirstOrDefault() == "test")
        {
            var hasConsoleLogger = command.Arguments.Zip(command.Arguments.Skip(1))
                .Any(pair => pair.First is "--logger" or "-l"
                    && pair.Second.StartsWith("console", StringComparison.OrdinalIgnoreCase));
            return hasConsoleLogger ? command
                : command with { Arguments = [.. command.Arguments, "--logger", NormalConsoleLogger] };
        }

        if (Path.GetFileName(command.FileName) is not ("sh" or "bash" or "dash")) return command;
        var arguments = command.Arguments.ToArray();
        for (var index = 0; index + 1 < arguments.Length; index++)
        {
            if (arguments[index] is not ("-c" or "-lc")) continue;
            var shell = arguments[index + 1].Trim();
            if (!shell.StartsWith("dotnet test ", StringComparison.OrdinalIgnoreCase)
                || ShellWords.SimpleCommands(shell).Count != 1 || ShellConsoleLogger().IsMatch(shell)) return command;
            arguments[index + 1] = shell.TrimEnd() + $" --logger \"{NormalConsoleLogger}\"";
            return command with { Arguments = arguments };
        }
        return command;
    }

    private const string NormalConsoleLogger = "console;verbosity=normal";

    internal static string? ClassFilter(IReadOnlyList<string> failures)
    {
        var names = failures.Select(name => name.Split('(', 2)[0]).ToArray();
        if (failures.Count is 0 or > 10 || names.Any(name => !TestName().IsMatch(name)))
            return null;
        var classes = names.Select(name => name[..name.LastIndexOf('.')])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return classes.Length is 0 or > 5 ? null
            : string.Join('|', classes.Select(name => $"FullyQualifiedName~{name}."));
    }

    internal static ReviewCommandDto? PrecedingBuild(ReviewPlanDto plan, ReviewCommandDto test)
        => plan.Commands.TakeWhile(command => command.StepId != test.StepId)
            .LastOrDefault(command => Path.GetFileName(command.FileName) is "dotnet" or "sh" or "bash" or "dash"
                && command.Arguments.Any(argument => argument.Contains("dotnet build", StringComparison.Ordinal)
                    || argument == "build"));

    internal static string? PassedTestName(string line)
        => PassedTest().Match(TestConsoleOutput.StripAnsi(line)) is { Success: true } match ? match.Groups["name"].Value : null;

    internal static IReadOnlyList<string> ObservedPassingFailures(
        string output, IReadOnlyList<string> failures)
    {
        var passed = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(PassedTestName)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        // The repeat receipt names methods, but each failed row must pass first.
        return failures.GroupBy(name => name.Split('(', 2)[0], StringComparer.Ordinal)
            .Where(method => method.All(passed.Contains))
            .Select(method => method.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string? RemoveFilter(List<string> arguments)
    {
        for (var index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] != "--filter") continue;
            var original = arguments[index + 1];
            arguments.RemoveRange(index, 2);
            return original;
        }
        return null;
    }

    private static string Combine(string? original, string classFilter)
        => string.IsNullOrWhiteSpace(original) ? classFilter : $"({original})&({classFilter})";

    [GeneratedRegex(@"^[A-Za-z0-9_.+`]+\.[A-Za-z0-9_+`]+$")]
    private static partial Regex TestName();

    [GeneratedRegex(@"\s(?:--logger|-l)\s+[""']?console", RegexOptions.IgnoreCase)]
    private static partial Regex ShellConsoleLogger();

    [GeneratedRegex(@"\s--filter\s+(?<value>""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ShellFilter();

    [GeneratedRegex(@"\b(?:blame.*hang|process.*killed)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InterruptedRun();

    [GeneratedRegex(@"^\s*Passed\s+(?<name>.+?)\s+\[[^\]]+\]\s*$")]
    private static partial Regex PassedTest();
}
