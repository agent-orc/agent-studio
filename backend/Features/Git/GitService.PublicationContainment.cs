using System.Collections.Generic;
using System.Diagnostics;
using AgentStudio.Pipeline;
using AgentStudio.Shared;

namespace AgentStudio.Git;

public partial class GitService : AgentStudio.Diagnostics.IBoundedCacheOwner
{
    private static readonly TimeSpan PublicationAnswerLifetime = TimeSpan.FromMinutes(10);
    private const int PublicationEntriesPerLane = 2048;
    private const int PublicationEntriesPerCandidate = 128;
    private const int PublicationLanesPerRepository = 8;
    private const int PublicationCandidatesPerRepository = 32;
    private const long PublicationRepositoryBytes = 4 * 1024 * 1024;

    private readonly object _publicationRepositoriesGate = new();
    private readonly ByteBudgetLruCache<PublicationRepository> _publicationRepositories =
        new(64 * 1024 * 1024, FileSystemPathComparer.Instance);

    /// <summary>The publication answers per repository for the memory monitor (AGT-5414).</summary>
    public IEnumerable<AgentStudio.Diagnostics.BoundedCacheReading> BoundedCaches()
    {
        yield return AgentStudio.Diagnostics.BoundedCacheReading.Of(nameof(GitService), "publication-repositories",
            _publicationRepositories, "Git (ancestry and content checks)");
    }

    private sealed class PublicationRepository
    {
        internal readonly PublicationInputs Inputs = new();
        internal readonly OrderedDictionary<string, PublicationTip> Lanes = new(StringComparer.Ordinal);
        internal readonly OrderedDictionary<string, PublicationTip> Candidates = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PublicationTip(string tip, PublicationInputSnapshot inputs)
    {
        internal readonly string Tip = tip;
        internal readonly PublicationInputSnapshot Inputs = inputs;
        internal readonly OrderedDictionary<string, PublicationAnswer> Answers = new(StringComparer.OrdinalIgnoreCase);
        private string? _tree;

        internal string? ReadTree(Func<string, string?> read) => _tree ??= read(Tip);
        internal void KeepTreeFrom(PublicationTip previous) => _tree = previous._tree;
    }

    private readonly record struct PublicationAnswer(bool? Ancestor, bool? Content, DateTimeOffset ExpiresAt)
    {
        internal bool? ForMode(bool exactCommit) => exactCommit ? Ancestor : Content;
    }

    internal bool IsObservedDeliveryPublished(string root, string delivery, string tip, bool exactCommit = false,
        string? publicationBranch = null)
        => ReadObservedDelivery(root, delivery, tip, exactCommit, publicationBranch, candidate: false);

    internal bool IsObservedCandidateDeliveryPublished(string root, string delivery, string candidate)
        => ReadObservedDelivery(root, delivery, candidate, exactCommit: true, branch: null, candidate: true);

    private bool ReadObservedDelivery(string root, string delivery, string tip, bool exactCommit, string? branch,
        bool candidate)
    {
        if (!ReviewSubjectStore.IsValidResultSha(delivery) || !ReviewSubjectStore.IsValidResultSha(tip))
            return false;
        GitProcessBudget.Token.ThrowIfCancellationRequested();

        bool ReadUncached() => (exactCommit ? TryIsAncestor(root, delivery, tip)
            : TryIsDeliveryPublished(root, delivery, tip)) == true;

        if (GitRefFiles.RepositoryDirectories(root) is not { } directories
            || !IsObjectName(delivery) || !IsObjectName(tip) || PublicationInputs.HasEnvironmentOverrides())
            return ReadUncached();

        var (gitDirectory, common) = directories;
        PublicationRepository repository;
        lock (_publicationRepositoriesGate)
        {
            if (!_publicationRepositories.TryGet(gitDirectory, static _ => true, out repository))
            {
                repository = new();
                _publicationRepositories.Set(gitDirectory, repository, PublicationRepositoryBytes);
            }
        }

        lock (repository)
        {
            GitProcessBudget.Token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            if (repository.Inputs.Read(root, common, gitDirectory, out var readConfig) is not { } inputs
                || delivery.Length != inputs.ObjectNameLength || tip.Length != inputs.ObjectNameLength)
                return ReadUncached();

            var key = candidate ? tip : branch ?? "";
            var states = candidate ? repository.Candidates : repository.Lanes;
            states.TryGetValue(key, out var state);
            // Readers holding an older published SHA still need an answer, but
            // must not roll the current branch cache back to their snapshot.
            if (!candidate && branch is not null && state is not null
                && !SamePublicationTip(state.Tip, tip)
                && GitRefFiles.TryResolve(root, $"refs/remotes/origin/{branch}", out var tracked) == GitRefFileAnswer.Found
                && !SamePublicationTip(tracked!, tip))
            {
                candidate = true;
                key = tip;
                states = repository.Candidates;
                states.TryGetValue(key, out state);
            }

            var now = DateTimeOffset.UtcNow;
            if (state is null)
                state = new(tip, inputs);
            else if (!SamePublicationTip(state.Tip, tip) || state.Inputs != inputs)
                state = RefreshPublicationTip(root, state, tip, inputs, now, started, readConfig);

            states.Remove(key);
            var stateLimit = candidate ? PublicationCandidatesPerRepository : PublicationLanesPerRepository;
            if (states.Count == stateLimit) states.RemoveAt(0);
            states.Add(key, state);

            state.Answers.TryGetValue(delivery, out var answer);
            if (answer.ExpiresAt > now && answer.ForMode(exactCommit) is { } cached)
                return cached;

            if (answer.ExpiresAt <= now) answer = default;
            var ancestry = answer.Ancestor ?? TryIsAncestor(root, delivery, tip);
            var content = exactCommit ? answer.Content
                : ancestry == true ? true : TryMergeDeliveryTree(root, delivery, tip, () => state.ReadTree(t => ReadPublicationTree(root, t)));

            GitProcessBudget.Token.ThrowIfCancellationRequested();
            if (ancestry.HasValue || content.HasValue)
            {
                var entryLimit = candidate ? PublicationEntriesPerCandidate : PublicationEntriesPerLane;
                if (!state.Answers.ContainsKey(delivery) && state.Answers.Count == entryLimit)
                    state.Answers.RemoveAt(0);
                state.Answers[delivery] = new(ancestry, content, DateTimeOffset.UtcNow + PublicationAnswerLifetime);
            }
            return (exactCommit ? ancestry : content) == true;
        }
    }

    private PublicationTip RefreshPublicationTip(string root, PublicationTip previous, string tip,
        PublicationInputSnapshot inputs, DateTimeOffset now, long started, bool readConfig)
    {
        var current = new PublicationTip(tip, inputs);
        var tipMoved = !SamePublicationTip(previous.Tip, tip);
        var graphChanged = previous.Inputs.Graph != inputs.Graph;
        var configChanged = previous.Inputs.MergeConfig != inputs.MergeConfig;
        if (!tipMoved && !graphChanged) current.KeepTreeFrom(previous);
        var live = previous.Answers.Where(item => item.Value.ExpiresAt > now).ToArray();
        if (live.Length == 0) return current;

        using var measurement = GitProcessTelemetry.BeginMeasurement();
        HashSet<string>? added = null;
        if (tipMoved && !graphChanged && !inputs.Graph.HasHistoryOverrides
            && GitFactCommands.RevListSince(root, tip, previous.Tip) is { FastForward: true } range)
            added = new HashSet<string>(range.Added, StringComparer.OrdinalIgnoreCase);

        // A delivery can be an annotated tag object. Resolve it to the commit
        // that merge-base peels it to before consulting the reachability set.
        var recheckAll = graphChanged || tipMoved && added is null;
        var reachable = recheckAll ? ReadPublicationReachable(root, tip) : added;
        var needsPeeling = reachable is null ? [] : live
            .Where(item => recheckAll || item.Value.Ancestor != true)
            .Select(item => item.Key).ToArray();
        var peeled = ReadPublicationCommits(root, needsPeeling);

        var recomputed = 0;
        var merges = new List<string>();
        foreach (var (delivery, old) in live)
        {
            GitProcessBudget.Token.ThrowIfCancellationRequested();
            var ancestry = old.Ancestor;
            var content = old.Content;
            var recheckAncestry = recheckAll || tipMoved && ancestry is null;
            var derivedFromRange = false;
            if (recheckAncestry || tipMoved && ancestry == false)
            {
                if (reachable is not null && (recheckAll || ancestry == false)
                    && peeled.TryGetValue(delivery, out var commit))
                {
                    ancestry = reachable.Contains(commit);
                    derivedFromRange = ancestry == true;
                }
                else
                {
                    recheckAncestry = true;
                    ancestry = TryIsAncestor(root, delivery, tip);
                }
            }

            // Only ancestry proves publication across a tree change. A clean
            // merge against the old tip can add content or conflict at the new
            // tip, and a prior conflict can disappear.
            var recheckContent = content.HasValue && (tipMoved || graphChanged || configChanged)
                && (old.Ancestor != true || ancestry != true);
            if (recheckContent)
            {
                content = ancestry == true ? true : null;
                if (ancestry != true) merges.Add(delivery);
            }

            if (recheckAncestry || recheckContent || derivedFromRange) recomputed++;
            var expiry = recheckAncestry || recheckContent
                ? now + PublicationAnswerLifetime : old.ExpiresAt;
            current.Answers.Add(delivery, new(ancestry, content, expiry));
        }

        var tree = new Lazy<string?>(() => current.ReadTree(t => ReadPublicationTree(root, t)));
        foreach (var batch in merges.Chunk(GitFactCommands.BatchSize))
        {
            GitProcessBudget.Token.ThrowIfCancellationRequested();
            var results = ReadPublicationMerges(root, tip, batch, () => tree.Value);
            for (var i = 0; i < batch.Length; i++)
            {
                GitProcessBudget.Token.ThrowIfCancellationRequested();
                var delivery = batch[i];
                var content = results is null
                    ? TryMergeDeliveryTree(root, delivery, tip, () => tree.Value) : results[i];
                current.Answers[delivery] = current.Answers[delivery] with { Content = content };
            }
        }
        GitProcessBudget.Token.ThrowIfCancellationRequested();
        var causes = new List<string>(3);
        if (tipMoved) causes.Add("tip");
        if (previous.Inputs.Graph.Replacements != inputs.Graph.Replacements) causes.Add("packed-refs/refs/replace");
        if (previous.Inputs.Graph.Grafts != inputs.Graph.Grafts) causes.Add("grafts");
        if (previous.Inputs.Graph.Shallow != inputs.Graph.Shallow) causes.Add("shallow");
        if (configChanged || previous.Inputs.Graph.Config != inputs.Graph.Config) causes.Add("config");
        _logger.LogInformation(
            "Git publication recompute repository={Repository} cause={Cause} entries={EntriesRecomputed} gitProcesses={GitProcesses} ms={ElapsedMs}",
            root, string.Join('+', causes), recomputed,
            GitProcessTelemetry.CurrentTally()!.Value.Spawns + (readConfig ? 1 : 0), (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return current;
    }

    private HashSet<string>? ReadPublicationReachable(string root, string tip)
    {
        var (output, _, code) = RunGitArgs(root, "rev-list", tip, RevisionsOnly);
        return code == 0 ? new HashSet<string>(
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase) : null;
    }

    private Dictionary<string, string> ReadPublicationCommits(string root, string[] deliveries)
    {
        var commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in deliveries.Chunk(GitFactCommands.BatchSize))
        {
            GitProcessBudget.Token.ThrowIfCancellationRequested();
            var revisions = string.Join('\n', batch.Select(sha => sha + "^{commit}")) + "\n";
            var (output, _, code) = RunGitArgs(root, ["cat-file", "--batch-check=%(objectname) %(objecttype)"], revisions);
            if (code != 0) continue;
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length != batch.Length) continue;
            for (var i = 0; i < lines.Length; i++)
            {
                const string commitSuffix = " commit";
                if (lines[i].EndsWith(commitSuffix, StringComparison.Ordinal))
                    commits[batch[i]] = lines[i][..^commitSuffix.Length];
            }
        }
        return commits;
    }

    private bool?[]? ReadPublicationMerges(string root, string tip, string[] deliveries, Func<string?> readTree)
    {
        var stdin = string.Join('\n', deliveries.Select(delivery => $"{tip} {delivery}")) + "\n";
        var (output, _, code) = RunGitArgs(root, ["merge-tree", "--write-tree", "--stdin", "-z", "--no-messages"], stdin);
        if (code != 0) return null;
        // Each record starts with status and tree, then any conflicted paths,
        // and ends with an empty field. --no-messages omits the message section.
        var fields = output.Split('\0');
        var results = new bool?[deliveries.Length];
        var index = 0;
        for (var i = 0; i < results.Length; i++)
        {
            if (index + 2 >= fields.Length || fields[index] is not ("0" or "1")
                || !IsObjectName(fields[index + 1])) return null;
            var clean = fields[index++] == "1";
            var mergedTree = fields[index++];
            results[i] = !clean ? false : readTree() is { } published
                ? string.Equals(mergedTree, published, StringComparison.Ordinal) : null;
            while (index < fields.Length && fields[index].Length > 0) index++;
            index++;
        }
        return index == fields.Length - 1 ? results : null;
    }

    private static bool SamePublicationTip(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
