using System.Text.RegularExpressions;

namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>Run-time categories of the cycle-time run-time report.</summary>
public static class RunTimeCategories
{
    public const string Model = "model";
    public const string Build = "build";
    public const string Tests = "tests";
    public const string LintGuards = "lintGuards";
    public const string EndToEnd = "e2e";
    public const string Other = "other";
    /// <summary>Review preparation (<c>phase = preparation</c>); for coding runs the project-prepare step.</summary>
    public const string Preparation = "preparation";

    /// <summary>Check categories: every command in one of these is a check row.</summary>
    public static readonly IReadOnlyList<string> Checks = [Build, Tests, LintGuards, EndToEnd];

    /// <summary>Display and attribution order. When commands overlap, the earlier category owns the instant.</summary>
    public static readonly IReadOnlyList<string> All = [Build, Tests, LintGuards, EndToEnd, Other, Preparation, Model];

    public static string Label(string category) => category switch
    {
        Model => "Model",
        Build => "Build",
        Tests => "Tests",
        LintGuards => "Lint and guards",
        EndToEnd => "End-to-end",
        Other => "Other commands",
        Preparation => "Workspace preparation",
        _ => category,
    };
}

/// <summary>A classified shell command: its category and a stable check name.</summary>
public sealed record RunTimeCommandClass(string Category, string Name)
{
    public bool IsCheck => RunTimeCategories.Checks.Contains(Category);
}

/// <summary>
/// The one command classifier of the run-time report (see
/// <c>docs/concepts/cycle-time-stage-model.md</c>, "Run time"). An
/// <c>agent-check.sh</c> subcommand decides first; then <c>dotnet build|test</c>
/// and npm build, test, lint and end-to-end scripts; everything else is
/// <see cref="RunTimeCategories.Other"/>. Raise <see cref="Version"/> whenever
/// a rule changes so stored breakdowns can be recomputed by the backfill.
/// </summary>
public static partial class RunTimeClassifier
{
    public const int Version = 1;

    private static readonly IReadOnlyDictionary<string, string> AgentCheckCategories =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build"] = RunTimeCategories.Build,
            ["release-build"] = RunTimeCategories.Build,
            ["frontend-build"] = RunTimeCategories.Build,
            // verify builds the affected graph once and runs the required classes on it.
            ["verify"] = RunTimeCategories.Build,
            ["test"] = RunTimeCategories.Tests,
            ["frontend-specs"] = RunTimeCategories.Tests,
            ["frontend-lint"] = RunTimeCategories.LintGuards,
            ["guards"] = RunTimeCategories.LintGuards,
            ["frontend-e2e"] = RunTimeCategories.EndToEnd,
        };

    public static RunTimeCommandClass Classify(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new RunTimeCommandClass(RunTimeCategories.Other, "other");
        var text = command.Replace("\\\"", "\"", StringComparison.Ordinal);

        var agentCheck = AgentCheckPattern().Match(text);
        if (agentCheck.Success)
        {
            var sub = agentCheck.Groups["sub"].Value;
            return AgentCheckCategories.TryGetValue(sub, out var category)
                ? new RunTimeCommandClass(category, "agent-check " + sub)
                : new RunTimeCommandClass(RunTimeCategories.Other, "agent-check " + sub);
        }

        var dotnet = DotnetPattern().Match(text);
        if (dotnet.Success)
        {
            return dotnet.Groups["verb"].Value == "test"
                ? new RunTimeCommandClass(RunTimeCategories.Tests, "dotnet test")
                : new RunTimeCommandClass(RunTimeCategories.Build, "dotnet build");
        }

        if (PlaywrightPattern().IsMatch(text))
            return new RunTimeCommandClass(RunTimeCategories.EndToEnd, "playwright");

        var npm = NpmScriptPattern().Match(text);
        if (npm.Success)
        {
            var script = npm.Groups["script"].Value;
            var category = NpmCategory(script);
            if (category is not null) return new RunTimeCommandClass(category, "npm " + script);
        }

        if (NgPattern().Match(text) is { Success: true } ng)
        {
            return ng.Groups["verb"].Value switch
            {
                "build" => new RunTimeCommandClass(RunTimeCategories.Build, "ng build"),
                "test" => new RunTimeCommandClass(RunTimeCategories.Tests, "ng test"),
                _ => new RunTimeCommandClass(RunTimeCategories.LintGuards, "ng lint"),
            };
        }
        if (EslintPattern().IsMatch(text))
            return new RunTimeCommandClass(RunTimeCategories.LintGuards, "eslint");

        return new RunTimeCommandClass(RunTimeCategories.Other, "other");
    }

    /// <summary>
    /// A review command: an agent aspect is model time, the preparation phase
    /// is preparation, and every tool command goes through <see cref="Classify"/>.
    /// </summary>
    public static RunTimeCommandClass ClassifyReview(string? executionKind, string? phase, string? command)
    {
        if (TaskServer.Contracts.ReviewCommandKinds.IsAgent(executionKind))
            return new RunTimeCommandClass(RunTimeCategories.Model, "aspect");
        if (string.Equals(phase, "preparation", StringComparison.OrdinalIgnoreCase))
            return new RunTimeCommandClass(RunTimeCategories.Preparation, "preparation");
        return Classify(command);
    }

    private static string? NpmCategory(string script)
    {
        if (script.Contains("e2e", StringComparison.Ordinal)) return RunTimeCategories.EndToEnd;
        if (script.StartsWith("lint", StringComparison.Ordinal)) return RunTimeCategories.LintGuards;
        if (script.StartsWith("test", StringComparison.Ordinal) || script.StartsWith("spec", StringComparison.Ordinal))
            return RunTimeCategories.Tests;
        if (script.StartsWith("build", StringComparison.Ordinal)) return RunTimeCategories.Build;
        return null;
    }

    [GeneratedRegex(@"agent-check(?:\.sh|\.py)?(?:\s+--?[a-z][\w-]*)*\s+(?<sub>[a-z][a-z0-9-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex AgentCheckPattern();

    [GeneratedRegex(@"(?:^|[\s;&|('""/])dotnet\s+(?<verb>build|test|msbuild)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DotnetPattern();

    [GeneratedRegex(@"\bplaywright\s+test\b", RegexOptions.CultureInvariant)]
    private static partial Regex PlaywrightPattern();

    [GeneratedRegex(@"(?:\bnpm(?:\s+--?[\w-]+(?:[ =][^\s-][^\s]*)?)*\s+(?:run(?:-script)?\s+)?|npm-frontend\.sh\s+run\s+)(?<script>(?:build|test|lint|e2e|spec)[\w:.-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex NpmScriptPattern();

    [GeneratedRegex(@"(?:^|[\s;&|('""/])ng\s+(?<verb>build|test|lint)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NgPattern();

    [GeneratedRegex(@"(?:^|[\s;&|('""/])eslint\b", RegexOptions.CultureInvariant)]
    private static partial Regex EslintPattern();
}
