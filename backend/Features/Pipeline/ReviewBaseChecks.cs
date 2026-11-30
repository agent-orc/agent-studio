using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

/// <summary>Repository-owned fixed checks, narrowed from declared routine invocations.</summary>
internal static class ReviewBaseChecks
{
    internal const string InventoryPath = ".agent-studio/review-base.json";
    internal const string Scope = "review-base";
    internal const int ReaderVersion = 2;

    private sealed record Check(string Suite, string[] Paths, string? Category, string[]? Classes,
        string[]? RequiredClasses);

    internal sealed class InventorySnapshot(string content)
    {
        internal string Content { get; } = content;
        internal string Revision { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    internal static StagedVerifyPlan Apply(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedFiles, int readerVersion,
        InventorySnapshot? heldInventory)
    {
        var touchesDotNet = changedFiles is null || DotNetWorkPackagePlanner.TouchesDotNet(changedFiles);
        if (declared.Source != VerifyPlan.SourceProjectDefinition)
        {
            if (heldInventory is not null) throw new ReviewPlanInputUnconfirmedException();
            return selection;
        }
        if (heldInventory is null && !touchesDotNet) return selection;
        var inventory = heldInventory ?? ReadInventory(repositoryPath);
        if (inventory is null) return selection;
        CheckReaderContract(inventory, readerVersion);
        var checks = JsonSerializer.Deserialize<Check[]>(inventory.Content, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        }) ?? throw new InvalidDataException($"{InventoryPath} must contain an array.");
        if (changedFiles is null && !checks.Any(check => check.RequiredClasses is { Length: > 0 })) return selection;
        var read = ProjectDefinitionReader.ReadWorkspace(repositoryPath);
        if (!read.IsValid || read.Definition is not { } definition)
        {
            if (heldInventory is not null) throw new ReviewPlanInputUnconfirmedException();
            throw new InvalidDataException($"{InventoryPath} requires a valid project definition.");
        }
        var fixedFilters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var requiredClasses = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fixedClasses = new List<string>();
        foreach (var check in checks)
        {
            if (check.RequiredClasses?.Any(name => !SafeName(name) || !name.Contains('.')) == true)
                throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision,
                    "review-base:requiredclasses");
            var suite = definition.TestSuites.SingleOrDefault(suite => suite.Id == check.Suite
                && suite.Category == ProjectTestSuiteCategories.Routine
                && definition.Commands.Test.Contains(suite.Command));
            if (suite is null || !GateFlakyRerunPolicy.IsTargetableDotNetTest(suite.Command)
                || ProjectArgument.Matches(ExistingFilter.Replace(suite.Command, string.Empty)).Count != 1
                || check.Paths is not { Length: > 0 } || check.Paths.Any(prefix => !SafePath(prefix))
                || (check.Category is null && check.Classes is not { Length: > 0 }
                    && check.RequiredClasses is not { Length: > 0 })
                || (check.Category is not null && !SafeName(check.Category))
                || check.Classes?.Any(name => !SafeName(name)) == true)
                throw new InvalidDataException($"{InventoryPath}: invalid routine suite, paths or selectors for {check.Suite}.");
            if (!touchesDotNet || (changedFiles is not null && !changedFiles.Any(file => DotNetWorkPackagePlanner.TouchesDotNet([file])
                    && check.Paths.Any(prefix => prefix == "*" || ProjectTestSelectionPolicy.Matches(file, prefix)))))
                continue;
            if (!fixedFilters.TryGetValue(suite.Command, out var filters))
                fixedFilters[suite.Command] = filters = [];
            if (check.Category is not null) filters.Add($"Category={check.Category}");
            filters.AddRange((check.Classes ?? []).Select(name => $"FullyQualifiedName~{name}"));
            fixedClasses.AddRange(check.Classes ?? []);
            if (check.RequiredClasses is { Length: > 0 } names)
            {
                if (!requiredClasses.TryGetValue(suite.Command, out var required))
                    requiredClasses[suite.Command] = required = [];
                required.AddRange(names);
                fixedClasses.AddRange(names);
            }
        }
        if (fixedFilters.Count == 0) return selection;

        // Keep the required cases in a bounded invocation. Guards and affected
        // tests in the same invocation configuration exclude its cases.
        var guards = GuardFirstGatePlan.Apply(declared.Commands).Where(GuardFirstGatePlan.IsGuardStep).ToArray();
        var coverage = new List<(VerifyCommand Invocation, string Filter, string Exclusions, string[] RequiredClasses)>();
        var requiredCommands = new List<VerifyCommand>();
        var bounded = guards.Select(guard =>
        {
            var original = declared.Commands.First(command => command.Kind == VerifyCommandKind.Test
                && command.WorkingSubdir == guard.WorkingSubdir && command.Shell == guard.Shell
                && GuardFirstGatePlan.GuardCommand(command.Command) == guard.Command);
            var filters = (fixedFilters.GetValueOrDefault(original.Command) ?? []).Distinct(StringComparer.Ordinal);
            var names = (requiredClasses.GetValueOrDefault(original.Command) ?? [])
                .Distinct(StringComparer.Ordinal).ToArray();
            var requiredExclusions = names.Select(name => $"FullyQualifiedName!~{name}.").ToArray();
            if (names.Length > 0)
            {
                var included = string.Join('|', names.Select(name => $"FullyQualifiedName~{name}."));
                requiredCommands.Add(guard with
                {
                    Command = Narrow(original.Command, included),
                    TestScope = Scope,
                    SelectionReason = "fast review: required repository test classes",
                    RequiredTests = new($"({FilterExpression(original.Command)})&({included})", names),
                });
            }
            var exclusions = string.Join('&',
                new[] { "Category!=Guard", "FullyQualifiedName!~.Architecture." }
                    .Concat(filters.Select(filter => filter.Replace("=", "!=", StringComparison.Ordinal)
                        .Replace("~", "!~", StringComparison.Ordinal))).Concat(requiredExclusions));
            coverage.Add((original, FilterExpression(original.Command), exclusions, names));
            return guard with
            {
                Command = Narrow(original.Command, string.Join('|', new[] { GuardFirstGatePlan.GuardFilter }.Concat(filters)),
                    requiredExclusions),
                TestScope = Scope,
                SelectionReason = "fast review: applicable guards and repository fixed checks",
            };
        }).ToArray();
        if (heldInventory is not null && requiredClasses.Keys.Any(command => !coverage.Any(replacement =>
                replacement.Invocation.Command == command && replacement.RequiredClasses.Length > 0)))
            throw new ReviewPlanInputUnconfirmedException();
        var commands = selection.Commands.Where(command => command.Kind != VerifyCommandKind.Test).ToList();
        commands.AddRange(requiredCommands);
        commands.AddRange(bounded);
        foreach (var command in selection.Commands.Where(command => command.Kind == VerifyCommandKind.Test))
        {
            var replacements = coverage.Where(replacement =>
                    InvocationKey(replacement.Invocation) == InvocationKey(command)
                    && FilterIsCovered(command.Command, replacement.Filter)).ToArray();
            var exclusions = string.Join('&', replacements.Select(replacement => replacement.Exclusions).Distinct());
            // Only known whole-project filters qualify for deferral. A declared
            // command can itself select a class or trait slice.
            if ((GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                    && HasWholeProjectFilter(command.Command)
                    && declared.Commands.Any(full => full.Kind == VerifyCommandKind.Test && full.Command == command.Command
                        && InvocationKey(full) == InvocationKey(command)))
                || (exclusions.Length > 0 && (GuardFirstGatePlan.IsGuardStep(command) || command.TestScope == Scope
                    || replacements.Any(replacement => OnlyRequiredClasses(command.Command, replacement.Filter,
                        replacement.RequiredClasses))))) continue;
            // Remove cases only where the matching invocation runs their replacement.
            // Other projects, directories, build options and filters can select different cases.
            commands.Add(exclusions.Length > 0 && GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                ? command with { Command = Narrow(command.Command, exclusions) } : command);
        }
        var tests = commands.Where(command => command.Kind == VerifyCommandKind.Test).ToArray();
        var routines = definition.TestSuites.Where(suite => suite.Category == ProjectTestSuiteCategories.Routine)
            .ToDictionary(suite => suite.Id, suite => suite.Command, StringComparer.Ordinal);
        var candidates = tests.Select((command, index) => new TestSelectionCandidate(
            $"review-base-{index + 1}", command, [command.SelectionReason ?? "fast review: retained affected check"])).ToArray();
        return DeterministicTestScope.WithDigest(selection with
        {
            Commands = commands,
            Audit = selection.Audit with
            {
                FullSuiteRequired = false,
                Level = TestExecutionLevels.WorkPackage,
                Candidates = [.. selection.Audit.Candidates, .. candidates],
                SelectedCandidateIds = candidates.Select(candidate => candidate.Id).ToArray(),
                SelectedTestClasses = selection.Audit.SelectedTestClasses.Concat(fixedClasses).Distinct().ToArray(),
                SuiteCommands = routines,
                SelectedSuites = routines.Where(suite => tests.Any(test => test.Command == suite.Value))
                    .Select(suite => suite.Key).ToArray(),
                OmittedSuites = routines.Where(suite => !tests.Any(test => test.Command == suite.Value))
                    .Select(suite => suite.Key).ToArray(),
                SelectedCommands = tests.Select(TestSelectionPlanner.Describe).ToArray(),
                OmittedTestCommands = declared.Commands.Where(command => command.Kind == VerifyCommandKind.Test
                    && !tests.Any(test => test.Command == command.Command && test.WorkingSubdir == command.WorkingSubdir))
                    .Select(TestSelectionPlanner.Describe).ToArray(),
                Reasons = [.. selection.Audit.Reasons, .. requiredCommands.Concat(bounded)
                    .Select(command => command.SelectionReason + ": " + command.Command),
                    "Fixed checks are selected, not attempted; execution receipts supply attempted and missing evidence. Full routine suites remain post-merge obligations."],
            },
        });
    }

    internal static InventorySnapshot? TryReadInventory(string? repositoryPath)
    {
        if (repositoryPath is null) return null;
        try
        {
            return ReadInventory(repositoryPath);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A missing checkout or an unreadable inventory supplies no compatibility proof.
            return null;
        }
    }

    private static InventorySnapshot? ReadInventory(string repositoryPath)
    {
        var path = Path.Combine(repositoryPath, InventoryPath);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 64_000)
            throw new InvalidDataException($"{InventoryPath} exceeds 64000 bytes.");
        return new(File.ReadAllText(path));
    }

    private static void CheckReaderContract(InventorySnapshot inventory, int readerVersion)
    {
        using var document = JsonDocument.Parse(inventory.Content);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision, "review-base:inventory");
        foreach (var check in document.RootElement.EnumerateArray())
        {
            if (check.ValueKind != JsonValueKind.Object)
                throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision, "review-base:check");
            foreach (var member in check.EnumerateObject())
            {
                var name = member.Name.ToLowerInvariant();
                var minimumVersion = name switch
                {
                    "suite" or "paths" or "category" or "classes" => 1,
                    "requiredclasses" => 2,
                    _ => int.MaxValue,
                };
                if (minimumVersion == int.MaxValue || minimumVersion > readerVersion || !SupportsMemberShape(name, member.Value))
                    throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision,
                        $"review-base:{name}");
            }
        }
    }

    private static bool SupportsMemberShape(string name, JsonElement value)
        => value.ValueKind == JsonValueKind.Null || (name is "suite" or "category"
            ? value.ValueKind == JsonValueKind.String
            : value.ValueKind == JsonValueKind.Array
                && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String));

    private static (string, string, VerifyCommandShell) InvocationKey(VerifyCommand command)
        => (command.WorkingSubdir, ExistingFilter.Replace(command.Command, string.Empty).Trim(), command.Shell);

    private static bool SafeName(string name) => Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.CultureInvariant);

    private static bool SafePath(string path) => path == "*" || (!string.IsNullOrWhiteSpace(path)
        && !path.StartsWith('/') && !path.Contains('\\') && !path.Split('/').Contains("..")
        && Regex.IsMatch(path, @"^[A-Za-z0-9_./-]+$", RegexOptions.CultureInvariant));

    private static string Narrow(string command, string filter, string[]? exclusions = null)
        => $"{ExistingFilter.Replace(command, string.Empty).Trim()} --filter \"({FilterExpression(command)})&({filter})"
            + (exclusions is { Length: > 0 } ? "&" + string.Join('&', exclusions) : "") + "\"";

    internal static bool HasWholeProjectFilter(string command)
    {
        var filters = ExistingFilter.Matches(command);
        return filters.Count == 0 || (filters.Count == 1 && FilterExpression(command) == "Category!=MachineBound");
    }

    private static string FilterExpression(string command)
    {
        var match = ExistingFilter.Match(command);
        return match.Success ? match.Groups["value"].Value.Trim('"', '\'') : "Category!=MachineBound";
    }

    private static bool FilterIsCovered(string command, string replacementFilter)
    {
        if (!ExistingFilter.IsMatch(command)) return false;
        var selected = FilterExpression(command);
        // Recognize the selector's simple conjunction, not an arbitrary Boolean
        // expression. Unknown shapes keep their cases rather than assume coverage.
        return selected == replacementFilter || Regex.IsMatch(selected,
            @"\A\(" + Regex.Escape(replacementFilter) + @"\)&\([^()]+\)\z", RegexOptions.CultureInvariant);
    }

    private static bool OnlyRequiredClasses(string command, string baseline, string[] classes)
    {
        var filter = FilterExpression(command);
        var prefix = $"({baseline})&(";
        // A broader substring can select other classes in the same assembly.
        // Drop the slice only when every term matches a required predicate.
        return classes.Length > 0 && filter.StartsWith(prefix, StringComparison.Ordinal) && filter.EndsWith(')')
            && filter[prefix.Length..^1].Split('|').All(selector => classes.Any(name =>
                selector == $"FullyQualifiedName~{name}."));
    }

    private static readonly Regex ExistingFilter = new(
        @"\s--filter(?:\s+|=)(?<value>""[^""]*""|'[^']*'|\S+)", RegexOptions.CultureInvariant);

    private static readonly Regex ProjectArgument = new(
        @"(?:^|\s)(?:""[^""]+\.csproj""|'[^']+\.csproj'|[^\s""']+\.csproj)(?=\s|$)", RegexOptions.CultureInvariant);
}

internal sealed class ReviewPlanReaderIncompatibleException(
    int readerVersion, string inputRevision, string requiredCapability)
    : JsonException($"The Task Server review plan reader requires capability '{requiredCapability}' to read {ReviewBaseChecks.InventoryPath}.")
{
    internal string RequiredCapability => requiredCapability;

    internal AgentStudio.OrchestrationDecisions.ReviewPlanReaderHold ToHold(DateTime now)
        => new(readerVersion, inputRevision, requiredCapability, now);
}

internal sealed class ReviewPlanInputUnconfirmedException()
    : IOException("The review plan could not confirm enforcement of the current inventory.")
{
}
