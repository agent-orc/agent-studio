using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

public sealed record TestHubHistoryEntry
{
    public string TestId { get; init; } = "";
    public string Command { get; init; } = "";
    public string WorkingSubdir { get; init; } = "";
    public IReadOnlyList<string> RelatedPaths { get; init; } = [];
    public DateTimeOffset? FailedAtUtc { get; init; }
    public string? Failure { get; init; }
}

public sealed record TestSelectionCandidate(
    string Id,
    VerifyCommand Command,
    IReadOnlyList<string> Reasons)
{
    /// <summary>
    /// Test classes this command is filtered down to, when the diff allowed a
    /// bounded slice. Empty when the command runs its whole declared scope.
    /// </summary>
    public IReadOnlyList<string> TestClasses { get; init; } = [];
}

public sealed record TestSelectionAudit
{
    /// <summary>SHA-256 of the canonical selection inputs and planned commands.</summary>
    public string? Digest { get; init; }
    public string Level { get; init; } = TestExecutionLevels.WorkPackage;
    public string Lane { get; init; } = "";
    public IReadOnlyList<string> DiffInput { get; init; } = [];
    /// <summary>Git name-status entries, including additions that must be covered.</summary>
    public IReadOnlyList<string> DiffStatuses { get; init; } = [];
    public IReadOnlyList<TestHubHistoryEntry> HistoryInput { get; init; } = [];
    public IReadOnlyList<TestSelectionCandidate> Candidates { get; init; } = [];
    public IReadOnlyList<string> SelectedCandidateIds { get; init; } = [];
    public IReadOnlyList<string> SelectedCommands { get; init; } = [];
    public IReadOnlyList<string> AttemptedTestCommands { get; init; } = [];
    public IReadOnlyList<string> UnmappedSourceDirectories { get; init; } = [];

    /// <summary>
    /// SHA-256 of the folder-to-test-project map generated at plan time
    /// (<see cref="GeneratedTestProjectMap.Digest"/>). Null for a configured map.
    /// </summary>
    public string? ProjectMapDigest { get; init; }

    /// <summary>
    /// The test classes the selected commands were filtered down to, so the
    /// gate log states which classes ran and the candidate reasons state why.
    /// </summary>
    public IReadOnlyList<string> SelectedTestClasses { get; init; } = [];

    /// <summary>
    /// Per impacted .NET test project: the seed types, the selected classes
    /// and files, the closure depth, or the reason the whole project runs.
    /// Set only when the caller opted into reference selection.
    /// </summary>
    public IReadOnlyList<DotNetReferenceSelectionAudit> ReferenceSelections { get; init; } = [];

    /// <summary>Plan-build time of an opted-in reference selection.</summary>
    public TimeSpan? PlanBuildTime { get; init; }
    public IReadOnlyList<string> OmittedTestCommands { get; init; } = [];
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public string Selector { get; init; } = "deterministic";
    public IReadOnlyList<string> SelectedSuites { get; init; } = [];
    public IReadOnlyList<string> AttemptedSuites { get; init; } = [];
    public IReadOnlyDictionary<string, string> SuiteCommands { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> OmittedSuites { get; init; } = [];
    public bool FullSuiteRequired { get; init; }
    public bool FullSuiteRan { get; init; }

    /// <summary>
    /// AGT-5785: the closest-first .NET file selection behind this review's
    /// "fast .NET review" reasons, exposed as typed rows instead of prose.
    /// Null for a level, lane, or review predating this field, or one with no
    /// matching .NET test file.
    /// </summary>
    public ImpactedTestSelectionAudit? ImpactedTests { get; init; }
}

public sealed record StagedVerifyPlan(
    IReadOnlyList<VerifyCommand> Commands,
    TestSelectionAudit Audit)
{
    public IReadOnlyList<string>? PreparationCommands { get; init; }
    internal IReadOnlyDictionary<string, IReadOnlyList<DotNetReviewSource>> ReviewSources { get; init; }
        = new Dictionary<string, IReadOnlyList<DotNetReviewSource>>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Pure staged-test planner for repository inventory and deterministic impact rules.
/// </summary>
public static class TestSelectionPlanner
{
    public static string ResolveLevel(
        TestExecutionPolicy? policy,
        string? lane,
        string? requiredLevel)
    {
        if (!string.IsNullOrWhiteSpace(requiredLevel))
            return TestExecutionLevels.Normalize(requiredLevel);
        if (!string.IsNullOrWhiteSpace(lane)
            && policy?.LaneLevels is { } laneLevels)
        {
            if (laneLevels.TryGetValue(lane, out var configured))
                return TestExecutionLevels.Normalize(configured);
            var caseInsensitiveMatch = laneLevels.FirstOrDefault(pair =>
                string.Equals(pair.Key, lane, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(caseInsensitiveMatch.Key))
                return TestExecutionLevels.Normalize(caseInsensitiveMatch.Value);
        }
        return TestExecutionLevels.WorkPackage;
    }

    /// <param name="referenceSelection">
    /// Opts a work-package plan into selecting the test classes of an impacted
    /// .NET test project by reference to the changed types (AGT-3085). Null
    /// keeps the whole project for every production diff. Only the deferred
    /// Remote Review plan passes it, because the batch gate's Full run backs it.
    /// </param>
    public static StagedVerifyPlan Plan(
        string repositoryPath,
        VerifyPlan verifyPlan,
        IReadOnlyList<string>? changedFiles,
        TestExecutionPolicy? policy,
        string? lane,
        string? requiredLevel,
        DotNetReferenceSelection? referenceSelection = null)
        => HostStartGateCheck.Apply(repositoryPath, verifyPlan,
            PlanCore(repositoryPath, verifyPlan, changedFiles, policy, lane, requiredLevel, referenceSelection), changedFiles);

    private static StagedVerifyPlan PlanCore(string repositoryPath, VerifyPlan verifyPlan,
        IReadOnlyList<string>? changedFiles, TestExecutionPolicy? policy, string? lane,
        string? requiredLevel, DotNetReferenceSelection? referenceSelection)
    {
        var startedAt = referenceSelection?.Time.GetTimestamp();
        var level = ResolveLevel(policy, lane, requiredLevel);
        var fullSuiteRequired = TestExecutionLevels.Normalize(requiredLevel, "") == TestExecutionLevels.Full;
        var conservativeFullSuite = changedFiles is null && level == TestExecutionLevels.WorkPackage;
        if (conservativeFullSuite) level = TestExecutionLevels.Full;
        var diff = (changedFiles ?? [])
            .Select(NormalizePath)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var history = ReadHistory(repositoryPath, policy?.TestHubHistoryPath);
        var fullTests = verifyPlan.Commands.Where(command => command.Kind == VerifyCommandKind.Test).ToList();
        var nonTests = verifyPlan.Commands.Where(command => command.Kind != VerifyCommandKind.Test).ToList();

        if (level == TestExecutionLevels.BatchPreCheck)
            return BatchPreCheckPlanner.Plan(repositoryPath, verifyPlan, diff, lane);

        // Compile-only stage (an integration gate that reuses a Remote Review
        // verdict, AGT-2839): the merge result still has to compile, but the
        // lint and test commands were just run on exactly this content. Both
        // omitted inventories stay in the audit.
        if (level == TestExecutionLevels.CompileOnly)
        {
            const string compileOnlyReason =
                "compile-only stage: declared builds, with routine tests and lint covered "
                + "by the reused remote review verdict";
            var lint = verifyPlan.Commands
                .Where(command => command.Kind == VerifyCommandKind.Lint)
                .ToList();
            return new StagedVerifyPlan(
                nonTests.Where(command => command.Kind != VerifyCommandKind.Lint).ToList(),
                new TestSelectionAudit
                {
                    Level = level,
                    Lane = lane ?? "",
                    DiffInput = diff,
                    HistoryInput = history,
                    SelectedCommands = [],
                    OmittedTestCommands = fullTests.Concat(lint).Select(Describe).ToList(),
                    Reasons = [compileOnlyReason],
                    Selector = "compile-only",
                    FullSuiteRequired = false,
                    FullSuiteRan = false,
                });
        }

        // Build-only stage (the pre-develop merge gate): compile evidence without
        // any test command - not the impacted selection, not the continuous
        // baseline. The omitted inventory stays in the audit so the evidence log
        // says plainly what was NOT run.
        if (level == TestExecutionLevels.BuildOnly)
        {
            const string buildOnlyReason =
                "build-only stage: declared builds, the routine test suite stays with the auto-review gate";
            return new StagedVerifyPlan(nonTests, new TestSelectionAudit
            {
                Level = level,
                Lane = lane ?? "",
                DiffInput = diff,
                HistoryInput = history,
                SelectedCommands = [],
                OmittedTestCommands = fullTests.Select(Describe).ToList(),
                Reasons = [buildOnlyReason],
                Selector = "build-only",
                FullSuiteRequired = false,
                FullSuiteRan = false,
            });
        }

        if (level == TestExecutionLevels.Full)
        {
            var fullReason = fullSuiteRequired
                ? "mandatory full suite before main"
                : conservativeFullSuite
                    ? "diff input is unavailable; conservative fallback runs the full suite"
                    : "lane policy selected the full suite";
            var fullBaseline = ContinuousCommands(
                policy, blocksWorkPackage: true, omitBroadFrontendTests: false);
            var selected = MergeTestCommands(fullBaseline.Concat(fullTests.Select(command => command with
            {
                TestScope = TestExecutionLevels.Full,
                BlocksWorkPackage = true,
                SelectionReason = fullReason,
            })));
            var commands = nonTests.Concat(selected).ToList();
            return new StagedVerifyPlan(commands, new TestSelectionAudit
            {
                Level = level,
                Lane = lane ?? "",
                DiffInput = diff,
                HistoryInput = history,
                SelectedCommands = selected.Select(Describe).ToList(),
                Reasons = [fullReason],
                Selector = fullSuiteRequired
                    ? "mandatory-full-suite"
                    : conservativeFullSuite ? "conservative-full-suite" : "lane-full-suite",
                FullSuiteRequired = fullSuiteRequired,
                // Planning selects the full inventory. The runner flips this
                // only after execution evidence shows that every selected test
                // command was actually attempted.
                FullSuiteRan = false,
            });
        }

        var frontendWorkPackage = FrontendWorkPackagePlanner.Plan(repositoryPath, diff);
        var frontendTouched = FrontendWorkPackagePlanner.TouchesFrontend(diff);
        var referenceAudits = new List<DotNetReferenceSelectionAudit>();
        var candidates = BuildCandidatesCore(
            repositoryPath, verifyPlan, diff, policy, history, frontendWorkPackage,
            referenceSelection, referenceAudits);
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        var reasons = new List<string>();

        foreach (var candidate in candidates)
        {
            if (candidate.Reasons.Count > 0)
                selectedIds.Add(candidate.Id);
        }

        var selectedCandidates = level == TestExecutionLevels.Continuous
            ? []
            : candidates.Where(candidate => selectedIds.Contains(candidate.Id)).ToList();
        var continuous = ContinuousCommands(
            policy,
            blocksWorkPackage: false,
            omitBroadFrontendTests: frontendTouched);

        var selectedTests = level == TestExecutionLevels.Continuous
            ? new List<VerifyCommand>()
            : selectedCandidates.Select(candidate => candidate.Command with
            {
                TestScope = TestExecutionLevels.WorkPackage,
                BlocksWorkPackage = true,
                SelectionReason = string.Join("; ", candidate.Reasons),
            }).ToList();
        var mergedTests = MergeTestCommands(continuous.Concat(selectedTests));
        var commandsForRun = nonTests.Concat(mergedTests).ToList();

        if (continuous.Count == 0) reasons.Add("continuous baseline not configured");
        if (level == TestExecutionLevels.WorkPackage && selectedTests.Count == 0)
            reasons.Add("no impacted test command could be derived; this coverage gap is explicit");

        // The classes a filtered command was narrowed to are evidence, not a
        // footnote: an operator greps one gate log to see which classes the
        // merge result actually ran.
        var selectedTestClasses = selectedCandidates
            .SelectMany(candidate => candidate.TestClasses)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (selectedTestClasses.Count > 0)
            reasons.Add($"work-package test classes: {string.Join(", ", selectedTestClasses)}");

        TimeSpan? planBuildTime = null;
        if (referenceSelection is not null && startedAt is { } started)
        {
            foreach (var audit in referenceAudits)
            {
                reasons.Add(audit.Summary);
                if (audit.SeedTypes.Count > 0)
                    reasons.Add($"{audit.TestProject} seed types: {string.Join(", ", audit.SeedTypes)}");
            }
            planBuildTime = referenceSelection.Time.GetElapsedTime(started);
            reasons.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"reference selection plan built in {planBuildTime.Value.TotalMilliseconds:0} ms"));
        }

        return new StagedVerifyPlan(commandsForRun, new TestSelectionAudit
        {
            Level = level,
            Lane = lane ?? "",
            DiffInput = diff,
            HistoryInput = history,
            Candidates = candidates,
            SelectedCandidateIds = selectedCandidates.Select(candidate => candidate.Id).ToList(),
            SelectedCommands = mergedTests.Select(Describe).ToList(),
            SelectedTestClasses = selectedTestClasses,
            ReferenceSelections = referenceAudits,
            PlanBuildTime = planBuildTime,
            OmittedTestCommands = fullTests
                .Select(Describe)
                .Except(mergedTests.Select(Describe), StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Reasons = reasons,
            Selector = "deterministic",
            FullSuiteRequired = false,
            FullSuiteRan = false,
        });
    }

    public static IReadOnlyList<TestSelectionCandidate> BuildCandidates(
        string repositoryPath,
        VerifyPlan verifyPlan,
        IReadOnlyList<string> changedFiles,
        TestExecutionPolicy? policy,
        IReadOnlyList<TestHubHistoryEntry> history,
        VerifyCommand? frontendWorkPackage = null)
        => BuildCandidatesCore(
            repositoryPath, verifyPlan, changedFiles, policy, history, frontendWorkPackage,
            referenceSelection: null, referenceAudits: null);

    private static IReadOnlyList<TestSelectionCandidate> BuildCandidatesCore(
        string repositoryPath,
        VerifyPlan verifyPlan,
        IReadOnlyList<string> changedFiles,
        TestExecutionPolicy? policy,
        IReadOnlyList<TestHubHistoryEntry> history,
        VerifyCommand? frontendWorkPackage,
        DotNetReferenceSelection? referenceSelection,
        List<DotNetReferenceSelectionAudit>? referenceAudits)
    {
        var map = new Dictionary<string, CandidateBuilder>(StringComparer.OrdinalIgnoreCase);
        frontendWorkPackage ??= FrontendWorkPackagePlanner.Plan(repositoryPath, changedFiles);
        var omitBroadFrontendTests = FrontendWorkPackagePlanner.TouchesFrontend(changedFiles);

        // Build a safe inventory first. Deterministic matching and the optional
        // Deterministic matching selects only commands from this inventory.
        foreach (var command in verifyPlan.Commands.Where(command =>
                     command.Kind == VerifyCommandKind.Test
                     && (!omitBroadFrontendTests
                         || !FrontendWorkPackagePlanner.IsBroadFrontendTest(command))))
            Add(map, command);

        foreach (var command in verifyPlan.Commands.Where(command =>
                     command.Kind == VerifyCommandKind.Test
                     && command.Ecosystem == VerifyEcosystem.Node
                     && (!omitBroadFrontendTests
                         || !FrontendWorkPackagePlanner.IsBroadFrontendTest(command))))
        {
            var replacedByFocusedAngularSlice = FrontendWorkPackagePlanner.TouchesFrontend(changedFiles)
                && string.Equals(command.WorkingSubdir, "frontend", StringComparison.OrdinalIgnoreCase);
            Add(map, command, replacedByFocusedAngularSlice
                ? null
                : (string.IsNullOrEmpty(command.WorkingSubdir)
                    || PathMatches(changedFiles, command.WorkingSubdir))
                        ? "diff touches this package/component"
                        : null);
        }

        if (frontendWorkPackage is not null)
            Add(map, frontendWorkPackage, frontendWorkPackage.SelectionReason);

        foreach (var entry in DotNetTestInventory(
                     repositoryPath, verifyPlan, changedFiles, referenceSelection, referenceAudits))
            Add(map, entry.Command, entry.Impacted
                ? entry.Slice?.Reason
                    ?? "diff touches this test project or a referenced production project"
                : null,
                entry.Slice?.Classes);

        foreach (var rule in policy?.ImpactRules ?? [])
        {
            var matched = rule.PathPrefixes.Any(prefix => PathMatches(changedFiles, prefix));
            foreach (var raw in rule.TestCommands.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var command = new VerifyCommand(
                    VerifyEcosystem.Custom, VerifyCommandKind.Test, "", raw.Trim());
                if (!omitBroadFrontendTests
                    || !FrontendWorkPackagePlanner.IsBroadFrontendTest(command))
                {
                    Add(map, command,
                        matched ? rule.Reason ?? "configured impact rule matched the diff" : null);
                }
            }
        }

        // History may only select commands already present in the safe inventory.
        // This prevents a writable JSONL file from becoming an arbitrary shell
        // execution surface.
        foreach (var entry in history.Where(entry => PathMatches(changedFiles, entry.RelatedPaths)))
        {
            var key = CommandKey(entry.Command, entry.WorkingSubdir);
            if (!map.TryGetValue(key, out var existing) && string.IsNullOrWhiteSpace(entry.WorkingSubdir))
            {
                existing = map.Values.FirstOrDefault(candidate =>
                    string.Equals(candidate.Command.Command.Trim(), entry.Command.Trim(),
                        StringComparison.OrdinalIgnoreCase));
            }
            if (existing is not null)
                existing.Reasons.Add($"Test Hub history: {entry.TestId} failed here before");
        }

        return map.Values
            .OrderBy(candidate => candidate.Command.Command, StringComparer.OrdinalIgnoreCase)
            .Select(candidate => new TestSelectionCandidate(
                StableId(candidate.Command), candidate.Command,
                candidate.Reasons.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                TestClasses = candidate.TestClasses.Distinct(StringComparer.Ordinal).ToList(),
            })
            .ToList();
    }

    private static IReadOnlyList<(VerifyCommand Command, bool Impacted, DotNetTestSlice? Slice)>
        DotNetTestInventory(
            string repositoryPath,
            VerifyPlan verifyPlan,
            IReadOnlyList<string> changedFiles,
            DotNetReferenceSelection? referenceSelection,
            List<DotNetReferenceSelectionAudit>? referenceAudits)
    {
        var inventory = new List<(VerifyCommand Command, bool Impacted, DotNetTestSlice? Slice)>();
        if (!Directory.Exists(repositoryPath)) return inventory;
        var projects = Directory.EnumerateFiles(repositoryPath, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !IsGeneratedPath(Path.GetRelativePath(repositoryPath, path)))
            .ToList();
        var testProjects = projects.Where(IsTestProject).ToList();
        var ownership = changedFiles
            .Select(file => (File: file, Project: OwningProject(repositoryPath, file, projects)))
            .Where(entry => entry.Project is not null)
            .ToList();
        var touchedProjects = ownership
            .Select(entry => entry.Project!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var impact = testProjects
            .Select(testProject =>
            {
                var references = ProjectReferenceEntries(testProject, repositoryPath);
                var ownChangedFiles = ownership
                    .Where(entry => string.Equals(entry.Project, testProject, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => entry.File)
                    .ToList();
                var touchedReferences = references
                    .Where(reference => touchedProjects.Contains(reference.Path))
                    .ToList();
                return (TestProject: testProject, OwnChangedFiles: ownChangedFiles,
                    TouchedReferences: touchedReferences,
                    Impacted: ownChangedFiles.Count > 0 || touchedReferences.Count > 0);
            })
            .ToList();

        // Reference mode reads every changed .cs path inside an impacted
        // project once, so a plan spends at most one overlay read.
        var reference = referenceSelection is null
            ? null
            : DotNetReferenceSelectionPlanner.Prepare(
                repositoryPath,
                changedFiles,
                impact.Where(entry => entry.Impacted)
                    .SelectMany(entry => entry.OwnChangedFiles.Concat(ownership
                        .Where(owned => entry.TouchedReferences.Any(reference => !reference.ProcessLevel
                            && string.Equals(reference.Path, owned.Project, StringComparison.OrdinalIgnoreCase)))
                        .Select(owned => owned.File)))
                    .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        && !IsGeneratedPath(path))
                    .ToList(),
                referenceSelection);

        foreach (var entry in impact)
        {
            var relative = NormalizePath(Path.GetRelativePath(repositoryPath, entry.TestProject));
            DotNetTestSlice? slice = null;
            var impacted = entry.Impacted;
            if (impacted && reference is not null)
            {
                var outcome = reference.Plan(
                    relative,
                    entry.OwnChangedFiles,
                    entry.TouchedReferences
                        .Where(item => !item.ProcessLevel)
                        .ToDictionary(
                            item => NormalizePath(Path.GetRelativePath(repositoryPath, item.Path)),
                            item => (IReadOnlyList<string>)ownership
                                .Where(owned => string.Equals(owned.Project, item.Path, StringComparison.OrdinalIgnoreCase))
                                .Select(owned => owned.File)
                                .ToList(),
                            StringComparer.OrdinalIgnoreCase),
                    entry.TouchedReferences
                        .Where(item => item.ProcessLevel)
                        .Select(item => NormalizePath(Path.GetRelativePath(repositoryPath, item.Path)))
                        .ToList(),
                    DotNetFilterExpression(verifyPlan).Expression);
                referenceAudits?.Add(outcome.Audit);
                // An empty closure leaves the project to the batch gate's Full
                // run; the unfiltered command stays in the omitted inventory.
                if (outcome.Kind == DotNetReferenceOutcomeKind.NoCommand) impacted = false;
                slice = new DotNetTestSlice(outcome.Audit.SelectedClasses, outcome.Audit.Summary);
            }
            else if (impacted)
            {
                // A diff confined to this test project is bounded to the classes it
                // declares; anything else keeps the whole project, because no
                // convention maps a production type to its covering test classes.
                slice = DotNetWorkPackagePlanner.PlanSlice(
                    repositoryPath, entry.TestProject, entry.OwnChangedFiles, entry.TouchedReferences.Count > 0);
            }
            inventory.Add((new VerifyCommand(
                VerifyEcosystem.DotNet,
                VerifyCommandKind.Test,
                "",
                $"dotnet test \"{relative}\"{DotNetFilterSuffix(verifyPlan, slice?.Classes)}")
                {
                    // The invocation narrows a declared test command and keeps its resources.
                    Stage = DeterministicTestScope.DotNetProjectStage(verifyPlan, relative),
                },
                impacted,
                slice));
        }
        return inventory;
    }

    internal static string DotNetFilterSuffix(VerifyPlan verifyPlan, IReadOnlyList<string>? classes)
    {
        var (raw, expression) = DotNetFilterExpression(verifyPlan);
        if (classes is null || classes.Count == 0)
            return $" --filter {raw}";
        // VSTest gives `&` and `|` their own meaning, so the composed expression
        // is quoted as one shell argument and both sides are parenthesized: an
        // inherited expression may itself be an alternation.
        return $" --filter \"{DotNetReferenceSelectionPlanner.FilterValue(expression, classes)}\"";
    }

    /// <summary>
    /// The project's declared <c>dotnet test</c> filter as written (so a value
    /// that was already quoted stays a single shell argument) plus its bare
    /// expression for composition.
    /// </summary>
    internal static (string Raw, string Expression) DotNetFilterExpression(VerifyPlan verifyPlan)
    {
        foreach (var command in verifyPlan.Commands.Where(command => command.Kind == VerifyCommandKind.Test))
        {
            if (!command.Command.TrimStart().StartsWith("dotnet test", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Regex.Match(command.Command,
                "(?:^|\\s)(?:--filter|-f)(?:\\s+|=)(?<value>\\\"[^\\\"]*\\\"|'[^']*'|\\S+)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) continue;
            var raw = match.Groups["value"].Value.Trim();
            return (raw, raw.Trim('"', '\''));
        }
        // Repository-wide routine gates exclude machine-bound and Windows-host
        // process/timing families. Preserve an explicit project filter when one
        // exists; otherwise apply the canonical exclusion to every generated
        // work-package test-project command.
        return ("Category!=MachineBound", "Category!=MachineBound");
    }

    private static string? OwningProject(string root, string changedFile, IReadOnlyList<string> projects)
    {
        var full = Path.GetFullPath(Path.Combine(root, changedFile.Replace('/', Path.DirectorySeparatorChar)));
        return projects
            .Where(project => full.StartsWith(
                Path.GetDirectoryName(project)! + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(project => Path.GetDirectoryName(project)!.Length)
            .FirstOrDefault();
    }

    internal static bool IsTestProject(string project)
    {
        if (Path.GetFileNameWithoutExtension(project).Contains("Test", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var doc = XDocument.Load(project);
            return doc.Descendants().Any(element =>
                element.Name.LocalName == "IsTestProject"
                && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TestSelectionPlanner: test-project inventory");
            return false;
        }
    }

    /// <summary>
    /// The project's <c>ProjectReference</c> items, including those of the
    /// <c>Directory.Build.props</c> and <c>Directory.Build.targets</c> files
    /// MSBuild imports for it (AGT-4750: the backend test projects share their
    /// production references there). A reference with
    /// <c>ReferenceOutputAssembly="false"</c> (attribute or child element) only
    /// orders the build: the tests start that program as a process and cannot
    /// name its types.
    /// </summary>
    /// <param name="project">Full path of the project file.</param>
    /// <param name="repositoryRoot">
    /// Highest folder whose build files count; without it the walk stops at the
    /// folder that holds <c>.git</c>.
    /// </param>
    internal static IReadOnlyList<(string Path, bool ProcessLevel)> ProjectReferenceEntries(string project,
        string? repositoryRoot = null)
    {
        try
        {
            var dir = Path.GetDirectoryName(project)!;
            return ImportedBuildFiles(dir, repositoryRoot).Prepend(project)
                .SelectMany(file => XDocument.Load(file).Descendants()
                    .Where(element => element.Name.LocalName == "ProjectReference")
                    .Select(element => (Include: element.Attribute("Include")?.Value, Element: element))
                    .Where(item => !string.IsNullOrWhiteSpace(item.Include))
                    .Select(item => (
                        Path.GetFullPath(ImportedItemPath(item.Include!, Path.GetDirectoryName(file)!, dir)),
                        IsFalse(item.Element.Attribute("ReferenceOutputAssembly")?.Value
                            ?? item.Element.Elements()
                                .FirstOrDefault(child => child.Name.LocalName == "ReferenceOutputAssembly")?.Value))))
                .ToList();
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TestSelectionPlanner: project-reference inventory");
            return [];
        }

        static bool IsFalse(string? value)
            => string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The <c>Directory.Build.props</c> and <c>Directory.Build.targets</c> files
    /// from the project folder up to the repository root. MSBuild imports the
    /// nearest of each, which by convention imports the next one up; counting
    /// every one can only add references, so a test selection never shrinks.
    /// </summary>
    internal static IEnumerable<string> ImportedBuildFiles(string projectDirectory, string? repositoryRoot)
    {
        var root = repositoryRoot is null ? null : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = new DirectoryInfo(Path.GetFullPath(projectDirectory)); dir is not null; dir = dir.Parent)
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
            {
                var file = Path.Combine(dir.FullName, name);
                if (File.Exists(file)) yield return file;
            }
            var top = root is null
                ? Path.Exists(Path.Combine(dir.FullName, ".git"))
                : string.Equals(dir.FullName.TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.Ordinal);
            if (top) yield break;
        }
    }

    /// <summary>
    /// MSBuild resolves a relative item path against the project folder, also
    /// in an imported file; <c>$(MSBuildThisFileDirectory)</c> names the folder
    /// of the file that declares the item.
    /// </summary>
    private static string ImportedItemPath(string include, string fileDirectory, string projectDirectory)
        => Path.Combine(projectDirectory, include
            .Replace("$(MSBuildThisFileDirectory)", fileDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildProjectDirectory)", projectDirectory, StringComparison.OrdinalIgnoreCase)
            .Replace('\\', '/'));

    internal static IReadOnlyList<TestHubHistoryEntry> ReadHistory(string root, string? configuredPath)
    {
        var relative = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(".test-hub", "history.jsonl")
            : configuredPath.Trim();
        var path = Path.IsPathRooted(relative) ? relative : Path.Combine(root, relative);
        if (!File.Exists(path)) return [];
        var entries = new List<TestHubHistoryEntry>();
        try
        {
            foreach (var line in File.ReadLines(path).Where(line => !string.IsNullOrWhiteSpace(line)).TakeLast(500))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<TestHubHistoryEntry>(line,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.Command)) entries.Add(entry);
                }
                catch (JsonException ex)
                {
                    SilentCatch.Note(ex, "TestSelectionPlanner: malformed Test Hub history row");
                }
            }
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TestSelectionPlanner: Test Hub history read");
        }
        return entries;
    }

    private static IReadOnlyList<VerifyCommand> ContinuousCommands(
        TestExecutionPolicy? policy,
        bool blocksWorkPackage,
        bool omitBroadFrontendTests)
        => (policy?.ContinuousCommands ?? [])
            .Where(command => !string.IsNullOrWhiteSpace(command))
            .Select(command => new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Test, "", command.Trim())
            {
                TestScope = TestExecutionLevels.Continuous,
                BlocksWorkPackage = blocksWorkPackage,
                SelectionReason = "configured fixed continuous baseline",
            })
            .Where(command => !omitBroadFrontendTests
                || !FrontendWorkPackagePlanner.IsBroadFrontendTest(command))
            .ToList();

    private static IReadOnlyList<VerifyCommand> MergeTestCommands(IEnumerable<VerifyCommand> commands)
    {
        var merged = new List<VerifyCommand>();
        var indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in commands)
        {
            var key = CommandKey(command.Command, command.WorkingSubdir);
            if (!indexes.TryGetValue(key, out var index))
            {
                indexes[key] = merged.Count;
                merged.Add(command);
                continue;
            }

            var existing = merged[index];
            // One physical command can be both part of the fixed baseline and
            // selected for this diff. In that case the stricter classification
            // must win, otherwise an impacted regression would be mislabeled as
            // unrelated debt and would not block the card.
            if ((!existing.BlocksWorkPackage && command.BlocksWorkPackage)
                || TestScopeRank(command.TestScope) > TestScopeRank(existing.TestScope))
            {
                merged[index] = command;
            }
        }
        return merged;
    }

    private static int TestScopeRank(string scope)
        => scope switch
        {
            TestExecutionLevels.Full => 3,
            TestExecutionLevels.WorkPackage => 2,
            TestExecutionLevels.Continuous => 1,
            _ => 0,
        };

    private static void Add(
        Dictionary<string, CandidateBuilder> map,
        VerifyCommand command,
        string? reason = null,
        IReadOnlyList<string>? testClasses = null)
    {
        var key = CommandKey(command.Command, command.WorkingSubdir);
        if (!map.TryGetValue(key, out var candidate))
        {
            candidate = new CandidateBuilder(command);
            map[key] = candidate;
        }
        if (!string.IsNullOrWhiteSpace(reason)) candidate.Reasons.Add(reason);
        foreach (var name in testClasses ?? []) candidate.TestClasses.Add(name);
    }

    private static bool PathMatches(IReadOnlyList<string> changedFiles, IEnumerable<string> prefixes)
        => prefixes.Any(prefix => PathMatches(changedFiles, prefix));

    private static bool PathMatches(IReadOnlyList<string> changedFiles, string prefix)
    {
        var normalized = NormalizePath(prefix).TrimEnd('/');
        return normalized.Length > 0 && changedFiles.Any(file =>
            string.Equals(file, normalized, StringComparison.OrdinalIgnoreCase)
            || file.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGeneratedPath(string path)
        => NormalizePath(path).Split('/').Any(part =>
            part.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || part.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || part.Equals("node_modules", StringComparison.OrdinalIgnoreCase));

    private static string StableId(VerifyCommand command)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(CommandKey(command.Command, command.WorkingSubdir)));
        return "test-" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string CommandKey(string command, string subdir)
        => $"{NormalizePath(subdir).TrimEnd('/')}\n{command.Trim()}";

    private static string NormalizePath(string value) => value.Replace('\\', '/').TrimStart('.', '/');
    internal static string Describe(VerifyCommand command)
        => string.IsNullOrWhiteSpace(command.WorkingSubdir)
            ? command.Command
            : $"({NormalizePath(command.WorkingSubdir)}) {command.Command}";

    private sealed record CandidateBuilder(VerifyCommand Command)
    {
        public List<string> Reasons { get; } = [];
        public List<string> TestClasses { get; } = [];
    }
}
