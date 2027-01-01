using System.Diagnostics;
using AgentStudio.Drift;
using AgentStudio.Git;

namespace AgentStudio.Instructions;

/// <summary>
/// Git history of every instruction file, by release (AGT-4787). Read requests
/// must not start Git (<see cref="GitReadRequestGuard"/>), so this service is
/// the producer: <see cref="Read"/> serves the last published snapshot and,
/// when it is missing or older than <see cref="Freshness"/>, starts one refresh
/// outside the request. A refresh runs two Git processes: one <c>git log</c>
/// over the instruction paths and one <c>git name-rev</c> that names the first
/// release tag (<c>v*</c>) containing each commit.
/// </summary>
public sealed class InstructionHistoryService
{
    public const int MaxEntriesPerPath = 30;
    internal static readonly TimeSpan Freshness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Git pathspecs of the four instruction types.</summary>
    internal static readonly string[] Pathspecs =
    [
        "prompts/runtime",
        ".agents/skills",
        "docs/system/cli/skills",
        "backend/Policies/team-members",
        ":(glob)**/AGENTS.md",
        ":(glob)**/CLAUDE.md",
        ":(glob)**/GEMINI.md",
        ".github/copilot-instructions.md",
    ];

    private readonly string _repositoryRoot;
    private readonly ILogger<InstructionHistoryService> _logger;
    private readonly TimeProvider _time;
    private InstructionHistorySnapshot? _snapshot;
    private Task? _refresh;
    private readonly Lock _gate = new();

    public InstructionHistoryService(IConfiguration configuration, ILogger<InstructionHistoryService> logger)
        : this(InstructionRepository.Root(configuration), logger, TimeProvider.System)
    {
    }

    internal InstructionHistoryService(string repositoryRoot, ILogger<InstructionHistoryService> logger, TimeProvider time)
    {
        _repositoryRoot = repositoryRoot;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// The published snapshot, possibly stale, and whether a refresh is
    /// running. Never starts Git on the calling thread.
    /// </summary>
    /// <summary>The last published snapshot without starting a refresh, for read paths that must not start Git.</summary>
    internal InstructionHistorySnapshot? Current => Volatile.Read(ref _snapshot);

    public InstructionHistoryRead Read()
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var refreshing = false;
        if (snapshot is null || _time.GetUtcNow() - snapshot.RefreshedAt > Freshness)
            refreshing = RequestRefresh() is not null;
        return new InstructionHistoryRead(snapshot, refreshing);
    }

    /// <summary>Starts a refresh unless one runs; returns the running refresh.</summary>
    public Task? RequestRefresh()
    {
        lock (_gate)
        {
            if (_refresh is { IsCompleted: false }) return _refresh;
            // The refresh belongs to no request: it must neither count against
            // the caller's read scope nor inherit its execution context.
            using var detached = GitReadRequestGuard.Detach();
            if (ExecutionContext.IsFlowSuppressed())
            {
                _refresh = Task.Run(RefreshNow);
                return _refresh;
            }
            using var suppressed = ExecutionContext.SuppressFlow();
            _refresh = Task.Run(RefreshNow);
            return _refresh;
        }
    }

    /// <summary>Reads Git now and publishes the snapshot. Background and test use only.</summary>
    internal void RefreshNow()
    {
        InstructionHistorySnapshot? built;
        try
        {
            built = Build();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "instruction-history-refresh-failed");
            built = null;
        }
        if (built is null)
        {
            // A failed refresh keeps the last good history and waits one
            // freshness window before the next attempt.
            var now = _time.GetUtcNow();
            var previous = Volatile.Read(ref _snapshot);
            built = previous is { Available: true }
                ? previous with { RefreshedAt = now }
                : InstructionHistorySnapshot.Unavailable(now, "Git history could not be read.");
        }
        Volatile.Write(ref _snapshot, built);
    }

    /// <summary>The new snapshot, or null when Git failed.</summary>
    private InstructionHistorySnapshot? Build()
    {
        var now = _time.GetUtcNow();
        var gitMarker = Path.Combine(_repositoryRoot, ".git");
        if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker))
            return InstructionHistorySnapshot.Unavailable(now, "The installation has no Git checkout of the product source.");

        var log = Git(["log", "--format=%x1e%H%x1f%cI%x1f%aN%x1f%s", "--name-only", "--", .. Pathspecs], null);
        if (log is null) return null;
        var commits = ParseLog(log);

        var shas = commits.Values.SelectMany(entries => entries).Select(entry => entry.Sha)
            .Distinct(StringComparer.Ordinal).ToList();
        var named = shas.Count == 0
            ? ""
            : Git(["name-rev", "--name-only", "--refs=refs/tags/v*", "--annotate-stdin"],
                string.Join('\n', shas) + "\n");
        var releases = ParseReleases(shas, named);

        var paths = commits.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<InstructionCommit>)pair.Value
                .Select(entry => entry with { Release = releases.GetValueOrDefault(entry.Sha) })
                .ToList(),
            StringComparer.Ordinal);
        return new InstructionHistorySnapshot(now, true, null, paths, ReleasesKnown: named is not null);
    }

    private string? Git(IReadOnlyList<string> arguments, string? stdin)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotePath=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var result = GitProcessBoundary.Run(start, stdin, GitTimeout);
        if (result.Success) return result.StandardOutput;
        _logger.LogWarning("instruction-history-git-failed command={Command} failure={Failure}",
            arguments[0], result.FailureKind);
        return null;
    }

    /// <summary>
    /// Parses <c>git log --format=%x1e%H%x1f%cI%x1f%aN%x1f%s --name-only</c>: newest
    /// first, at most <see cref="MaxEntriesPerPath"/> commits per path.
    /// </summary>
    internal static Dictionary<string, List<InstructionCommit>> ParseLog(string stdout)
    {
        var result = new Dictionary<string, List<InstructionCommit>>(StringComparer.Ordinal);
        foreach (var block in stdout.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) continue;
            var header = lines[0].Split('\u001f');
            if (header.Length < 4 || !DateTimeOffset.TryParse(header[1], out var committedAt)) continue;
            var commit = new InstructionCommit(header[0], committedAt, string.Join('\u001f', header[3..]), null)
                { Author = header[2].Length > 0 ? header[2] : null };
            foreach (var raw in lines.Skip(1))
            {
                var path = raw.Trim();
                if (path.Length == 0) continue;
                if (!result.TryGetValue(path, out var entries)) result[path] = entries = [];
                if (entries.Count < MaxEntriesPerPath) entries.Add(commit);
            }
        }
        return result;
    }

    /// <summary>
    /// Pairs each requested SHA with the <c>git name-rev --annotate-stdin</c>
    /// line at the same position. A named line such as <c>v0.9.5~12^2~3</c>
    /// yields the release <c>v0.9.5</c>; a line that still is the SHA means no
    /// release tag contains the commit yet.
    /// </summary>
    internal static Dictionary<string, string?> ParseReleases(IReadOnlyList<string> shas, string? stdout)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (stdout is null) return result;
        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < shas.Count && i < lines.Length; i++)
        {
            var name = lines[i].Trim();
            if (name.Length == 0 || string.Equals(name, shas[i], StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("tags/", StringComparison.Ordinal)) name = name["tags/".Length..];
            var cut = name.IndexOfAny(['~', '^']);
            result[shas[i]] = cut < 0 ? name : name[..cut];
        }
        return result;
    }
}

/// <summary>One commit that changed an instruction file and the first release tag that contains it, if any.</summary>
public sealed record InstructionCommit(string Sha, DateTimeOffset CommittedAt, string Subject, string? Release)
{
    /// <summary>The commit author, recorded on a change found outside the Studio (AGT-4976).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Author { get; init; }
}

/// <summary>
/// A published history snapshot. <see cref="Paths"/> is keyed by repository-relative
/// path with forward slashes. <see cref="ReleasesKnown"/> is false when the release
/// names could not be read, so a null <see cref="InstructionCommit.Release"/> then
/// means unknown rather than not released.
/// </summary>
public sealed record InstructionHistorySnapshot(
    DateTimeOffset RefreshedAt,
    bool Available,
    string? Reason,
    IReadOnlyDictionary<string, IReadOnlyList<InstructionCommit>> Paths,
    bool ReleasesKnown)
{
    public static InstructionHistorySnapshot Unavailable(DateTimeOffset at, string reason) =>
        new(at, false, reason, new Dictionary<string, IReadOnlyList<InstructionCommit>>(StringComparer.Ordinal), false);

    public IReadOnlyList<InstructionCommit> For(string? path) =>
        path is not null && Paths.TryGetValue(path, out var entries) ? entries : [];
}

public sealed record InstructionHistoryRead(InstructionHistorySnapshot? Snapshot, bool Refreshing)
{
    /// <summary><c>ready</c>, <c>pending</c> (first refresh still running) or <c>unavailable</c>.</summary>
    public string State => Snapshot switch
    {
        null => "pending",
        { Available: false } => "unavailable",
        _ => "ready",
    };
}

/// <summary>Where the instruction files live: <c>Instructions:RepositoryRoot</c>, else the product source checkout.</summary>
internal static class InstructionRepository
{
    public static string Root(IConfiguration configuration)
    {
        var configured = configuration["Instructions:RepositoryRoot"];
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? DriftRepoRootLocator.Resolve() : configured);
    }
}
