using System.Collections.Concurrent;
using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// Counts, per watched common Git directory, the Git commands of this process
/// that reported a missing or corrupt object. <see cref="GitProcessBoundary"/>
/// feeds it with every finished command.
/// </summary>
internal static class GitObjectDamageReports
{
    private static readonly string[] DamageTexts =
    [
        "missing blob", "missing tree", "missing commit", "bad object", "is corrupt",
        "loose object", "unable to read", "did not send all necessary objects",
    ];

    // Only directories a full check has asked about are kept, so throwaway
    // repositories never accumulate here.
    private static readonly ConcurrentDictionary<string, long> Counts = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>True when Git's error output names a missing or corrupt object.</summary>
    internal static bool IsObjectDamage(string? error)
        => !string.IsNullOrEmpty(error)
            && DamageTexts.Any(text => error.Contains(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>The reports so far for <paramref name="common"/>; starts counting on the first call.</summary>
    internal static long Count(string common) => Counts.GetOrAdd(common, 0);

    /// <summary>
    /// Records the error output of one finished command. <c>fsck</c> is left
    /// out: the caller of a check handles its result itself.
    /// </summary>
    internal static void Observe(ProcessStartInfo startInfo, string command, string? error)
    {
        if (command == "fsck" || !IsObjectDamage(error)) return;
        if (CommonDirectory(startInfo) is { } common && Counts.ContainsKey(common))
            Counts.AddOrUpdate(common, 1, static (_, count) => count + 1);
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
}
