using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// The per-card verify plan of a project with <c>testing.perCard: affected</c>
/// (AGT-3310, pipeline Dossier tier T1, decision D1 option T-B): the declared
/// build and lint commands, the fast checks of the touched areas, and the
/// tests the generated project map selects, narrowed to classes by type
/// reference where that applies. A configured
/// <see cref="TestExecutionPolicy.FolderToTestProjects"/> map takes the place
/// of the generated one. When the scope falls back to the full suite the
/// returned audit says so and the caller keeps its full plan unchanged.
/// </summary>
public static class PerCardVerifyPlanner
{
    public const string Lane = "remote-review";
    internal const string DotNetReviewScope = "review-dotnet";

    internal static StagedVerifyPlan WithDotNetReviewSelection(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedFiles,
        DotNetReferenceSelection? referenceSelection, bool useBudgetedScope, bool keepWholeProjects = false)
    {
        if (changedFiles is not null && !DotNetWorkPackagePlanner.TouchesDotNet(changedFiles))
            return selection;

        var reasons = new List<string>();
        var candidates = DotNetReviewCandidates(repositoryPath, declared, changedFiles, referenceSelection, reasons);
        return WithDotNetReviewCandidates(declared, DotNetBuiltProjects.Read(repositoryPath, declared), selection,
            changedFiles, candidates, reasons, useBudgetedScope, keepWholeProjects: keepWholeProjects);
    }

    internal static IReadOnlyList<DotNetFastReviewCandidates> DotNetReviewCandidates(string repositoryPath,
        VerifyPlan declared, IReadOnlyList<string>? changedFiles, DotNetReferenceSelection? referenceSelection,
        List<string> reasons)
    {
        IReadOnlyList<DotNetFastReviewCandidates> candidates = [];
        if (changedFiles is null || referenceSelection is null)
            reasons.Add("fast .NET review: immutable delivery diff unavailable; post-merge verification required");
        else
        {
            var map = GeneratedTestProjectMap.Generate(repositoryPath, declared);
            if ((map.Failure ?? map.StaleReason(changedFiles)) is { } problem)
                reasons.Add($"fast .NET review: {problem}; post-merge verification required");
            var sources = changedFiles.Where(DotNetReferenceSelectionPlanner.IsTestIndexPath).ToArray();
            var paths = sources.Where(path => map.OwningProject(path) is not null).ToArray();
            var unmapped = sources.Except(paths, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (unmapped.Length > 0)
                reasons.Add($"fast .NET review: no project owns {string.Join(", ", unmapped)}; post-merge verification required");
            candidates = DotNetReferenceSelectionPlanner.Prepare(repositoryPath, [], paths, referenceSelection, exactPaths: true)
                .FastReviewCandidates(map, reasons);
        }

        return candidates;
    }

    internal static StagedVerifyPlan WithDotNetReviewCandidates(VerifyPlan declared, DotNetBuiltProjects built,
        StagedVerifyPlan selection,
        IReadOnlyList<string>? changedFiles, IReadOnlyList<DotNetFastReviewCandidates> candidates,
        List<string> reasons, bool useBudgetedScope, bool measurement = false, bool keepWholeProjects = false)
    {
        var budget = measurement ? null : DotNetReviewBudget.Select(candidates);
        var planned = new HashSet<(string Project, string Class)>();
        var commands = selection.Commands.Where(command => !measurement || command.Kind != VerifyCommandKind.Test
            || !GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
            || !ReviewBaseChecks.HasWholeProjectFilter(command.Command)).ToList();
        var selectedClasses = selection.Audit.SelectedTestClasses.ToHashSet(StringComparer.Ordinal);
        var canReplace = useBudgetedScope && reasons.Count == 0;
        foreach (var project in candidates)
        {
            // A selected whole-project invocation already exercises the classes
            // in this candidate. This can occur for a mapped library review.
            var whole = keepWholeProjects ? DeterministicTestScope.DotNetProjectCommand(declared, built,
                project.TestProject, null, wholeProject: true) : null;
            if (whole is not null && ReviewBaseChecks.HasWholeProjectFilter(whole.Command)
                && commands.Any(command => command.Kind == VerifyCommandKind.Test
                    && command.Command == whole.Command && command.WorkingSubdir == whole.WorkingSubdir
                    && command.Shell == whole.Shell))
            {
                planned.UnionWith(project.MandatoryClasses.Concat(project.OptionalClassFiles.Keys).Select(name => (project.TestProject, name)));
                continue;
            }

            var legacy = selection.Audit.ReferenceSelections.FirstOrDefault(entry =>
                entry.TestProject == project.TestProject)?.SelectedClasses ?? [];
            var declaredLegacy = DeterministicTestScope.DotNetProjectCommand(declared, built, project.TestProject, legacy);
            var generatedLegacy = $"dotnet test \"{project.TestProject}\""
                + TestSelectionPlanner.DotNetFilterSuffix(declared, legacy);
            var existing = legacy.Count == 0 ? [] : commands.Where(command =>
                command.Kind == VerifyCommandKind.Test && (declaredLegacy is not null && command.Command == declaredLegacy.Command
                    && command.WorkingSubdir == declaredLegacy.WorkingSubdir
                    && command.Shell == declaredLegacy.Shell
                    || command.Command == generatedLegacy && command.WorkingSubdir == ""))
                .ToArray();
            if (existing.Length == 0) legacy = [];

            var trial = project.MandatoryClasses.Concat(budget?.Classes(project.TestProject) ?? [])
                .Order(StringComparer.Ordinal).ToArray();
            var legacyOnly = legacy.Except(trial, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var trialOnly = trial.Except(legacy, StringComparer.Ordinal).ToArray();
            reasons.Add($"fast .NET review shadow {project.TestProject}: mandatory [{string.Join(", ", project.MandatoryClasses)}], "
                + $"current-only [{string.Join(", ", legacyOnly)}], pilot-only [{string.Join(", ", trialOnly)}]");

            // Keep the exact prior invocation in shadow so matching immutable
            // receipts can still be reused. Run only the missing class filters.
            var classes = trialOnly;
            if (measurement || canReplace && legacyOnly.Length > 0
                && (trial.Length == 0 || DeterministicTestScope.DotNetProjectCommand(
                    declared, built, project.TestProject, trial, excludeMachineBound: true) is not null))
            {
                commands.RemoveAll(existing.Contains);
                selectedClasses.ExceptWith(legacyOnly);
                classes = trial;
                legacy = [];
                if (legacyOnly.Length > 0)
                    reasons.Add($"fast .NET review: post-merge routine suite obligation for prior reference coverage in "
                    + $"{project.TestProject}: {string.Join(", ", legacyOnly)}");
            }
            planned.UnionWith(legacy.Select(name => (project.TestProject, name)));
            foreach (var batch in ReviewBatches(declared, built, project.TestProject, classes))
            {
                if (batch.Command is null)
                {
                    reasons.Add($"fast .NET review: no test invocation for {project.TestProject}; post-merge verification required");
                    break;
                }
                commands.Add(batch.Command with
                {
                    TestScope = DotNetReviewScope,
                    BlocksWorkPackage = true,
                    SelectionReason = "fast .NET review: changed tests, companion conventions and budgeted direct references",
                });
                selectedClasses.UnionWith(batch.Classes);
                planned.UnionWith(batch.Classes.Select(name => (project.TestProject, name)));
            }
        }
        if (budget is not null) reasons.AddRange(budget.Reasons(planned));
        if (reasons.Count == 0 && !measurement) return selection;

        var impactedTests = measurement ? null : BuildImpactedTestsAudit(candidates, budget, planned, changedFiles ?? []);
        var tests = commands.Where(command => command.Kind == VerifyCommandKind.Test).ToArray();
        return DeterministicTestScope.WithDigest(selection with
        {
            Commands = commands,
            ReviewSources = changedFiles?.Any(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || GeneratedTestProjectMap.GlobalInput(path) is not null) == true ? selection.ReviewSources
                : candidates.ToDictionary(project => project.TestProject, project => project.ReviewSources, StringComparer.OrdinalIgnoreCase),
            Audit = selection.Audit with
            {
                Level = commands.Any(command => command.TestScope == DotNetReviewScope)
                    ? TestExecutionLevels.WorkPackage : selection.Audit.Level,
                SelectedTestClasses = selectedClasses.Order(StringComparer.Ordinal).ToArray(),
                SelectedCommands = tests.Select(TestSelectionPlanner.Describe).ToArray(),
                Reasons = [.. selection.Audit.Reasons, .. reasons],
                ImpactedTests = impactedTests,
            },
        });
    }

    /// <summary>
    /// AGT-5785: the structured closest-first file list behind the review's
    /// "fast .NET review" reasons, for the Impacted tests tab. Every file a
    /// changed type's test class names, or that is itself part of the change,
    /// across every affected .NET test project, capped at
    /// <see cref="ImpactedTestSelectionAudit.FileCap"/> with the true total
    /// kept alongside the cap.
    /// </summary>
    internal static ImpactedTestSelectionAudit? BuildImpactedTestsAudit(
        IReadOnlyList<DotNetFastReviewCandidates> candidates, DotNetReviewBudget? budget,
        IReadOnlySet<(string Project, string Class)> planned, IReadOnlyList<string> changedFiles)
    {
        if (budget is null || candidates.Count == 0) return null;
        var frequencyByProject = candidates.ToDictionary(
            project => project.TestProject, project => project.TypeFrequencies, StringComparer.OrdinalIgnoreCase);
        var changed = changedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var partOfChange = candidates.SelectMany(project => project.MandatoryFiles)
            .Select(file => new ImpactedTestFileAudit
            {
                Path = file.Path, Project = file.Project, Order = 0, PartOfChange = true,
                ChangedSource = changed.Contains(file.Path), Selected = file.Classes.All(name => planned.Contains((file.Project, name))),
                EstimatedSeconds = file.Milliseconds / 1000m, Cases = file.Cases, Classes = file.Classes,
            })
            .ToArray();
        var ranked = budget.Ranked
            .Select(file => new ImpactedTestFileAudit
            {
                Path = file.Path, Project = file.Project, Order = file.Order, PartOfChange = false,
                EstimatedSeconds = file.Milliseconds / 1000m, Cases = file.Cases, Classes = file.Classes,
                Selected = file.Classes.All(name => planned.Contains((file.Project, name))),
                MatchedTypes = file.Types.Select(type => new ImpactedTestTypeMatch(type,
                    frequencyByProject.TryGetValue(file.Project, out var frequency)
                        ? frequency.GetValueOrDefault(type, 1) : 1)).ToArray(),
            })
            .ToArray();
        // A change that touches nothing at all for the tab to say — no mandatory
        // file and no closest-first ranking to order or cut — has nothing new to
        // show here: an empty plan runs the same way with or without the
        // budgeted .NET review path.
        if (ranked.Length == 0 && partOfChange.Length == 0) return null;
        var ordered = partOfChange.OrderBy(file => file.Path, StringComparer.Ordinal)
            .Concat(ranked.OrderBy(file => file.Order)).ToArray();
        var run = ordered.Where(file => file.Selected == true).ToArray();
        var listed = ordered.Length <= ImpactedTestSelectionAudit.FileCap ? ordered : ListedFiles(ordered);
        return new ImpactedTestSelectionAudit
        {
            Files = listed,
            TotalMatchedFiles = ordered.Length,
            TotalSeconds = ordered.Sum(file => file.EstimatedSeconds),
            SelectedFiles = run.Length,
            SelectedSeconds = run.Sum(file => file.EstimatedSeconds),
            TimeLimitMinutes = DotNetReviewBudget.DefaultLimitMinutes,
        };
    }

    // Prioritise actual runs while keeping a partial class together for calculations.
    // Mandatory rows are independent, even though they all have rank zero.
    private static ImpactedTestFileAudit[] ListedFiles(ImpactedTestFileAudit[] ordered)
    {
        var kept = new List<ImpactedTestFileAudit>(ImpactedTestSelectionAudit.FileCap);
        foreach (var group in ordered.OrderByDescending(file => file.Selected)
                     .GroupBy(file => (file.Order, Path: file.PartOfChange ? file.Path : null)))
        {
            if (kept.Count + group.Count() > ImpactedTestSelectionAudit.FileCap) break;
            kept.AddRange(group);
        }
        return kept.OrderBy(file => file.Order).ToArray();
    }

    internal static IEnumerable<(VerifyCommand? Command, string[] Classes)> ReviewBatches(
        VerifyPlan declared, DotNetBuiltProjects built, string project, IEnumerable<string> classes)
    {
        // Reserve the actual baseline filter, including the machine-bound exclusion.
        var batch = new List<string>();
        var length = 0;
        foreach (var name in classes)
        {
            var term = "FullyQualifiedName~|".Length + name.Length;
            if (batch.Count > 0 && length + term > DotNetReferenceSelectionPlanner.MaxFilterCharacters)
            {
                yield return (Invocation(batch), batch.ToArray());
                batch.Clear();
            }
            if (batch.Count == 0)
                length = ReviewBaseChecks.ExplicitFilter(Invocation([name])?.Command ?? "")?.Length ?? term;
            else
                length += term;
            batch.Add(name);
        }
        if (batch.Count > 0) yield return (Invocation(batch), batch.ToArray());

        VerifyCommand? Invocation(List<string> names)
            => DeterministicTestScope.DotNetProjectCommand(declared, built, project, names, excludeMachineBound: true);
    }

    /// <summary>Applied only by the fast coding-review entry point, after fallback.</summary>
    internal static StagedVerifyPlan WithReviewBase(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedFiles,
        IReadOnlyDictionary<string, string>? frontendTree = null, List<ReviewBaseChecks.Warning>? warnings = null,
        int reviewBaseReaderVersion = ReviewBaseChecks.ReaderVersion,
        ReviewBaseChecks.InventorySnapshot? inventory = null, bool resumingHold = false)
    {
        selection = ReviewBaseChecks.Apply(repositoryPath, declared, selection, changedFiles, reviewBaseReaderVersion,
            inventory, warnings, resumingHold);
        var angular = FrontendWorkPackagePlanner.Plan(repositoryPath, changedFiles ?? [], frontendTree)
            is { } slice ? slice with { TestScope = FrontendWorkPackagePlanner.ReviewScope } : null;
        if (angular is null)
            return !FrontendWorkPackagePlanner.TouchesFrontend(changedFiles) ? selection
                : DeterministicTestScope.WithDigest(selection with
                {
                    Audit = selection.Audit with
                    {
                        Reasons = [.. selection.Audit.Reasons,
                            "frontend: no Angular invocation could be derived from the test script and matching unit specs; missing execution evidence"],
                    },
                });
        var replaced = selection.Commands.Where(command => FrontendWorkPackagePlanner.IsBroadFrontendTest(command)
            || (command.Kind == VerifyCommandKind.Test && command.WorkingSubdir == "frontend"
                && command.Command.Contains("--include", StringComparison.Ordinal))).ToArray();
        var commands = selection.Commands.Except(replaced).Append(angular).ToArray();
        var tests = commands.Where(command => command.Kind == VerifyCommandKind.Test).ToArray();
        var candidate = new TestSelectionCandidate("review-angular", angular, [angular.SelectionReason!]);
        return DeterministicTestScope.WithDigest(selection with
        {
            Commands = commands,
            Audit = selection.Audit with
            {
                Level = TestExecutionLevels.WorkPackage,
                SelectedCommands = tests.Select(TestSelectionPlanner.Describe).ToArray(),
                SelectedSuites = selection.Audit.SuiteCommands.Where(suite => tests.Any(test => test.Command == suite.Value))
                    .Select(suite => suite.Key).ToArray(),
                OmittedSuites = selection.Audit.SuiteCommands.Where(suite => !tests.Any(test => test.Command == suite.Value))
                    .Select(suite => suite.Key).ToArray(),
                Candidates = [.. selection.Audit.Candidates.Where(item => !replaced.Contains(item.Command)), candidate],
                SelectedCandidateIds = [.. selection.Audit.SelectedCandidateIds.Where(id =>
                    !selection.Audit.Candidates.Any(item => item.Id == id && replaced.Contains(item.Command))), candidate.Id],
                OmittedTestCommands = selection.Audit.OmittedTestCommands.Concat(declared.Commands
                    .Where(FrontendWorkPackagePlanner.IsBroadFrontendTest).Select(TestSelectionPlanner.Describe)).Distinct().ToArray(),
                Reasons = [.. selection.Audit.Reasons, angular.SelectionReason!],
            },
        });
    }

    public static StagedVerifyPlan Plan(
        string repositoryPath,
        VerifyPlan verifyPlan,
        IReadOnlyList<string>? changedFiles,
        IReadOnlyDictionary<string, string>? statuses,
        TestExecutionPolicy? policy,
        DotNetReferenceSelection? referenceSelection)
    {
        var shared = ProjectAffectedVerifyPlanner.TryPlan(repositoryPath, verifyPlan,
            changedFiles, Lane, TestExecutionLevels.WorkPackage);
        if (shared is not null) return shared;
        var generated = policy?.FolderToTestProjects is { Count: > 0 }
            ? null
            : GeneratedTestProjectMap.Generate(repositoryPath, verifyPlan);
        var scoped = DeterministicTestScope.Plan(repositoryPath, verifyPlan, changedFiles, statuses,
            policy, Lane, TestExecutionLevels.WorkPackage, generated, referenceSelection);
        if (scoped.Audit.FullSuiteRequired) return scoped;

        var fast = FastCheckPlanner.Plan(repositoryPath, verifyPlan, changedFiles ?? []);
        var commands = scoped.Commands.Where(command => command.Kind != VerifyCommandKind.Test)
            .Concat(fast.Commands)
            .Concat(scoped.Commands.Where(command => command.Kind == VerifyCommandKind.Test))
            .ToList();
        return DeterministicTestScope.WithDigest(new StagedVerifyPlan(commands, scoped.Audit with
        {
            Reasons = scoped.Audit.Reasons.Concat(fast.Reasons).ToList(),
        }), statuses);
    }
}
