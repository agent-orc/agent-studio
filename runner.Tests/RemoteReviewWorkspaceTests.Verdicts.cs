using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed partial class RemoteReviewWorkspaceExecutionTests : RemoteReviewWorkspaceTests
{
    [Theory]
    [InlineData("requirement-fit", "pass; summary=Checked.", "pass", "Checked.")]
    [InlineData("requirement-fit", "concerns; summary=Checked.", "concerns", "Checked.")]
    [InlineData("requirement-fit", "block; summary=Checked.; evidence_checked=product.txt:1; missing=Contract", "block", "Checked.")]
    [InlineData("requirement-fit", "**'BLOCKED'**; summary=Checked.; evidence_checked=product.txt:1; missing=Contract", "block", "Checked.")]
    [InlineData("code-quality", "pass, classification=none, summary=Board filtering, sorting and paging.",
        "pass", "Board filtering, sorting and paging.")]
    [InlineData("requirement-fit", "<pass|concerns|block>; summary=<one short sentence>", null, "<pass|concerns|block>")]
    [InlineData("requirement-fit", "mystery; summary=Checked.", null, "mystery")]
    [InlineData("requirement-fit", " ; summary=Checked.", null, "status ''")]
    public async Task Agent_aspect_reports_canonical_status_or_an_unparseable_reply(
        string aspect, string fields, string? expectedStatus, string expectedSummary)
    {
        if (OperatingSystem.IsWindows()) return;
        var (baseSha, sha) = await SeedSubjectBranchAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-verdict.sh");
        var reply = JsonSerializer.Serialize(new
        {
            type = "item.completed",
            item = new { type = "agent_message", text = $"[[ASPECT_VERDICT: status={fields}]]" },
        });
        await File.WriteAllTextAsync(fakeCodex, $$"""
            #!/bin/sh
            cat <<'REPLY'
            {{reply}}
            REPLY
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto($"aspect-{aspect}", aspect, "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: CliSelection.CodexCli, Model: "gpt-5.4-mini");
        var (workspace, _) = Workspace("attempt-verdict", sha, [command], 24108,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(baseSha));
        await workspace.PrepareAsync(null!, default);

        var report = await workspace.ExecutePlanAsync(default);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(expectedStatus ?? "concerns", verdict.Status);
        if (expectedStatus is null)
        {
            Assert.Equal(ReviewCommandVerdictPolicy.UnparseableClassification, verdict.Classification);
            Assert.Contains(expectedSummary, verdict.Summary);
        }
        else
        {
            Assert.Equal(fields.Contains("classification=none", StringComparison.Ordinal)
                ? "none" : ReviewCommandVerdictPolicy.AspectMarkerClassification, verdict.Classification);
            Assert.Equal(expectedSummary, verdict.Summary);
        }
    }

    [Fact]
    public async Task Malformed_marker_in_an_aspect_reply_still_judges_the_aspect()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-malformed.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=concerns; summary=needs work; summary=again; evidence_checked=README.md; missing=none]]"}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":21,"output_tokens":8,"cached_input_tokens":5}}'
            """);
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-code-quality",
            "code-quality",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Inspect the exact result and return the required aspect sentinel.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        var (workspace, _) = Workspace(
            "attempt-agent-malformed",
            sha,
            [command],
            24130,
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(sha));

        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("concerns", verdict.Status);
        Assert.Equal("RemoteAspectVerdict; malformed: duplicate-key", verdict.Classification);
        Assert.Equal("needs work Detail: summary=again", verdict.Summary);
    }
}
