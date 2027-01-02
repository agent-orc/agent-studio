using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentStudio.Git;

/// <summary>
/// Counts, per watched common Git directory, the Git commands of this process
/// that reported a missing or corrupt object. <see cref="GitProcessBoundary"/>
/// feeds it with every finished command. Git prints "bad object" also for an ID
/// the repository never had, so an ID that a passed full check covered is
/// remembered as unknown and a report that names only that ID is not counted.
/// </summary>
internal static partial class GitObjectDamageReports
{
    /// <summary>The most unknown IDs, and the most recent reports, kept per repository.</summary>
    internal const int Capacity = 1_000;

    private static readonly string[] DamageTexts =
    [
        "missing blob", "missing tree", "missing commit", "bad object", "is corrupt",
        "loose object", "unable to read", "did not send all necessary objects",
    ];

    // Only directories a full check has asked about are kept, so throwaway
    // repositories never accumulate here.
    private static readonly ConcurrentDictionary<string, RepositoryReports> Repositories = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>True when Git's error output names a missing or corrupt object.</summary>
    internal static bool IsObjectDamage(string? error)
        => !string.IsNullOrEmpty(error)
            && DamageTexts.Any(text => error.Contains(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>The reports so far for <paramref name="common"/>; starts counting on the first call.</summary>
    internal static long Count(string common) => For(common).Count;

    /// <summary>The oldest report kept after the first <paramref name="covered"/> ones, or null.</summary>
    internal static GitObjectDamageReport? FirstAfter(string common, long covered) => For(common).FirstAfter(covered);

    /// <summary>
    /// What the kept reports after the first <paramref name="covered"/> ones, up
    /// to <paramref name="through"/>, are about: see <see cref="GitObjectDamageReport.Subjects"/>.
    /// </summary>
    internal static string[] SubjectsAfter(string common, long covered, long through = long.MaxValue)
        => For(common).SubjectsAfter(covered, through);

    /// <summary>All full object IDs in <paramref name="text"/>, in lower case.</summary>
    internal static string[] ObjectIds(string text)
        => [.. FullObjectId().Matches(text).Select(match => match.Value.ToLowerInvariant()).Distinct()];

    /// <summary>
    /// Remembers the IDs named by the reports after <paramref name="covered"/>
    /// up to <paramref name="through"/> as unknown to the repository.
    /// </summary>
    internal static void RememberUnknown(string common, long covered, long through)
        => For(common).RememberUnknown(covered, through);

    /// <summary>Forgets the unknown IDs, so the next report of each one counts again.</summary>
    internal static void ForgetUnknown(string common) => For(common).ForgetUnknown();

    /// <summary>
    /// The one full object ID that <paramref name="error"/> calls a bad object.
    /// Null when it names none or several, or contains any other damage text.
    /// </summary>
    internal static string? BadObjectId(string error)
    {
        if (IsObjectDamage(BadObject().Replace(error, "\n"))) return null;
        var ids = BadObject().Matches(error).Select(match => match.Groups[1].Value.ToLowerInvariant()).Distinct().ToArray();
        return ids is [var id] ? id : null;
    }

    [GeneratedRegex(@"bad object ([0-9a-f]{64}|[0-9a-f]{40})(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BadObject();

    [GeneratedRegex(@"(?<![0-9a-f])([0-9a-f]{64}|[0-9a-f]{40})(?![0-9a-f])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FullObjectId();

    /// <summary>The object IDs of an error, or the start of its text when it names none.</summary>
    private static string[] Subjects(string error)
    {
        if (ObjectIds(error) is { Length: > 0 } ids) return ids;
        var text = error.Trim();
        return [text[..Math.Min(text.Length, 500)]];
    }

    private static RepositoryReports For(string common) => Repositories.GetOrAdd(common, _ => new RepositoryReports());

    /// <summary>
    /// Records the error output of one finished command. <c>fsck</c> is left
    /// out: the caller of a check handles its result itself.
    /// </summary>
    internal static void Observe(ProcessStartInfo startInfo, string command, string? error)
    {
        if (command == "fsck" || error is null || !IsObjectDamage(error)) return;
        if (CommonDirectory(startInfo) is { } common && Repositories.TryGetValue(common, out var reports))
            reports.Add(command, BadObjectId(error), Subjects(error));
    }

    /// <summary>
    /// The common Git directory a command worked on: from its
    /// <c>--git-dir</c> or its directory, looking upwards as Git does.
    /// </summary>
    private static string? CommonDirectory(ProcessStartInfo startInfo)
    {
        var directory = GitProcessBoundary.CommandDirectory(startInfo) ?? ExplicitGitDirectory(startInfo);
        for (; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            directory = Path.TrimEndingDirectorySeparator(directory);
            if (HostGitProcessHardening.IsBareRepository(directory)) return directory;
            if (GitRefFiles.CommonDirectory(directory) is { } common) return common;
        }
        return null;
    }

    private static string? ExplicitGitDirectory(ProcessStartInfo startInfo)
    {
        const string option = "--git-dir";
        var args = startInfo.ArgumentList;
        for (var index = 0; index < args.Count; index++)
        {
            var value = args[index].StartsWith(option + "=", StringComparison.Ordinal) ? args[index][(option.Length + 1)..]
                : args[index] == option && index + 1 < args.Count ? args[index + 1]
                : null;
            // "rev-parse --git-dir" is a question, not a location.
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith('-')) continue;
            return Path.GetFullPath(value, string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? Environment.CurrentDirectory : Path.GetFullPath(startInfo.WorkingDirectory));
        }
        return null;
    }

    /// <summary>The reports and unknown IDs of one repository. Commands report concurrently.</summary>
    private sealed class RepositoryReports
    {
        private readonly Lock _gate = new();
        private readonly Queue<GitObjectDamageReport> _recent = new();
        private readonly Queue<string> _unknownByAge = new();
        private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);
        private long _count;

        internal long Count
        {
            get { lock (_gate) return _count; }
        }

        internal void Add(string command, string? objectId, string[] subjects)
        {
            lock (_gate)
            {
                if (objectId is not null && _unknown.Contains(objectId)) return;
                _recent.Enqueue(new GitObjectDamageReport(++_count, command, objectId, subjects));
                if (_recent.Count > Capacity) _recent.Dequeue();
            }
        }

        internal GitObjectDamageReport? FirstAfter(long covered)
        {
            lock (_gate) return _recent.FirstOrDefault(report => report.Number > covered);
        }

        internal string[] SubjectsAfter(long covered, long through)
        {
            lock (_gate)
            {
                if (_count <= covered) return [];
                return [.. _recent.Where(report => report.Number > covered && report.Number <= through)
                    .SelectMany(report => report.Subjects).Distinct()];
            }
        }

        internal void RememberUnknown(long covered, long through)
        {
            lock (_gate)
            {
                foreach (var report in _recent)
                {
                    if (report.Number <= covered || report.Number > through
                        || report.ObjectId is not { } id || !_unknown.Add(id)) continue;
                    _unknownByAge.Enqueue(id);
                    if (_unknownByAge.Count > Capacity) _unknown.Remove(_unknownByAge.Dequeue());
                }
            }
        }

        internal void ForgetUnknown()
        {
            lock (_gate)
            {
                _unknown.Clear();
                _unknownByAge.Clear();
            }
        }
    }
}

/// <summary>
/// One counted report: its number in the repository, the Git subcommand, the
/// object ID when the error only said "bad object" with a full ID, and its
/// subjects: every full object ID in the error, or its text when it names none.
/// </summary>
internal sealed record GitObjectDamageReport(long Number, string Command, string? ObjectId, string[] Subjects);
