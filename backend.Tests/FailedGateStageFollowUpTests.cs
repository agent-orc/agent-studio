using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Review;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// REV-5 and PRE-42: a build-failure follow-up names the declared stage that
/// failed and its command; without a known stage the text stays unchanged.
/// </summary>
public sealed class FailedGateStageFollowUpTests : IDisposable
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "failed-stage-" + Guid.NewGuid().ToString("N"));

    public FailedGateStageFollowUpTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void StudioDeclaration_FailedBackendBuild_NamesTheStageAndItsCommand()
    {
        var result = Failed(ranFrontend: true,
            Process("frontend-build", "npm run build", GateStageOutcome.Passed),
            Process("backend-build", "dotnet build backend/OrchestratorApi.csproj -c Release", GateStageOutcome.Failed));

        var followUp = ReviewDecisionOrchestrator.BuildBuildTestGateFollowUp(result);

        Assert.StartsWith(
            "Auto-review re-opened this task because the deterministic build/test gate failed. "
            + "The stage `backend-build` failed. Run `dotnet build backend/OrchestratorApi.csproj -c Release` to reproduce it. "
            + "Do not rely on the previous self-reported Success. Fix only the current task diff, "
            + "run that command, and end with [[TASK_DONE]] once the gate is green.\n\n",
            followUp);
        Assert.DoesNotContain("npm run build", followUp);

        var continuation = FixRoundPrompt(result);
        Assert.Contains("The stage `backend-build` failed. Run `dotnet build backend/OrchestratorApi.csproj -c Release` to reproduce it.", continuation);
        Assert.DoesNotContain("scripts/agent-check.sh", continuation);
    }

    [Fact]
    public void NodeOnlyProject_FailedBuild_CarriesNoDotNetCommand()
    {
        var result = Failed(ranFrontend: true,
            Process("install", "npm ci", GateStageOutcome.Passed, phase: "preparation"),
            Process("web-build", "npm run build", GateStageOutcome.Failed));

        var followUp = ReviewDecisionOrchestrator.BuildBuildTestGateFollowUp(result);
        var continuation = FixRoundPrompt(result);

        foreach (var text in new[] { followUp, continuation })
        {
            Assert.Contains("The stage `web-build` failed. Run `npm run build` to reproduce it.", text);
            Assert.DoesNotContain("dotnet", text);
            Assert.DoesNotContain("OrchestratorApi.csproj", text);
            Assert.DoesNotContain("scripts/agent-check.sh", text);
        }
    }

    [Fact]
    public void UnknownStage_KeepsTheExactPreviousText()
    {
        // A legacy (undeclared) stage receipt, as written for a plan without stages.
        var legacy = Failed(ranFrontend: true,
            Process("legacy-0123", "dotnet build backend/OrchestratorApi.csproj", GateStageOutcome.Failed, declared: false));

        Assert.Equal(
            "Auto-review re-opened this task because the deterministic build/test gate failed. "
            + "Do not rely on the previous self-reported Success. Fix only the current task diff, "
            + "run `dotnet build backend/OrchestratorApi.csproj` and `npm run build` from `frontend/`, "
            + "and end with [[TASK_DONE]] once the gate is green.\n\n"
            + "Truncated build/test output:\n```\nerror CS1002\n```",
            ReviewDecisionOrchestrator.BuildBuildTestGateFollowUp(legacy));
        Assert.Equal(
            "Auto-review re-opened this task because the deterministic build/test gate failed. "
            + "Do not rely on the previous self-reported Success. Fix only the current task diff, "
            + "run `dotnet build backend/OrchestratorApi.csproj`, "
            + "and end with [[TASK_DONE]] once the gate is green.\n\n"
            + "Truncated build/test output:\n```\nerror CS1002\n```",
            ReviewDecisionOrchestrator.BuildBuildTestGateFollowUp(Failed(ranFrontend: false)));

        var continuation = FixRoundPrompt(legacy);
        Assert.Equal(FixRoundPrompt(failedStage: null), continuation);
        Assert.Contains(
            "Resolve the recorded failure on this same task. "
            + "Build, run the test classes that cover the change plus new or changed tests, "
            + "run the guard tests on every .NET test project (filter \"FullyQualifiedName~.Architecture.|Category=Guard\") "
            + "and the project's lint commands, and leave whole test projects to the gates. "
            + "Use the worktree's `scripts/agent-check.sh` for supported checks when available. "
            + "Search its finished log if the summary leaves a failure unresolved. "
            + "Then publish the corrected delivery. ",
            continuation);
        Assert.Null(IntegrationGateReceipts.ReadFailedStage(_folder, "post-steps/missing.log"));
    }

    /// <summary>Records the gate receipt and composes the fix round from it, as the gate router does.</summary>
    private string FixRoundPrompt(BuildTestGateResult result)
    {
        IntegrationGateReceipts.Record(_folder, IntegrationGateJournal.PreDevelopBuildGateStep, result);
        var evidenceRef = Path.GetRelativePath(_folder,
            Directory.GetFiles(Path.Combine(_folder, "post-steps"), IntegrationGateJournal.PreDevelopBuildGateStep + "-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc).First());
        return FixRoundPrompt(IntegrationGateReceipts.ReadFailedStage(_folder, evidenceRef));
    }

    private static string FixRoundPrompt(FailedGateStage? failedStage)
        => GateFailureFixRoundPrompt.Build(
            "AGT-4995", "refs/heads/task/AGT-4995", Sha, "develop",
            IntegrationGateJournal.PreDevelopBuildGateStep,
            new GateFailureTriage(GateFailureClasses.Product, null, "items:abc", ["build"],
                "The delivery's own build fails.", null, []),
            evidenceRef: null,
            failedStage);

    private static BuildTestGateResult Failed(bool ranFrontend, params BuildTestGateProcessEvidence[] processes)
        => new(BuildTestGateVerdict.Fail, 1, 0, "error CS1002", "build failed", true, ranFrontend)
        {
            ExpectedSha = Sha,
            TestedSha = Sha,
            Processes = processes,
        };

    private static BuildTestGateProcessEvidence Process(
        string stageId, string command, GateStageOutcome outcome, string phase = "verification", bool declared = true)
        => new()
        {
            Phase = phase,
            Command = command,
            ExitCode = outcome == GateStageOutcome.Passed ? 0 : 1,
            Stage = new GateStageEvidence("studio", "rev", stageId, "host", "declared",
                declared ? ".agent-studio/project.yml" : null,
                null, null, null, null, 0, 0, null, 0, 0, outcome),
        };
}
