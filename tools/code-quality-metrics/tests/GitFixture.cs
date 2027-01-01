using System.Diagnostics;

namespace AgentStudio.CodeQualityMetrics.Tests;

/// <summary>A throwaway git repository for fixture-driven tests (AGT-5781 acceptance: small fixture
/// repositories for C#, TypeScript with aliases, a ring of three features, a renamed file, a project
/// without a deploy and a project without supported code). Shells the real `git` binary, matching how
/// the tool itself only ever reads a repository through git.</summary>
public sealed class GitFixture : IDisposable
{
    public string RepoPath { get; }

    public GitFixture()
    {
        RepoPath = Directory.CreateTempSubdirectory("cq-fixture-").FullName;
        Run("init", "-q", "-b", "main");
        Run("config", "user.email", "test@example.com");
        Run("config", "user.name", "Test");
    }

    /// <summary>Writes every file (creating directories as needed) and commits them all.</summary>
    public string Commit(string message, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(RepoPath, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        Run("add", "-A");
        Run("commit", "-q", "-m", message, "--allow-empty");
        return Run("rev-parse", "HEAD").Trim();
    }

    public string CommitRemoving(string message, params string[] paths)
    {
        foreach (var path in paths) File.Delete(Path.Combine(RepoPath, path));
        Run("add", "-A");
        Run("commit", "-q", "-m", message, "--allow-empty");
        return Run("rev-parse", "HEAD").Trim();
    }

    /// <summary>Adds or rewrites <paramref name="filesToAdd"/> and deletes <paramref name="filesToRemove"/>
    /// in one commit, for a rename ("delete the old path, add the new one in the same change").</summary>
    public string CommitRenaming(string message, (string Path, string Content)[] filesToAdd, params string[] filesToRemove)
    {
        foreach (var path in filesToRemove) File.Delete(Path.Combine(RepoPath, path));
        foreach (var (path, content) in filesToAdd)
        {
            var full = Path.Combine(RepoPath, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        Run("add", "-A");
        Run("commit", "-q", "-m", message, "--allow-empty");
        return Run("rev-parse", "HEAD").Trim();
    }

    public GitReader Reader() => new(RepoPath);

    private string Run(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = RepoPath, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    public void Dispose()
    {
        try { Directory.Delete(RepoPath, recursive: true); } catch (IOException) { /* best effort cleanup */ }
    }
}
