using AgentStudio.Git;

namespace AgentStudio.TeamMembers;

/// <summary>Each side owns a fresh detached checkout. Only its patch and response leave the checkout.</summary>
internal static class CodingReplay
{
    internal static async Task<ChangeComparisonReply> RunAsync(GitService git, IChangeComparisonModel model,
        CodingCheckout checkout, ChangeComparisonCall call, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-comparison-" + Guid.NewGuid().ToString("N"));
        var added = false;
        try
        {
            var result = git.WorktreeAddDetached(checkout.Repository, path, checkout.Commit);
            if (!result.Success) throw new IOException("The recorded base commit could not be checked out.");
            added = true;
            var reply = await model.RunAsync(call with { Worktree = path }, ct).ConfigureAwait(false);
            if (!reply.Ok) return reply;
            // Intent-to-add includes new files without committing or touching the source index.
            var commands = GitCommandRunner.Default;
            var intent = commands.RunGitArgs(path, ["add", "--intent-to-add", "--all", "--", "."], cancellationToken: ct);
            if (intent.Code != 0) throw new IOException("Could not inspect new files in the replay.");
            var diff = commands.RunGitArgs(path, ["diff", "--no-ext-diff", "--no-textconv", checkout.Commit, "--"],
                cancellationToken: ct);
            if (diff.Code != 0) throw new IOException("Could not read the replay patch.");
            return reply with { Text = (diff.Out + "\n" + reply.Text).Trim() };
        }
        finally
        {
            if (added && !GitService.RemoveMechanicalWorktreeWithRetry(
                    () => git.WorktreeRemove(checkout.Repository, path).Success, Thread.Sleep))
                throw new IOException("Could not remove the replay checkout.");
        }
    }
}
