using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TestRuns;

/// <summary>
/// Identifies the history Git shows for a full commit id: the common Git
/// directory and the replace refs. Commits themselves never change, so two
/// captures with the same value answer every ancestry question alike.
/// </summary>
internal static class GitHistoryView
{
    private const string ReplacePrefix = "refs/replace/";

    /// <summary>
    /// A compact digest of the view, or null when answers must not be reused:
    /// shallow boundaries, grafts and reftable are not tracked.
    /// </summary>
    public static string? Capture(string repo)
    {
        var common = ReadOnlyGitRefFingerprint.ResolveCommonDirectory(repo);
        if (common is null || File.Exists(Path.Combine(common, "shallow"))
            || File.Exists(Path.Combine(common, "info", "grafts"))
            || Directory.Exists(Path.Combine(common, "reftable")))
            return null;
        try
        {
            // Git writes packed-refs before it removes the loose files, so
            // reading the loose refs first cannot miss a ref that is moving.
            var refs = LooseRefs(common);
            var packed = Path.Combine(common, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (var line in File.ReadLines(packed))
                {
                    var separator = line.IndexOf(' ');
                    if (separator > 0 && line.AsSpan(separator + 1).StartsWith(ReplacePrefix, StringComparison.Ordinal))
                        refs.TryAdd(line[(separator + 1)..].TrimEnd(), line[..separator]);
                }
            }
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(common + "\0" + Format(refs)));
            return new string(MemoryMarshal.Cast<byte, char>(digest.AsSpan(0, 16)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GitHistoryView: replace refs unavailable");
            return null;
        }
    }

    /// <summary>
    /// The loose replace refs only. The evidence projection adds them to its
    /// ref fingerprint, which already covers a rewrite of <c>packed-refs</c>.
    /// </summary>
    public static string LooseReplaceRefs(string repo)
    {
        if (ReadOnlyGitRefFingerprint.ResolveCommonDirectory(repo) is not { } common) return "";
        try
        {
            return Format(LooseRefs(common));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GitHistoryView: loose replace refs unavailable");
            return "unreadable";
        }
    }

    private static SortedDictionary<string, string> LooseRefs(string common)
    {
        var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var root = Path.Combine(common, "refs", "replace");
        if (!Directory.Exists(root)) return refs;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            refs[ReplacePrefix + Path.GetRelativePath(root, path).Replace('\\', '/')] = File.ReadAllText(path).Trim();
        return refs;
    }

    private static string Format(SortedDictionary<string, string> refs)
        => string.Join('\n', refs.Select(pair => $"{pair.Value} {pair.Key}"));
}
