using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// The narrow seam under <see cref="GitCommandRunner"/>: start one Git
/// command and return its exit code, standard output and standard error. The
/// production transport is <see cref="GitProcessBoundaryTransport"/>; tests
/// script it instead of starting a real process (AGT-4853 slice git-command).
/// </summary>
internal interface IGitCommandTransport
{
    /// <summary>
    /// Runs <paramref name="startInfo"/> with <paramref name="stdin"/> written
    /// to its input. A timeout or cancellation ends the command and is
    /// reported through <see cref="GitProcessResult.FailureKind"/>, never as
    /// an exception.
    /// </summary>
    GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>
/// Production transport: every command passes through
/// <see cref="GitProcessBoundary"/>, which applies the read-request guard,
/// child registration, the ambient <see cref="GitProcessBudget"/>, the
/// hardened <see cref="GitNetworkProcessRunner"/> and
/// <see cref="GitProcessTelemetry"/>.
/// </summary>
internal sealed class GitProcessBoundaryTransport : IGitCommandTransport
{
    internal static readonly GitProcessBoundaryTransport Instance = new();

    private GitProcessBoundaryTransport()
    {
    }

    public GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        => GitProcessBoundary.Run(startInfo, stdin, timeout, cancellationToken);
}

/// <summary>
/// Owns Git process start for <see cref="GitService"/>: building the
/// <see cref="ProcessStartInfo"/> (argument list or legacy argument string,
/// read-only environment, extra environment), the configured timeouts and
/// passing cancellation to the transport. Retry decisions stay with the
/// operation that calls it.
/// </summary>
internal sealed class GitCommandRunner
{
    /// <summary>Budget of a rollback command that timed out once (AGT-2749).</summary>
    internal static readonly TimeSpan RollbackRetryTimeout = TimeSpan.FromSeconds(120);

    private readonly IConfiguration _config;
    private readonly Action<ProcessStartInfo>? _afterCommand;

    /// <param name="afterCommand">
    /// Called with each command after it ended, also when it failed or threw.
    /// The <see cref="GitService"/> facade uses it to invalidate its read cache
    /// after a write (<see cref="GitReadCache.InvalidateAfterWrite"/>).
    /// </param>
    internal GitCommandRunner(
        IConfiguration? config,
        IGitCommandTransport transport,
        Action<ProcessStartInfo>? afterCommand = null)
    {
        _config = config ?? new ConfigurationBuilder().Build();
        Transport = transport;
        _afterCommand = afterCommand;
    }

    /// <summary>
    /// Runner for code paths without a <see cref="GitService"/> instance. It
    /// uses the production transport and the built-in timeout defaults.
    /// </summary>
    internal static GitCommandRunner Default { get; } = new(null, GitProcessBoundaryTransport.Instance);

    internal IGitCommandTransport Transport { get; }

    /// <summary>Budget of an ordinary local Git command.</summary>
    internal static TimeSpan DefaultTimeout => GitNetworkProcessRunner.DefaultTimeout;

    /// <summary>
    /// First-attempt budget of an integration command or fetch
    /// (<c>GitNetwork:IntegrationCommandTimeoutSeconds</c>, 1 to 900 seconds).
    /// </summary>
    internal TimeSpan IntegrationCommandTimeout => TimeSpan.FromSeconds(Math.Clamp(
        _config.GetValue<int?>("GitNetwork:IntegrationCommandTimeoutSeconds")
        ?? (int)GitNetworkProcessRunner.DefaultTimeout.TotalSeconds, 1, 900));

    /// <summary>
    /// Catch-up budget of a timed-out integration fetch
    /// (<c>GitNetwork:IntegrationFetchCatchUpTimeoutSeconds</c>, 30 to 3600 seconds).
    /// </summary>
    internal TimeSpan IntegrationFetchCatchUpTimeout => TimeSpan.FromSeconds(Math.Clamp(
        _config.GetValue<int?>("GitNetwork:IntegrationFetchCatchUpTimeoutSeconds") ?? 300,
        30,
        3600));

    /// <summary>
    /// Start information for <c>git</c> with each argument passed verbatim.
    /// A null value in <paramref name="environment"/> removes that variable.
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(
        string cwd,
        IEnumerable<string> args,
        string? stdin = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var psi = NewStartInfo(cwd, stdin);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (environment != null)
        {
            foreach (var (key, value) in environment)
            {
                if (value == null) psi.Environment.Remove(key);
                else psi.Environment[key] = value;
            }
        }

        return psi;
    }

    /// <summary>
    /// Start information for <c>git</c> with a pre-joined argument string.
    /// Kept for callers whose arguments cannot contain spaces.
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(string cwd, string arguments, string? stdin = null)
    {
        var psi = NewStartInfo(cwd, stdin);
        psi.Arguments = arguments;
        return psi;
    }

    /// <summary>
    /// Like <see cref="CreateStartInfo(string, string, string?)"/> but with
    /// <c>GIT_OPTIONAL_LOCKS=0</c>, so the command never takes the optional
    /// <c>index.lock</c> or writes a refreshed index back (AGT-2007).
    /// </summary>
    internal static ProcessStartInfo CreateReadonlyStartInfo(string cwd, string arguments)
    {
        var psi = CreateStartInfo(cwd, arguments);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return psi;
    }

    /// <summary>Runs a prepared command through the transport.</summary>
    internal GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (_afterCommand is null) return Transport.Run(startInfo, stdin, timeout, cancellationToken);
        try
        {
            return Transport.Run(startInfo, stdin, timeout, cancellationToken);
        }
        finally
        {
            _afterCommand(startInfo);
        }
    }

    /// <summary>Runs a prepared command with <see cref="DefaultTimeout"/>.</summary>
    internal (string Out, string Err, int Code) RunTuple(
        ProcessStartInfo startInfo,
        string? stdin,
        CancellationToken cancellationToken = default)
    {
        var result = Run(startInfo, stdin, DefaultTimeout, cancellationToken);
        return (result.StandardOutput, result.StandardError, result.ExitCode);
    }

    /// <summary>Runs <c>git</c> with a pre-joined argument string.</summary>
    internal (string Out, string Err, int Code) RunGit(string cwd, string arguments, string? stdin = null)
        => RunTuple(CreateStartInfo(cwd, arguments, stdin), stdin);

    /// <summary>Runs a read-only <c>git</c> command (<c>GIT_OPTIONAL_LOCKS=0</c>).</summary>
    internal (string Out, string Err, int Code) RunGitReadonly(string cwd, string arguments)
        => RunTuple(CreateReadonlyStartInfo(cwd, arguments), stdin: null);

    /// <summary>Runs <c>git</c> with each argument passed verbatim.</summary>
    internal (string Out, string Err, int Code) RunGitArgs(
        string cwd,
        string[] args,
        string? stdin = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellationToken = default)
        => RunTuple(CreateStartInfo(cwd, args, stdin, environment), stdin, cancellationToken);

    private static ProcessStartInfo NewStartInfo(string cwd, string? stdin) => new()
    {
        FileName = "git",
        WorkingDirectory = cwd,
        RedirectStandardInput = stdin != null,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
}
