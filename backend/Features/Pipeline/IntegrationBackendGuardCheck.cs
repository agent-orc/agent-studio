using System.Text.Json;

namespace AgentStudio.Pipeline;

/// <summary>Evidence for the two backend scanner classes on the publishable tree.</summary>
public sealed record IntegrationBackendGuardEvidence(
    string Tree, string Filter, string? ToolchainIdentity, string Artifact,
    long? TestMs, GateTestCounts? Counts, IReadOnlyCollection<string> Classes,
    IReadOnlyList<string> FailedTests, bool Passed);

internal static class IntegrationBackendGuardCheck
{
    internal const string ConfigKey = "Pipeline:FastIntegrationBackendGuards";
    internal const string Project = "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj";
    private const string CliClass = "AgentStudio.Tests.CliInvocationCentralizationGuardTests";
    private const string WikiClass = "AgentStudio.Tests.WikiPathCentralizationGuardTests";
    internal const string Filter = "(Category!=MachineBound)&(FullyQualifiedName~" + CliClass
        + ".|FullyQualifiedName~" + WikiClass + ".)";
    internal const string SolutionBuild = "dotnet build agent-taskboard.sln --no-restore";
    internal static readonly IReadOnlyList<string> TestClasses = [CliClass, WikiClass];
    internal static readonly VerifyCommand Command = new(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "",
        $"dotnet test {Project} --no-build --filter \"{Filter}\"")
    {
        TestScope = GuardFirstGatePlan.GuardScope,
        SelectionReason = "Fast integration backend scanner pilot",
    };
    internal static readonly VerifyCommand TestProjectBuild = new(VerifyEcosystem.DotNet, VerifyCommandKind.Build, "",
        $"dotnet build {Project} --no-restore");

    /// <summary>The scanner step with the resources of the declared command for its test project.</summary>
    internal static VerifyCommand Bound(VerifyPlan? plan)
        => plan is null ? Command : Command with { Stage = DeterministicTestScope.DotNetProjectCommand(plan, Project, null)?.Stage };

    internal static bool IsEnabled(IConfiguration? configuration)
        => configuration?.GetValue<bool>(ConfigKey) == true;

    internal static bool AppliesTo(string repository, IReadOnlyList<string> paths)
        => File.Exists(Path.Combine(repository, Project)) && paths.Any(TouchesBackend);

    private static bool TouchesBackend(string path)
        => path.StartsWith("backend.Tests/", StringComparison.Ordinal)
            || path is "global.json" or "NuGet.config" or "nuget.config"
            || (Path.GetExtension(path) is ".cs" or ".csproj" or ".props" or ".targets"
                    or ".sln" or ".slnx" or ".slnf" or ".json" or ".yaml" or ".yml"
                && (path.StartsWith("backend/", StringComparison.Ordinal)
                    || path.StartsWith("contracts/", StringComparison.Ordinal)
                    || path.StartsWith("orchestration-decisions/", StringComparison.Ordinal)
                    || path.StartsWith("git-library/", StringComparison.Ordinal)
                    || path.StartsWith("testsupport/", StringComparison.Ordinal)
                    || !path.Contains('/') && Path.GetExtension(path) is ".props" or ".targets" or ".sln" or ".slnx" or ".slnf"));

    internal static BuildTestGateResult RequireEvidence(BuildTestGateResult result, string expectedSha, string tree)
        => !PreDevelopBuildGate.IsGreen(result) || (result.Verdict == BuildTestGateVerdict.Ok
                && string.Equals(result.TestedSha, expectedSha, StringComparison.OrdinalIgnoreCase)
                && HasProof(result, tree, result.ToolchainIdentity))
            ? result
            : result with
            {
                Verdict = BuildTestGateVerdict.Fail,
                FailureKind = BuildTestGateFailureKind.Environment,
                Reason = "The exact integration tree has no passing backend scanner result.",
            };

    internal static bool HasProof(BuildTestGateResult result, string tree, string? toolchain)
        => result.BackendGuards is { Passed: true, TestMs: >= 0 } evidence
            && !string.IsNullOrWhiteSpace(toolchain) && toolchain != "n/a"
            && result.ToolchainIdentity == toolchain && evidence.ToolchainIdentity == toolchain
            && evidence.Tree == tree && evidence.Filter == Filter
            && evidence.Classes is { } classes && Complete(evidence.Counts, classes)
            && evidence.FailedTests is { Count: 0 };

    internal static bool Complete(GateTestCounts? counts, IReadOnlyCollection<string> classes)
        => counts is { Total: >= 2, Failed: 0, Skipped: 0 } && counts.Passed == counts.Total
            && classes.Count == TestClasses.Count && TestClasses.All(classes.Contains);

    internal static IntegrationBackendGuardEvidence Evidence(string tree, string? toolchain, string artifact,
        BuildTestGateProcessEvidence? process)
    {
        var report = process?.TestReport;
        return new(tree, Filter, toolchain, artifact,
            process is null ? null : (long)(process.CompletedAtUtc - process.StartedAtUtc).TotalMilliseconds,
            report?.Counts, report?.Classes ?? [], report?.FailedTests ?? [],
            process is { ExitCode: 0, TimedOut: false, Cancelled: false, LaunchError: null, FailedTestsObserved: false }
                && report is { AbortedOutcome: null } && Complete(report.Counts, report.Classes));
    }

    // The marker shares the worker's existing warm-worktree lease and lifetime.
    // Consume before any preparation or command can change the ignored build outputs.
    // Both paths follow Project, so moving the guard classes to another test
    // project (scripts/split-backend-tests.py, AGT-4750) only changes Project.
    internal static string MarkerPath(string workspace) => Path.Combine(OutputFolder(workspace), "integration-build.json");
    internal static string AssemblyPath(string workspace) => Path.Combine(OutputFolder(workspace),
        "Debug", "net10.0", Path.GetFileNameWithoutExtension(Project) + ".dll");
    private static bool HasAssembly(string workspace) => File.Exists(AssemblyPath(workspace));
    private static string OutputFolder(string workspace)
        => Path.Combine(workspace, Path.GetDirectoryName(Project)!, "bin");

    internal sealed record BuildArtifact(string Tree, string ToolchainIdentity, IReadOnlyList<string> Commands);

    internal static BuildArtifact? TakeArtifact(string workspace, bool allowReuse)
    {
        var path = MarkerPath(workspace);
        try
        {
            return allowReuse && File.Exists(path) && HasAssembly(workspace)
                ? JsonSerializer.Deserialize<BuildArtifact>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Fast integration build marker is unreadable");
            return null;
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException ex)
            {
                SilentCatch.Note(ex, "Fast integration build marker directory does not exist");
            }
        }
    }

    internal static void RecordArtifact(string workspace, string tree, string toolchain, IReadOnlyList<string> commands)
    {
        if (HasAssembly(workspace))
            File.WriteAllText(MarkerPath(workspace), JsonSerializer.Serialize(new BuildArtifact(tree, toolchain, commands)));
    }
}
