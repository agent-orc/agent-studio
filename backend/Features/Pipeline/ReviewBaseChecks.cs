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
    internal const string InventoryPath = RuntimeAssetContracts.ReviewPath;
    internal const string Scope = "review-base";
    internal const int ReaderVersion = 2;
    private const string SuiteFailure = "review-base:suite";

    internal sealed record Warning(string Message, bool Unreadable);

    private sealed record Check(string Suite, string[] Paths, string? Category, string[]? Classes,
        string[]? RequiredClasses)
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
    };

    private static Check[] Parse(string json, Action<string> warn)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var rows = document.RootElement;
        if (rows.ValueKind != JsonValueKind.Array)
        {
            RuntimeAssetContracts.Review.ValidateJsonObject(rows, "checks");
            if (!rows.TryGetProperty("checks", out rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"{InventoryPath} $.checks must be an array.");
        }
        var checks = rows.Deserialize<Check[]>(Options);
        if (checks is null || checks.Any(check => check is null))
            throw new InvalidDataException("Expected an array of check objects.");
        foreach (var check in checks)
        {
            if (check.Other is { Count: > 0 })
                warn($"Suite '{check.Suite}' ignores unknown fields {string.Join(", ", check.Other.Keys)}.");
            if (check.Paths is not { Length: > 0 } || check.Paths.Any(prefix => !SafePath(prefix))
                || (check.Category is null && check.Classes is not { Length: > 0 }
                    && check.RequiredClasses is not { Length: > 0 })
                || (check.Category is not null && !SafeName(check.Category))
                || check.Classes?.Any(name => !SafeName(name)) == true
                || check.RequiredClasses?.Any(name => !SafeName(name) || !name.Contains('.')) == true)
                throw new InvalidDataException($"Invalid paths or selectors for suite '{check.Suite}'.");
        }
        return checks;
    }

    private static ProjectTestSuite RoutineSuite(ProjectExecutionDefinition definition, Check check)
    {
        var suite = definition.TestSuites.FirstOrDefault(suite => suite.Id == check.Suite
            && suite.Category == ProjectTestSuiteCategories.Routine && definition.Commands.Test.Contains(suite.Command));
        if (suite is null || !GateFlakyRerunPolicy.IsTargetableDotNetTest(suite.Command)
            || ProjectArgument.Matches(ExistingFilter.Replace(suite.Command, string.Empty)).Count != 1)
            throw new InvalidDataException($"Invalid routine suite '{check.Suite}'.") { Data = { [SuiteFailure] = true } };
        return suite;
    }

    internal static void Inspect(string json, ProjectExecutionDefinition? definition, Action<string> warn)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 64_000)
            throw new InvalidDataException("Inventory exceeds 64000 bytes.");
        var checks = Parse(json, warn);
        if (definition is null) throw new InvalidDataException("A valid project definition is required.");
        foreach (var check in checks) RoutineSuite(definition, check);
    }

    /// <summary>The inventory bytes and the project definition that resolves its suites.</summary>
    internal sealed class InventorySnapshot(string repositoryPath, string content, string? definition)
    {
        private readonly Lazy<ProjectDefinitionReadResult?> _projectDefinition = new(() => definition is null
            ? null
            : ProjectDefinitionReader.ParseForRuntime(definition, ProjectDefinitionValidator.WorkspaceFiles(repositoryPath)));

        internal string Content { get; } = content;
        internal string Revision { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            definition is null ? content : content + "\0" + definition)));
        internal ProjectDefinitionReadResult? ProjectDefinition => _projectDefinition.Value;
    }

    internal static StagedVerifyPlan Apply(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedFiles, int readerVersion = ReaderVersion,
        InventorySnapshot? inventory = null, List<Warning>? diagnostics = null, bool resumingHold = false)
    {
        var touchesDotNet = changedFiles is null || DotNetWorkPackagePlanner.TouchesDotNet(changedFiles);
        if (inventory is null && !touchesDotNet) return selection;
        var warnings = new List<Warning>();
        void Warn(string detail) => warnings.Add(new(RepositoryReaderWarning.Describe(InventoryPath, detail), false));
        try
        {
            inventory ??= ReadInventory(repositoryPath);
            if (inventory is null) return PruneClassSelections(repositoryPath, selection);
            CheckReaderContract(inventory, readerVersion);
            var checks = Parse(inventory.Content, Warn);
            if (declared.Source != VerifyPlan.SourceProjectDefinition
                || inventory.ProjectDefinition is not { IsValid: true, Definition: { } definition })
            {
                if (checks.Any(check => check.RequiredClasses is { Length: > 0 }))
                    throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision,
                        "review-base:project-definition");
                throw new InvalidDataException($"{InventoryPath} requires a valid project definition.");
            }
            selection = Select(repositoryPath, declared, selection, changedFiles, checks, touchesDotNet, definition);
        }
        catch (Exception ex) when (ex is (JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            and not ReviewPlanReaderIncompatibleException and not ReviewPlanInputUnconfirmedException)
        {
            // A declared required check that this reader cannot resolve is a hold,
            // never a warning that drops the check from a green plan.
            if (inventory is not null && (resumingHold || DeclaresRequiredClasses(inventory)))
                throw new ReviewPlanReaderIncompatibleException(readerVersion, inventory.Revision,
                    ex.Data.Contains(SuiteFailure) ? SuiteFailure : "review-base:requiredclasses");
            selection = PruneClassSelections(repositoryPath, selection);
            warnings.Add(new(RepositoryReaderWarning.Describe(InventoryPath, $"Fixed check set unreadable. {ex.Message}"), true));
        }
        diagnostics?.AddRange(warnings);
        return warnings.Count == 0 ? selection : DeterministicTestScope.WithDigest(selection with
        {
            Audit = selection.Audit with { Reasons = [.. selection.Audit.Reasons, .. warnings.Select(warning => warning.Message)] },
        });
    }

    private static StagedVerifyPlan Select(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedFiles, Check[] checks, bool touchesDotNet,
        ProjectExecutionDefinition definition)
    {
        if (changedFiles is null && !checks.Any(check => check.RequiredClasses is { Length: > 0 })) return selection;
        var fixedFilters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var requiredClasses = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fixedClasses = new List<string>();
        foreach (var check in checks)
        {
            var suite = RoutineSuite(definition, check);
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
        if (fixedFilters.Count == 0) return PruneClassSelections(repositoryPath, selection);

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
        if (requiredClasses.Keys.Any(command => !coverage.Any(replacement =>
                replacement.Invocation.Command == command && replacement.RequiredClasses.Length > 0)))
            throw new InvalidDataException("A required routine suite has no matching verify command.")
                { Data = { [SuiteFailure] = true } };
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
            var pruned = PruneClassSelection(repositoryPath, command, selection.ReviewSources, exclusions);
            if (pruned is not null)
                commands.Add(exclusions.Length > 0 && GateFlakyRerunPolicy.IsTargetableDotNetTest(pruned.Command)
                    ? pruned with { Command = Narrow(pruned.Command, exclusions) } : pruned);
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
        // Suite resolution reads the definition, so a repaired definition is a new input revision.
        var content = File.ReadAllText(path);
        var definitionPath = Path.Combine(repositoryPath,
            ProjectPreparationPaths.Definition.Replace('/', Path.DirectorySeparatorChar));
        string? definition;
        try
        {
            definition = File.Exists(definitionPath) ? File.ReadAllText(definitionPath) : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // A readable inventory can still declare required tests when its definition is unavailable.
            definition = null;
        }
        return new(repositoryPath, content, definition);
    }

    private static bool DeclaresRequiredClasses(InventorySnapshot inventory)
    {
        try
        {
            using var document = JsonDocument.Parse(inventory.Content);
            var rows = document.RootElement;
            if (rows.ValueKind == JsonValueKind.Object && !rows.TryGetProperty("checks", out rows)) return false;
            return rows.ValueKind == JsonValueKind.Array && rows.EnumerateArray().Any(check =>
                check.ValueKind == JsonValueKind.Object && check.EnumerateObject().Any(member =>
                    member.Name.Equals("requiredClasses", StringComparison.OrdinalIgnoreCase)
                    && member.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    && !(member.Value.ValueKind == JsonValueKind.Array && member.Value.GetArrayLength() == 0)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void CheckReaderContract(InventorySnapshot inventory, int readerVersion)
    {
        using var document = JsonDocument.Parse(inventory.Content);
        var rows = document.RootElement;
        // The object form declares its own schema version and capabilities; Parse validates them.
        if (rows.ValueKind == JsonValueKind.Object
            && (!rows.TryGetProperty("checks", out rows) || rows.ValueKind != JsonValueKind.Array))
            return;
        // Other shapes and additive members are Parse's to warn about. A failure
        // there still holds when the inventory declares required classes.
        if (rows.ValueKind != JsonValueKind.Array) return;
        foreach (var check in rows.EnumerateArray().Where(check => check.ValueKind == JsonValueKind.Object))
        {
            foreach (var member in check.EnumerateObject())
            {
                var name = member.Name.ToLowerInvariant();
                if (name == "requiredclasses" && (readerVersion < 2 || !SupportsMemberShape(name, member.Value)))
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

    private static StagedVerifyPlan PruneClassSelections(string repositoryPath, StagedVerifyPlan selection)
    {
        if (selection.ReviewSources.Count == 0) return selection;
        var commands = selection.Commands.Select(command =>
                PruneClassSelection(repositoryPath, command, selection.ReviewSources, ""))
            .OfType<VerifyCommand>().ToArray();
        return commands.SequenceEqual(selection.Commands) ? selection : DeterministicTestScope.WithDigest(selection with
        {
            Commands = commands,
            Audit = selection.Audit with
            {
                SelectedCommands = commands.Where(command => command.Kind == VerifyCommandKind.Test)
                    .Select(TestSelectionPlanner.Describe).ToArray(),
            },
        });
    }

    private static VerifyCommand? PruneClassSelection(string repositoryPath, VerifyCommand command,
        IReadOnlyDictionary<string, IReadOnlyList<DotNetReviewSource>> inventories, string exclusions)
    {
        if (command.Kind != VerifyCommandKind.Test || command.RequiredTests is not null || inventories.Count == 0
            || !GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)) return command;
        var filter = ExistingFilter.Match(command.Command).Groups["value"];
        var slice = ClassSlice.Match(filter.Value.Trim('"', '\''));
        if (!slice.Success) return command;
        var path = TestProject(repositoryPath, command);
        if (path is null || !inventories.TryGetValue(path, out var sources) || sources.Count == 0) return command;

        var baseline = slice.Groups["baseline"].Value;
        // Only conjunctive exclusions are sufficient to prove a class is absent.
        var terms = baseline.Split('&').Concat(exclusions.Split('&')).ToArray();
        var excludedCategories = terms.Where(term => term.StartsWith("Category!=", StringComparison.Ordinal))
            .Select(term => term["Category!=".Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedNames = terms.Where(term => term.StartsWith("FullyQualifiedName!~", StringComparison.Ordinal))
            .Select(term => term["FullyQualifiedName!~".Length..]).ToArray();
        if (excludedCategories.Count == 0 && excludedNames.Length == 0) return command;

        var selectors = slice.Groups["classes"].Value.Split('|');
        var retained = selectors.Where(selector =>
        {
            var name = selector["FullyQualifiedName~".Length..];
            // The generated short-name predicate also matches namespaces, longer
            // type names and methods anywhere in the same assembly.
            if (name.Contains('.')) return true;
            var matches = sources.Where(source => source.MayMatch(name)).ToArray();
            return matches.Length == 0 || matches.Any(source => !source.WhollyExcluded(name, excludedCategories, excludedNames));
        }).ToArray();
        if (retained.Length == selectors.Length) return command;
        if (retained.Length == 0) return null;
        var replacement = $"\"({baseline})&({string.Join('|', retained)})\"";
        return command with { Command = command.Command[..filter.Index] + replacement
            + command.Command[(filter.Index + filter.Length)..] };
    }

    internal static string? TestProject(string repositoryPath, VerifyCommand command)
    {
        var projects = ProjectArgument.Matches(ExistingFilter.Replace(command.Command, string.Empty));
        if (projects.Count != 1) return null;
        var project = projects[0].Value.Trim().Trim('"', '\'').Replace('\\', '/');
        var root = Path.GetFullPath(repositoryPath);
        return Path.GetRelativePath(root, Path.Combine(root, command.WorkingSubdir, project)).Replace('\\', '/');
    }

    internal static string? ExplicitFilter(string command)
        => ExistingFilter.Match(command) is { Success: true } match ? match.Groups["value"].Value.Trim('"', '\'') : null;

    private static (string, string, VerifyCommandShell) InvocationKey(VerifyCommand command)
        => (command.WorkingSubdir, ExistingFilter.Replace(command.Command, string.Empty).Trim(), command.Shell);

    private static bool SafeName(string? name) => name is not null && Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.CultureInvariant);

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
        return ExplicitFilter(command) ?? "Category!=MachineBound";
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

    private static readonly Regex ClassSlice = new(
        @"\A\((?<baseline>[\w.!~=]+(?:&[\w.!~=]+)*)\)&\((?<classes>FullyQualifiedName~[\w.]+(?:\|FullyQualifiedName~[\w.]+)*)\)\z",
        RegexOptions.CultureInvariant);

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
