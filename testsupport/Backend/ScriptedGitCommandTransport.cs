using System.Diagnostics;
using AgentStudio.Git;

namespace AgentStudio.Tests;

/// <summary>
/// One command <see cref="GitService"/> handed to its
/// <see cref="IGitCommandTransport"/>, as the transport received it.
/// </summary>
internal sealed record GitCommandCall(
    ProcessStartInfo StartInfo,
    string? Stdin,
    TimeSpan Timeout,
    CancellationToken CancellationToken)
{
    /// <summary>
    /// The command arguments. Commands built from a pre-joined argument string
    /// are split on spaces; that form never carries arguments with spaces.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; } = StartInfo.ArgumentList.Count > 0
        ? [.. StartInfo.ArgumentList]
        : StartInfo.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The Git subcommand, for example <c>fetch</c> or <c>rev-parse</c>.</summary>
    public string Command => GitProcessBoundary.CommandLabel(StartInfo);

    public string WorkingDirectory => StartInfo.WorkingDirectory;

    /// <summary>An environment value set on the start information, or null.</summary>
    public string? Environment(string name)
        => StartInfo.Environment.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Scripted Git transport for <see cref="GitService"/> tests. Every command is
/// recorded in order. A script returns the result of a command it handles and
/// null for a command it leaves to Git. Unhandled commands run against a real
/// local repository through the production boundary, restricted to the
/// <c>file</c> protocol, so no fixture reaches a live remote. With
/// <c>passThrough: false</c> an unhandled command fails instead.
/// </summary>
internal sealed class ScriptedGitCommandTransport(
    Func<GitCommandCall, GitProcessResult?>? script = null,
    bool passThrough = true) : IGitCommandTransport
{
    /// <summary>Exit code of a command the script did not handle with pass-through off.</summary>
    public const int UnscriptedExitCode = 129;

    private readonly Lock _gate = new();
    private readonly List<GitCommandCall> _calls = [];

    /// <summary>Every command received so far, in order.</summary>
    public IReadOnlyList<GitCommandCall> Calls
    {
        get
        {
            lock (_gate) return [.. _calls];
        }
    }

    /// <summary>The recorded commands whose subcommand is <paramref name="command"/>.</summary>
    public IReadOnlyList<GitCommandCall> CallsOf(string command)
        => Calls.Where(call => call.Command == command).ToArray();

    public GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var call = new GitCommandCall(startInfo, stdin, timeout, cancellationToken);
        lock (_gate) _calls.Add(call);
        if (script?.Invoke(call) is { } scripted) return scripted;
        return passThrough
            ? RunLocal(call)
            : Exit(UnscriptedExitCode, stderr: $"unscripted git command: {string.Join(' ', call.Arguments)}");
    }

    /// <summary>
    /// Runs <paramref name="call"/> with real Git, limited to local
    /// repositories (<c>GIT_ALLOW_PROTOCOL=file</c>). Scripts use it to let a
    /// command really happen before they report a simulated outcome.
    /// </summary>
    public static GitProcessResult RunLocal(GitCommandCall call)
    {
        call.StartInfo.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        return GitProcessBoundaryTransport.Instance.Run(call.StartInfo, call.Stdin, call.Timeout, call.CancellationToken);
    }

    public static GitProcessResult Exit(int code, string stdout = "", string stderr = "")
        => new(code, stdout, stderr, GitProcessFailureKind.None);

    public static GitProcessResult Ok(string stdout = "") => Exit(0, stdout);

    /// <summary>The result the production runner reports for a command that hit its timeout.</summary>
    public static GitProcessResult TimedOut()
        => new(-1, string.Empty, "git operation timed out", GitProcessFailureKind.TimedOut);

    /// <summary>The result the production runner reports for a cancelled command.</summary>
    public static GitProcessResult Cancelled()
        => new(-1, string.Empty, "git operation cancelled", GitProcessFailureKind.Cancelled);
}
