using AgentStudio.Git;

namespace AgentStudio.Projects;

/// <summary>The one check of an integration branch name, for a new project and for its settings.</summary>
internal static class IntegrationBranchName
{
    internal const string Invalid =
        "Enter a valid Git branch name, such as main or develop, or leave it blank to follow the repository default branch.";

    internal static bool IsValid(string branch)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("check-ref-format");
        start.ArgumentList.Add("refs/heads/" + branch);
        return !branch.StartsWith('-') && branch is not ("@" or "HEAD")
            && GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(5)).Success;
    }
}
