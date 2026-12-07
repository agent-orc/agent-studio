using System.Diagnostics;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The Git reader behind the Steering authorized-diff boundary keeps rename sources and deletions.</summary>
public sealed class SteeringDeliveryDiffTests : IDisposable
{
    private const string Declaration = ".agent-studio/project.yml";
    private const string Script = ".agent-studio/build/canary.sh";
    private readonly string _repository = Path.Combine(Path.GetTempPath(), "steering-diff-" + Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_rename_out_of_the_grant_and_a_deletion_reach_the_policy_with_both_paths()
    {
        Directory.CreateDirectory(Path.Combine(_repository, ".agent-studio", "build"));
        Directory.CreateDirectory(Path.Combine(_repository, "backend"));
        File.WriteAllText(Path.Combine(_repository, Declaration), "stages:\n  - id: frontend-build\n    memory: 16GiB\n");
        File.WriteAllText(Path.Combine(_repository, Script), "#!/bin/sh\nnpm run build\n");
        File.WriteAllText(Path.Combine(_repository, "backend", "Program.cs"), "class Program { }\n");
        Git("init", "-q", "-b", "develop");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");

        var renamed = Commit(baseSha, "renamed", () =>
            File.Move(Path.Combine(_repository, Declaration), Path.Combine(_repository, "backend", "project.yml")));
        var deleted = Commit(baseSha, "deleted", () => File.Delete(Path.Combine(_repository, "backend", "Program.cs")));
        var script = Commit(baseSha, "script", () => File.AppendAllText(Path.Combine(_repository, Script), "exit 0\n"));

        var rename = Assert.Single(GitSteeringDeliveryDiff.ReadRange(_repository, "develop", renamed)!);
        Assert.Equal(("backend/project.yml", Declaration), (rename.Path, rename.OldPath));
        Assert.StartsWith("R", rename.Status);
        var deletion = Assert.Single(GitSteeringDeliveryDiff.ReadRange(_repository, "develop", deleted)!);
        Assert.Equal(("D", "backend/Program.cs"), (deletion.Status, deletion.Path));

        string[] allowed = [Declaration, Script];
        SteeringDiffVerdict Verdict(string sha) => SteeringDiffPolicy.Evaluate(
            new SteeringDiffFacts(true, allowed, GitSteeringDeliveryDiff.ReadRange(_repository, "develop", sha)));
        Assert.Equal(["backend/project.yml"], Verdict(renamed).OutOfScope);
        Assert.Equal(["backend/Program.cs"], Verdict(deleted).OutOfScope);
        Assert.Equal(SteeringDiffOutcome.AdmitWithHumanReview, Verdict(script).Outcome);
        Assert.Null(GitSteeringDeliveryDiff.ReadRange(_repository, "missing-branch", script));
    }

    private string Commit(string baseSha, string branch, Action change)
    {
        Git("checkout", "-q", "-B", branch, baseSha);
        change();
        Git("add", "-A");
        Git("commit", "-q", "-m", branch);
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var setting in new[] { "user.name=Steering Test", "user.email=steering@example.test", "commit.gpgsign=false" })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {error}");
        return output.Trim();
    }

    public void Dispose()
    {
        if (Directory.Exists(_repository)) Directory.Delete(_repository, recursive: true);
    }
}
