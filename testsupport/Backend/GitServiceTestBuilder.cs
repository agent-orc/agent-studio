using AgentStudio.Git;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// Builds a <see cref="GitService"/> for tests on a
/// <see cref="ScriptedGitCommandTransport"/> (AGT-4853 fixture T2). Watch
/// paths and settings are configuration data; the transport records every Git
/// command and either answers it from a script or runs it against a real
/// local repository. <see cref="CreateRepository"/> makes such a repository in
/// a temporary workspace that the builder removes on dispose.
/// </summary>
internal sealed class GitServiceTestBuilder : IDisposable
{
    private readonly Dictionary<string, string?> _settings = new(StringComparer.Ordinal);
    private readonly List<TempWorkspace> _workspaces = [];
    private int _watchPaths;
    private Func<GitCommandCall, GitProcessResult?>? _script;
    private bool _passThrough = true;
    private ILogger<GitService> _logger = NullLogger<GitService>.Instance;
    private TimeProvider? _clock;

    /// <summary>The transport of the last built service.</summary>
    public ScriptedGitCommandTransport Transport { get; private set; } = new();

    /// <summary>The configuration of the last built service.</summary>
    public IConfigurationRoot? Configuration { get; private set; }

    /// <summary>Adds a project watch path, optionally with a separate repository path.</summary>
    public GitServiceTestBuilder WithWatchPath(string name, string rootPath, string? repositoryPath = null)
    {
        var index = _watchPaths++;
        _settings[$"WatchPaths:{index}:Name"] = name;
        _settings[$"WatchPaths:{index}:RootPath"] = rootPath;
        if (!string.IsNullOrWhiteSpace(repositoryPath))
            _settings[$"WatchPaths:{index}:RepositoryPath"] = repositoryPath;
        _settings[$"WatchPaths:{index}:Path"] = Path.Combine(rootPath, ".orchestrator", "jobs");
        return this;
    }

    public GitServiceTestBuilder WithSetting(string key, string? value)
    {
        _settings[key] = value;
        return this;
    }

    /// <summary>
    /// Answers the commands <paramref name="script"/> returns a result for.
    /// Other commands run locally, or fail when <paramref name="passThrough"/>
    /// is false.
    /// </summary>
    public GitServiceTestBuilder WithScript(
        Func<GitCommandCall, GitProcessResult?> script,
        bool passThrough = true)
    {
        _script = script;
        _passThrough = passThrough;
        return this;
    }

    public GitServiceTestBuilder WithLogger(ILogger<GitService> logger)
    {
        _logger = logger;
        return this;
    }

    /// <summary>
    /// The clock of the read caches. A test advances a fake clock past
    /// <see cref="GitReadCache.LongestProbeTtl"/> to expire the short-lived reads.
    /// </summary>
    public GitServiceTestBuilder WithClock(TimeProvider clock)
    {
        _clock = clock;
        return this;
    }

    public GitService Build()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        Configuration = config;
        Transport = new ScriptedGitCommandTransport(_script, _passThrough);
        return new GitService(Transport, _logger, scanner, config, timeProvider: _clock);
    }

    /// <summary>
    /// A temporary directory owned by this builder, for repositories and
    /// non-repository paths alike.
    /// </summary>
    public string CreateDirectory(string name)
    {
        var workspace = new TempWorkspace("atp-git-service");
        _workspaces.Add(workspace);
        return workspace.Directory(name);
    }

    /// <summary>
    /// Creates a real repository on <paramref name="branch"/> in a temporary
    /// directory, with one seed commit unless <paramref name="seed"/> is false.
    /// The fixture Git runs directly, so its commands are not recorded.
    /// </summary>
    public string CreateRepository(string name = "repo", string branch = "main", bool seed = true)
    {
        var root = CreateDirectory(name);
        RunFixtureGit(root, "init", "-q", "-b", branch);
        RunFixtureGit(root, "config", "user.email", "test@example.com");
        RunFixtureGit(root, "config", "user.name", "test");
        if (seed)
        {
            File.WriteAllText(Path.Combine(root, "README.md"), "seed");
            RunFixtureGit(root, "add", "-A");
            RunFixtureGit(root, "commit", "-q", "-m", "seed");
        }
        return root;
    }

    /// <summary>Runs a fixture setup command outside the service under test.</summary>
    public static string RunFixtureGit(string cwd, params string[] args)
    {
        var start = GitCommandRunner.CreateStartInfo(cwd, args);
        start.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        var result = GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(30));
        if (!result.Success)
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed with {result.ExitCode}: {result.StandardError.Trim()}");
        return result.StandardOutput;
    }

    public void Dispose()
    {
        foreach (var workspace in _workspaces) workspace.Dispose();
        _workspaces.Clear();
    }
}
