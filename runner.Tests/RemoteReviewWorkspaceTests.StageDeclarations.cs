using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed partial class RemoteReviewWorkspacePreparationTests : RemoteReviewWorkspaceTests
{
    /// <summary>
    /// AGT-4990: a review command whose execution stage declares memory and
    /// environment is admitted with that memory and starts with the stage
    /// variables over the tree-level declaration. Runner-owned variables keep
    /// their value. A command without declarations, and a command read from a
    /// plan written before the fields existed, run with the tree-level
    /// environment and the host envelope as before.
    /// </summary>
    [Fact]
    public async Task Stage_declared_memory_and_environment_apply_to_their_command_only()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = """
                schemaVersion: 1
                stack: [dotnet]
                commands:
                  prepare: .agent-studio/prepare
                  test: [echo test]
                environment:
                  TREE_MARKER: tree
                  SHARED_MARKER: tree
                """,
            [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/stage-declarations", "product.txt", "subject product");
        var output = Path.Combine(_root, "stage-output");
        Directory.CreateDirectory(output);
        string[] Report(string name) => ["-c",
            $"printf '%s|%s|%s|%s\\n' \"$TREE_MARKER\" \"${{STAGE_MARKER:-unset}}\" \"$SHARED_MARKER\" \"$AGENT_REVIEW_PORT_BASE\" > '{Path.Combine(output, name)}'"];
        var declared = new ReviewCommandDto("verify-stage", "build-tests", PosixShell.RequirePath(), Report("stage"))
        {
            StageMemory = new ReviewStageMemoryDto(16L << 30, 4L << 30, 25, "frontend-routine"),
            StageEnvironment = new Dictionary<string, string>
            {
                ["STAGE_MARKER"] = "stage",
                ["SHARED_MARKER"] = "stage",
                // Runner-owned: the attempt's port lease wins over any declaration.
                ["AGENT_REVIEW_PORT_BASE"] = "1",
            },
        };
        var plain = new ReviewCommandDto("verify-plain", "build-tests", PosixShell.RequirePath(), Report("plain"));
        // A plan sealed before AGT-4990 has neither field on the wire.
        var oldJson = JsonSerializer.Serialize(plain with { StepId = "verify-old", Arguments = Report("old") });
        Assert.DoesNotContain("Stage", oldJson, StringComparison.Ordinal);
        var old = JsonSerializer.Deserialize<ReviewCommandDto>(oldJson)!;
        Assert.Null(old.StageMemory);
        Assert.Null(old.StageEnvironment);

        var log = new ConcurrentQueue<string>();
        var (workspace, _) = Workspace("stage-declarations", sha, [declared, plain, old], 26480,
            resultRef: "refs/heads/task/stage-declarations", integrationRef: "refs/heads/main",
            preparation: [new ReviewPreparationCommandDto("prepare-1", PosixShell.RequirePath(), ["-c", "exit 0"])],
            log: log.Enqueue);
        workspace.CommandMemory = new ReviewCommandMemoryBudget(1L << 30);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("tree|stage|stage|26480", (await File.ReadAllTextAsync(Path.Combine(output, "stage"))).Trim());
        Assert.Equal("tree|unset|tree|26480", (await File.ReadAllTextAsync(Path.Combine(output, "plain"))).Trim());
        Assert.Equal("tree|unset|tree|26480", (await File.ReadAllTextAsync(Path.Combine(output, "old"))).Trim());
        // 16 GiB declared on a 1 GiB envelope is charged as the whole envelope.
        Assert.Contains(log, line => line.StartsWith(
            "review-command-stage step=verify-stage declared=16.0GiB reserved=1.0GiB capacity=1.0GiB", StringComparison.Ordinal)
            && line.Contains("measurementGroup=frontend-routine", StringComparison.Ordinal)
            && line.Contains("environment=AGENT_REVIEW_PORT_BASE,SHARED_MARKER,STAGE_MARKER", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains("review-command-stage step=verify-plain", StringComparison.Ordinal)
            || line.Contains("review-command-stage step=verify-old", StringComparison.Ordinal));
        Assert.Equal(0, workspace.CommandMemory.ReservedBytes);
        var stageEnvelope = Assert.Single(evidence.Commands, item => item.StepId == "verify-stage").Envelope!;
        var plainEnvelope = Assert.Single(evidence.Commands, item => item.StepId == "verify-plain").Envelope!;
        Assert.NotEqual(plainEnvelope.DeclaredEnvironmentDigest, stageEnvelope.DeclaredEnvironmentDigest);
        Assert.Equal(plainEnvelope.DeclaredEnvironmentDigest,
            Assert.Single(evidence.Commands, item => item.StepId == "verify-old").Envelope!.DeclaredEnvironmentDigest);
    }
}
