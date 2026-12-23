using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>Which stack a derived verify command belongs to.</summary>
public enum VerifyEcosystem
{
    /// <summary>A bare, auto-discovering <c>dotnet</c> command run at the repo root.</summary>
    DotNet,

    /// <summary>An <c>npm</c> script command run in a package.json directory.</summary>
    Node,

    /// <summary>A verbatim command taken from an explicit build profile.</summary>
    Custom,
}

/// <summary>What a derived verify command checks.</summary>
public enum VerifyCommandKind
{
    Build,
    Test,
    Lint,
}

/// <summary>Shell contract for a verification command.</summary>
public enum VerifyCommandShell
{
    /// <summary>Use the host shell for convention-derived tool commands.</summary>
    Platform,

    /// <summary>
    /// Use <c>bash -lc</c>. Explicit build-profile commands use the same shell
    /// as the build-profile validation dry-run on every host.
    /// </summary>
    Bash,
}

/// <summary>
/// One derived verify command: the shell command plus the repo-relative working
/// directory it runs in. Deliberately a plain shell string so the same shape
/// carries both an auto-discovered <c>dotnet build</c> and an explicit
/// build-profile command verbatim.
/// </summary>
public sealed record VerifyCommand(
    VerifyEcosystem Ecosystem,
    VerifyCommandKind Kind,
    string WorkingSubdir,
    string Command)
{
    /// <summary>The resource declaration bound to this command, when supplied.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProjectExecutionStage? Stage { get; init; }

    /// <summary>Shell used to execute the command.</summary>
    public VerifyCommandShell Shell { get; init; } = VerifyCommandShell.Platform;

    /// <summary>Coverage scope stamped by the staged test selector.</summary>
    public string TestScope { get; init; } = "not-test";

    /// <summary>
    /// False only for continuous baseline tests during a work-package run. A
    /// red baseline is recorded as a separate finding and does not charge the
    /// current card for unrelated project debt.
    /// </summary>
    public bool BlocksWorkPackage { get; init; } = true;

    /// <summary>Human-readable selection provenance persisted with the gate.</summary>
    public string? SelectionReason { get; init; }

    public ReviewTestSelectionDto? RequiredTests { get; init; }
}

/// <summary>The derived verify plan plus where it came from (for logs / the verdict).</summary>
public sealed record VerifyPlan(IReadOnlyList<VerifyCommand> Commands, string Source)
{
    /// <summary>Commands came from the repository definition at the subject commit.</summary>
    public const string SourceProjectDefinition = "project.yml";

    /// <summary>An explicit build profile supplied the build/test commands (the override).</summary>
    public const string SourceBuildProfile = "build-profile";

    /// <summary>Commands were derived from the repo layout (.sln/.csproj, package.json scripts).</summary>
    public const string SourceAutoDiscovery = "auto-discovery";

    /// <summary>Nothing was derivable; the gate runs without a build check (honest fallback).</summary>
    public const string SourceNone = "none";

    public bool IsEmpty => Commands.Count == 0;
    public string? Revision { get; init; }
    public IReadOnlyList<ProjectDefinitionIssue> StageIssues { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string> Environment { get; init; } = TestEnvelope.EmptyEnvironment;
    public string? Prepare { get; init; }
    internal ProjectExecutionDefinition? Definition { get; init; }
    internal bool HasStageDeclarations => Commands.Any(command => command.Stage is not null);

    /// <summary>The plan command with the same kind, directory and text, which carries its stage binding.</summary>
    internal VerifyCommand? Listed(VerifyCommand command)
        => Commands.FirstOrDefault(candidate => candidate.Kind == command.Kind
            && string.Equals(candidate.WorkingSubdir, command.WorkingSubdir, StringComparison.Ordinal)
            && string.Equals(candidate.Command.Trim(), command.Command.Trim(), StringComparison.Ordinal));

    internal string? MeasurementRevision(ProjectExecutionStage stage)
    {
        if (stage.Resources?.MeasuredFloorBytes is null) return null;
        var group = stage.Resources.MeasurementGroup;
        var members = group is null ? [stage] : Commands.Select(command => command.Stage)
            .OfType<ProjectExecutionStage>().Where(candidate => candidate.Resources?.MeasurementGroup == group)
            .OrderBy(candidate => candidate.Id, StringComparer.Ordinal).ToArray();
        var declaration = JsonSerializer.SerializeToUtf8Bytes(members.Select(member => new
        {
            Stage = member with { Environment = TestEnvelope.EmptyEnvironment },
            Environment = ProjectExecutionStagePolicy.MergeEnvironment(Environment, member)
                .OrderBy(pair => pair.Key, StringComparer.Ordinal),
        }));
        return Convert.ToHexStringLower(SHA256.HashData(declaration));
    }
}

/// <summary>
/// Pure planner (AGT-2065) that derives the deterministic verify set for a repo
/// instead of hardcoding a Studio-specific command. Convention over settings
/// (the house rule):
/// <list type="number">
///   <item>A valid repository definition supplies the command and stage declarations.</item>
///   <item>Otherwise an explicit <see cref="BuildProfile"/> can supply build and test commands.</item>
///   <item>Otherwise the commands are auto-discovered from the repo layout: a
///     <c>.sln</c>/<c>.slnx</c>/<c>.csproj</c> at the repo root yields bare
///     <c>dotnet build</c> and, when tests exist or cannot be determined,
///     <c>dotnet test</c> (no hardcoded project path); a <c>package.json</c> (root or one level deep) yields
///     <c>npm run build</c> / <c>npm test</c> / <c>npm run lint</c> for whichever
///     of those scripts the manifest actually declares. A repo with both gets
///     both.</item>
///   <item>When nothing is derivable the plan is empty (<see cref="VerifyPlan.SourceNone"/>)
///     so the caller can run the gate without a build check and say so, rather
///     than fail against a path that does not exist.</item>
/// </list>
/// The Studio-specific hardcode (<c>backend/OrchestratorApi.csproj</c>) broke on
/// every new project whose layout differed (TE-2, 2026-07-10); deriving per repo
/// fixes that at the root.
/// </summary>
public static class VerifyCommandPlanner
{
    /// <summary>
    /// A compiled delivery always has a build gate, even when its project
    /// definition declares tests but no build command. The result checkout runs
    /// the command; the planning checkout only locates its project or package.
    /// </summary>
    public static VerifyPlan WithCompiledBuild(
        string repositoryPath, VerifyPlan plan, IReadOnlyList<string>? changedFiles)
    {
        if (plan.Commands.Any(command => command.Kind == VerifyCommandKind.Build)) return plan;
        var dotNetTouched = DotNetWorkPackagePlanner.TouchesDotNet(changedFiles);
        var nodeFiles = (changedFiles ?? []).Where(IsNodeBuildInput).ToArray();
        if (!dotNetTouched && nodeFiles.Length == 0) return plan;

        var root = Directory.Exists(repositoryPath) ? repositoryPath : string.Empty;
        var builds = new List<VerifyCommand>();
        if (dotNetTouched)
        {
            var solution = root.Length == 0 ? null : Directory.EnumerateFiles(root)
                .Where(path => Path.GetExtension(path) is ".sln" or ".slnx")
                .Order(StringComparer.Ordinal).FirstOrDefault();
            var targets = solution is not null
                ? [Path.GetFileName(solution)]
                : (changedFiles ?? []).Where(path => DotNetWorkPackagePlanner.TouchesDotNet([path]))
                    .Select(path => FindProject(root, path))
                    .Where(path => path is not null)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Cast<string>().ToArray();
            var commands = targets.Length == 0 ? ["dotnet build"]
                : targets.Select(path => $"dotnet build \"{path}\"").ToArray();
            builds.AddRange(commands.Select(command => new VerifyCommand(
                VerifyEcosystem.DotNet, VerifyCommandKind.Build, "", command)));
        }
        builds.AddRange(nodeFiles.Select(path => FindPackage(root, path) ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(subdir => new VerifyCommand(
                VerifyEcosystem.Node, VerifyCommandKind.Build, subdir, "npm run build")));
        return plan with
        {
            Commands = builds.Concat(plan.Commands).ToArray(),
        };
    }

    private static bool IsNodeBuildInput(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".ts" or ".tsx" or ".jsx"
            or ".vue" or ".svelte" or ".scss" or ".sass" or ".less";

    private static string? FindPackage(string root, string relativePath)
    {
        if (root.Length == 0) return null;
        var directory = Path.GetDirectoryName(Path.Combine(root, relativePath))!;
        while (directory.StartsWith(root + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase) || directory == root)
        {
            if (File.Exists(Path.Combine(directory, "package.json")))
            {
                var relative = Path.GetRelativePath(root, directory).Replace('\\', '/');
                return relative == "." ? "" : relative;
            }
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
        return null;
    }

    private static string? FindProject(string root, string relativePath)
    {
        if (relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return relativePath.Replace('\\', '/');
        if (root.Length == 0) return null;
        var directory = Path.GetDirectoryName(Path.Combine(root, relativePath))!;
        while (directory.StartsWith(root + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase) || directory == root)
        {
            var project = (Directory.Exists(directory)
                    ? Directory.EnumerateFiles(directory, "*.csproj") : [])
                .Order(StringComparer.Ordinal).FirstOrDefault();
            if (project is not null) return Path.GetRelativePath(root, project).Replace('\\', '/');
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
        return null;
    }

    /// <summary>
    /// The npm default "no test specified" placeholder. Treated as "no test
    /// script" so a scaffolded manifest does not turn the gate red spuriously.
    /// </summary>
    private const string NpmDefaultTestMarker = "no test specified";

    /// <summary>
    /// Directory names skipped during the one-level package.json scan so the
    /// discovery stays bounded and convention-driven, never a full tree walk.
    /// </summary>
    private static readonly HashSet<string> IgnoredScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "dist", "out", "build",
        "target", "packages", "vendor", "coverage", "test-results",
    };

    /// <summary>
    /// Derives the ordered verify plan for <paramref name="repositoryPath"/>. An
    /// explicit <paramref name="profile"/> with build/test commands takes
    /// precedence over discovery when there is no valid repository definition.
    /// </summary>
    public static VerifyPlan Plan(string repositoryPath, BuildProfile? profile)
        => Plan(repositoryPath, profile, ProjectDefinitionReader.ReadWorkspace(repositoryPath));

    internal static VerifyPlan PlanAtRevision(string repositoryPath, BuildProfile? profile, string revision)
    {
        const string definitionPath = ProjectPreparationPaths.Definition;
        var files = AgentStudio.Git.GitService.ReadTextFilesAtRevision(repositoryPath, revision, [definitionPath]);
        if (files.Failure is { } failure)
            return new VerifyPlan([], VerifyPlan.SourceNone)
            {
                Revision = revision,
                StageIssues = [new(definitionPath, "stage-definition-unreadable", failure)],
            };
        var definition = files.Files.GetValueOrDefault(definitionPath) is { } yaml
            ? ProjectDefinitionReader.ParseForRuntime(yaml, path => TrackedRepositoryFiles.RunGit(
                repositoryPath, ["cat-file", "-e", $"{revision}:{path}"], out _))
            : null;
        return Plan(repositoryPath, profile, definition) with { Revision = revision };
    }

    internal static string? ReadRevision(string repositoryPath)
        => Directory.Exists(repositoryPath) && TrackedRepositoryFiles.RunGit(repositoryPath,
            ["rev-parse", "--verify", "HEAD"], out var revision) && RemoteBuildTestGateRunner.ValidSha(revision.Trim())
            ? revision.Trim() : null;

    internal static VerifyPlan Plan(string repositoryPath, BuildProfile? profile,
        ProjectDefinitionReadResult? repositoryDefinition)
    {
        var stageIssues = repositoryDefinition?.Issues.Where(issue =>
            issue.Path == "stages" || issue.Path.StartsWith("stages[", StringComparison.Ordinal)
            || repositoryDefinition.Parsed?.Stages.Count > 0).ToArray() ?? [];
        if (stageIssues.Length > 0)
            return new VerifyPlan([], VerifyPlan.SourceProjectDefinition) { StageIssues = stageIssues };
        if (repositoryDefinition is { IsValid: true, Definition: { } definition })
        {
            var commands = new List<VerifyCommand>();
            commands.AddRange(definition.Commands.Build.Select(command =>
                new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Build, "", command)
                {
                    Shell = VerifyCommandShell.Bash,
                }));
            commands.AddRange(definition.Commands.Test.Select(command =>
                new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Test, "", command)
                {
                    Shell = VerifyCommandShell.Bash,
                }));
            commands.AddRange(definition.Commands.Lint.Select(command =>
                new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Lint, "", command)
                {
                    Shell = VerifyCommandShell.Bash,
                }));
            return new VerifyPlan(BindStages(commands, definition.Stages), VerifyPlan.SourceProjectDefinition)
            {
                Environment = definition.Environment,
                Prepare = definition.Commands.Prepare,
                Definition = definition,
            };
        }

        var stages = profile?.Stages ?? [];
        var profileIssues = ProjectExecutionStagePolicy.Validate(stages,
            new ProjectCommandSet(profile?.InstallCmd ?? "", profile?.BuildCmds ?? [], profile?.TestCmds ?? [], []));
        if (profileIssues.Count > 0)
            return new VerifyPlan([], VerifyPlan.SourceBuildProfile) { StageIssues = profileIssues };

        var fromProfile = FromProfile(profile);
        if (fromProfile.Count > 0)
            return new VerifyPlan(BindStages(fromProfile, stages), VerifyPlan.SourceBuildProfile)
            {
                Prepare = profile?.InstallCmd?.Trim(),
            };

        var derived = AutoDiscover(repositoryPath);
        if (derived.Count > 0)
            return new VerifyPlan(derived, VerifyPlan.SourceAutoDiscovery);

        return new VerifyPlan(Array.Empty<VerifyCommand>(), VerifyPlan.SourceNone) { Prepare = profile?.InstallCmd?.Trim() };
    }

    /// <summary>
    /// True when <paramref name="profile"/> declares at least one real build
    /// command, i.e. the profile itself is the source of a build check and no
    /// auto-discovery guesswork is involved. Convention instead of a settings
    /// switch: the pre-develop build gate runs exactly for those projects.
    /// </summary>
    public static bool HasProfileBuildCommands(BuildProfile? profile)
        => (profile?.BuildCmds ?? Array.Empty<string>())
            .Any(command => !string.IsNullOrWhiteSpace(command));

    /// <summary>
    /// AGT-3811: true when <see cref="Plan"/> for <paramref name="repositoryPath"/>
    /// yields at least one build or test command, whatever its source:
    /// <c>.agent-studio/project.yml</c>, the central profile, or discovery
    /// (for example a root <c>package.json</c>). A present but invalid
    /// project.yml counts as well, so the gate runs and reports the definition
    /// failure instead of the merge going ungated. Lint alone does not count.
    /// </summary>
    public static bool HasRepositoryBuildOrTestCommands(string? repositoryPath, BuildProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
            return false;
        var definition = ProjectDefinitionReader.ReadWorkspace(repositoryPath);
        if (!definition.IsValid && definition.Issues.Any(issue => issue.Code != "definition-missing"))
            return true;
        return Plan(repositoryPath, profile).Commands
            .Any(command => command.Kind is VerifyCommandKind.Build or VerifyCommandKind.Test);
    }

    /// <summary>
    /// The explicit override: the profile's build commands then its test commands,
    /// verbatim, in declared order. Empty when the profile declares neither (a
    /// profile with only install/lockfile metadata falls through to discovery).
    /// </summary>
    private static IReadOnlyList<VerifyCommand> BindStages(IReadOnlyList<VerifyCommand> commands,
        IReadOnlyList<ProjectExecutionStage> stages)
    {
        if (stages.Count == 0) return commands;
        var byCommand = stages.ToDictionary(stage => (stage.Kind, stage.Command.Trim()));
        return commands.Select(command => command with
        {
            Stage = byCommand.GetValueOrDefault((command.Kind switch
            {
                VerifyCommandKind.Build => ProjectStageKind.Build,
                VerifyCommandKind.Test => ProjectStageKind.Test,
                _ => ProjectStageKind.Lint,
            }, command.Command.Trim())),
        }).ToArray();
    }

    private static IReadOnlyList<VerifyCommand> FromProfile(BuildProfile? profile)
    {
        var cmds = new List<VerifyCommand>();
        if (profile is null) return cmds;

        foreach (var build in profile.BuildCmds ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(build))
                cmds.Add(new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Build, "", build.Trim())
                {
                    Shell = VerifyCommandShell.Bash,
                });

        foreach (var test in profile.TestCmds ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(test))
                cmds.Add(new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Test, "", test.Trim())
                {
                    Shell = VerifyCommandShell.Bash,
                });

        return cmds;
    }

    private static IReadOnlyList<VerifyCommand> AutoDiscover(string repositoryPath)
    {
        var cmds = new List<VerifyCommand>();
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
            return cmds;
        var trackedFiles = TrackedRepositoryFiles.Read(repositoryPath);

        // .NET: a solution or project file at the repo root means a bare,
        // auto-discovering `dotnet build` / `dotnet test` resolves the whole
        // stack. Root-only on purpose - if the only project lives a level down,
        // a root `dotnet build` cannot pick it and we must not pretend it can.
        if (HasDotNetEntryPoint(repositoryPath, trackedFiles))
        {
            var hasTests = DiscoverDotNetTests(repositoryPath, trackedFiles);
            cmds.Add(new VerifyCommand(VerifyEcosystem.DotNet, VerifyCommandKind.Build, "", "dotnet build")
            {
                SelectionReason = hasTests == false ? "dotnet test omitted: no test projects found in the .NET entry point." : null,
            });
            if (hasTests != false)
                cmds.Add(new VerifyCommand(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", "dotnet test"));
        }

        // Node: derive whichever of build / test / lint scripts the manifest
        // actually declares - never invent a script the repo does not define.
        foreach (var subdir in NodePackageDirs(repositoryPath, trackedFiles))
        {
            var manifest = Path.Combine(repositoryPath, subdir, "package.json");
            var scripts = ReadNpmScripts(manifest);

            if (HasScript(scripts, "build"))
                cmds.Add(new VerifyCommand(VerifyEcosystem.Node, VerifyCommandKind.Build, subdir, "npm run build"));
            if (HasScript(scripts, "test"))
                cmds.Add(new VerifyCommand(VerifyEcosystem.Node, VerifyCommandKind.Test, subdir, "npm test"));
            if (HasScript(scripts, "lint"))
                cmds.Add(new VerifyCommand(VerifyEcosystem.Node, VerifyCommandKind.Lint, subdir, "npm run lint"));
        }

        return cmds;
    }

    /// <summary>
    /// False only when every project of the root target is readable and has no
    /// test markers. Unknown targets keep the historical test command.
    /// </summary>
    private static bool? DiscoverDotNetTests(string repositoryPath, IReadOnlySet<string>? trackedFiles)
    {
        try
        {
            var root = Path.GetFullPath(repositoryPath);
            var target = DotNetBuiltProjects.DiscoveredTarget(root);
            if (target is null || !IsTracked(target)
                || DotNetBuiltProjects.ProjectsOf(target) is not { Count: > 0 } projects)
                return null;

            var unknown = false;
            foreach (var project in projects)
            {
                if (!IsTracked(project) || !File.Exists(project))
                {
                    unknown = true;
                    continue;
                }

                var files = TestSelectionPlanner.ImportedBuildFiles(Path.GetDirectoryName(project)!, root)
                    .Append(project);
                // Central package versions alone do not add a package reference.
                // A PackageReference in central props is still a reference.
                var directory = new DirectoryInfo(Path.GetDirectoryName(project)!);
                while (directory is not null)
                {
                    var path = Path.Combine(directory.FullName, "Directory.Packages.props");
                    if (File.Exists(path))
                    {
                        files = files.Append(path);
                        break;
                    }
                    if (directory.FullName == root) break;
                    directory = directory.Parent;
                }

                foreach (var file in files.Where(IsTracked))
                {
                    var doc = XDocument.Load(file);
                    if (doc.Root?.Name.LocalName != "Project")
                    {
                        unknown = true;
                        continue;
                    }
                    foreach (var element in doc.Descendants())
                    {
                        if (element.Name.LocalName == "IsTestProject")
                        {
                            if (bool.TryParse(element.Value.Trim(), out var isTest))
                            {
                                if (isTest) return true;
                            }
                            else
                                unknown = true;
                        }
                        if (element.Name.LocalName == "PackageReference")
                        {
                            var package = element.Attribute("Include")?.Value;
                            if (package is not null && (package.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)
                                || package.Equals("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase)
                                || package.Equals("Microsoft.Testing.Platform.MSBuild", StringComparison.OrdinalIgnoreCase)))
                                return true;
                            if (package?.Contains("$(", StringComparison.Ordinal) == true)
                                unknown = true;
                        }
                        // Arbitrary imports may supply test properties or packages.
                        if (element.Name.LocalName == "Import") unknown = true;
                    }
                    if (doc.Root.Attribute("Sdk")?.Value.StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase) == true)
                        return true;
                }
            }

            return unknown ? null : false;

            bool IsTracked(string path)
            {
                var relative = Path.GetRelativePath(root, path);
                return !Path.IsPathRooted(relative) && relative != ".."
                    && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && TrackedRepositoryFiles.Contains(trackedFiles, relative);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                                   or ArgumentException or NotSupportedException)
        {
            SilentCatch.Note(ex, "VerifyCommandPlanner: dotnet test-project probe");
            return null;
        }
    }

    /// <summary>
    /// True when the repo root carries a solution or project file, so bare
    /// <c>dotnet build</c> / <c>dotnet test</c> at the root resolve it. Enumerates
    /// files once and matches extensions explicitly to dodge the Windows
    /// <c>*.sln</c>-also-matches-<c>*.slnx</c> search-pattern quirk.
    /// </summary>
    internal static bool HasDotNetEntryPoint(string repoRoot)
        => HasDotNetEntryPoint(repoRoot, TrackedRepositoryFiles.Read(repoRoot));

    private static bool HasDotNetEntryPoint(
        string repoRoot,
        IReadOnlySet<string>? trackedFiles)
    {
        if (trackedFiles is not null)
        {
            return trackedFiles.Any(path =>
            {
                if (path.Contains('/')) return false;
                var ext = Path.GetExtension(path);
                return ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase);
            });
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(repoRoot))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "VerifyCommandPlanner: dotnet entry-point probe");
        }
        return false;
    }

    /// <summary>
    /// Repo-relative directories holding a <c>package.json</c>: the repo root plus
    /// each immediate child directory (frontend/, web/, ...). Bounded to one level
    /// and skips dependency / build-output folders.
    /// </summary>
    internal static IReadOnlyList<string> NodePackageDirs(string repoRoot)
        => NodePackageDirs(repoRoot, TrackedRepositoryFiles.Read(repoRoot));

    internal static IReadOnlyList<string> NodePackageDirs(
        string repoRoot,
        IReadOnlySet<string>? trackedFiles)
    {
        var dirs = new List<string>();
        if (TrackedRepositoryFiles.Contains(trackedFiles, "package.json")
            && File.Exists(Path.Combine(repoRoot, "package.json")))
            dirs.Add("");

        if (trackedFiles is not null)
        {
            dirs.AddRange(trackedFiles
                .Where(path => path.EndsWith("/package.json", StringComparison.OrdinalIgnoreCase))
                .Select(path => path[..^"/package.json".Length])
                .Where(path => !path.Contains('/'))
                .Where(path => !path.StartsWith('.') && !IgnoredScanDirs.Contains(path))
                .Where(path => File.Exists(Path.Combine(repoRoot, path, "package.json")))
                .Order(StringComparer.OrdinalIgnoreCase));
            return dirs;
        }

        IEnumerable<string> children;
        try { children = Directory.EnumerateDirectories(repoRoot); }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "VerifyCommandPlanner: package.json child scan");
            return dirs;
        }

        foreach (var child in children)
        {
            var name = Path.GetFileName(child);
            if (string.IsNullOrEmpty(name) || name.StartsWith('.') || IgnoredScanDirs.Contains(name))
                continue;
            if (File.Exists(Path.Combine(child, "package.json")))
                dirs.Add(name);
        }
        return dirs;
    }

    /// <summary>Reads the <c>scripts</c> map from a package.json (name -> command).</summary>
    internal static IReadOnlyDictionary<string, string> ReadNpmScripts(string packageJsonPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(packageJsonPath)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in scripts.EnumerateObject())
                    map[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : "";
            }
        }
        catch (Exception ex)
        {
            // An unreadable / invalid manifest derives nothing from node - honest,
            // not a crash. The dotnet branch (if any) still stands on its own.
            SilentCatch.Note(ex, "VerifyCommandPlanner: package.json parse");
        }
        return map;
    }

    internal static bool HasScript(IReadOnlyDictionary<string, string> scripts, string name)
    {
        if (!scripts.TryGetValue(name, out var body) || string.IsNullOrWhiteSpace(body))
            return false;
        // Skip the scaffolded npm placeholder test so it never turns the gate red.
        if (body.Contains(NpmDefaultTestMarker, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }
}

/// <summary>
/// Reads the Git index inventory used by plan discovery. A non-Git directory
/// keeps the legacy filesystem behavior for standalone dry runs and fixtures;
/// a Git checkout fails closed to tracked files so working-tree debris can
/// never enter an immutable review plan.
/// </summary>
internal static class TrackedRepositoryFiles
{
    public static IReadOnlySet<string>? Read(string repositoryPath)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
            return null;

        if (!RunGit(repositoryPath, ["rev-parse", "--is-inside-work-tree"], out var inside)
            || !string.Equals(inside.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            return HasGitMetadataAncestor(repositoryPath)
                ? new HashSet<string>(PathComparer)
                : null;

        if (!RunGit(repositoryPath, ["ls-files", "-z", "--cached"], out var output))
            return new HashSet<string>(PathComparer);

        return output
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(path => path.Length > 0)
            .ToHashSet(PathComparer);
    }

    public static bool Contains(IReadOnlySet<string>? trackedFiles, string relativePath)
        => trackedFiles is null || trackedFiles.Contains(Normalize(relativePath));

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    private static bool HasGitMetadataAncestor(string repositoryPath)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(repositoryPath));
             directory is not null;
             directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker)) return true;
        }
        return false;
    }

    internal static bool RunGit(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        out string output)
    {
        output = string.Empty;
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = repositoryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            var result = AgentStudio.Git.GitProcessBoundary.Run(
                start, timeout: AgentStudio.Git.GitProcessBoundary.LongOperationTimeout);
            output = result.StandardOutput;
            return result.Success;
        }
        catch (Exception exception)
        {
            SilentCatch.Note(exception, "VerifyCommandPlanner: tracked Git inventory");
            return false;
        }
    }
}
