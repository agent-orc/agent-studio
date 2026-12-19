using AgentStudio.Shared;

namespace AgentStudio.Git;

public partial class GitService
{
    private sealed record PublicationInputSnapshot(PublicationGraphInputs Graph, string MergeConfig, int ObjectNameLength);

    private sealed record PublicationGraphInputs(string Replacements, string? Grafts, string? Shallow, string Config)
    {
        internal bool HasHistoryOverrides => Replacements.Length > 0
            || !string.IsNullOrEmpty(Grafts) || !string.IsNullOrEmpty(Shallow);
    }

    /// <summary>
    /// Tracks the inputs Git can use to interpret fixed commit and tree IDs.
    /// Source changes prompt a reread; only the relevant values age out answers.
    /// </summary>
    private sealed class PublicationInputs
    {
        private GitEffectiveConfig? _sources;
        private string? _configHead;
        private string _graphConfig = "";
        private string _mergeConfig = "";
        private int _objectNameLength = 40;
        private (long Length, long Ticks) _packedStamp;
        private SortedDictionary<string, string> _packedReplacements = new(StringComparer.Ordinal);

        internal static bool HasEnvironmentOverrides()
            => Environment.GetEnvironmentVariable("GIT_SHALLOW_FILE") is not null
                || Environment.GetEnvironmentVariable("GIT_GRAFT_FILE") is not null
                || Environment.GetEnvironmentVariable("GIT_REPLACE_REF_BASE") is not null
                || Environment.GetEnvironmentVariable("GIT_NO_REPLACE_OBJECTS") is not null
                || Environment.GetEnvironmentVariable("GIT_NAMESPACE") is not null
                || Environment.GetEnvironmentVariable("GIT_CONFIG") is not null
                || Environment.GetEnvironmentVariable("GIT_OBJECT_DIRECTORY") is not null
                || Environment.GetEnvironmentVariable("GIT_ALTERNATE_OBJECT_DIRECTORIES") is not null;

        internal PublicationInputSnapshot? Read(string root, string common, string gitDirectory, out bool readConfig)
        {
            readConfig = false;
            try
            {
                var grafts = ReadOptionalFile(Path.Combine(common, "info", "grafts"));
                var shallow = ReadOptionalFile(Path.Combine(common, "shallow"));
                var replacements = ReadReplacements(common);
                if (replacements is null) return null;

                var headPath = Path.Combine(gitDirectory, "HEAD");
                var head = _sources is { DependsOnHead: false } ? null : ReadOptionalFile(headPath);
                if (_sources is null || _sources.DependsOnHead && head != _configHead
                    || !GitConfigSignature.SourcesUnchanged(_sources))
                {
                    head ??= ReadOptionalFile(headPath);
                    readConfig = true;
                    if (!RefreshConfig(root, headPath, head)) return null;
                }
                return new(new(replacements, grafts, shallow, _graphConfig), _mergeConfig, _objectNameLength);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "Git publication inputs unavailable");
                return null;
            }
        }

        private string? ReadReplacements(string common)
        {
            var packedPath = Path.Combine(common, "packed-refs");
            var directory = Path.Combine(common, "refs", "replace");
            var stamp = FileStamp(packedPath);
            if (stamp != _packedStamp)
            {
                var packed = GitRefObjectIds.ReadPackedReplacements(packedPath);
                if (packed.Count >= GitRefObjectIds.MaxRefs || stamp != FileStamp(packedPath)) return null;
                _packedReplacements = packed;
                _packedStamp = stamp;
            }

            var effective = _packedReplacements;
            if (Directory.Exists(directory))
            {
                effective = new(_packedReplacements, StringComparer.Ordinal);
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".lock", StringComparison.Ordinal)) continue;
                    if (ReadOptionalFile(file)?.Trim() is not { } target) continue;
                    // Git can resolve a symbolic replacement through an
                    // unrelated ref. Leave that layout to the uncached path.
                    if (target.Length is not (40 or 64) || !IsObjectName(target)) return null;
                    effective[Path.GetRelativePath(common, file).Replace('\\', '/')] = target;
                }
            }
            // pack-refs writes the packed copy and then removes loose files.
            // If it raced the scan, retry with both halves from the new view.
            return stamp == FileStamp(packedPath)
                ? string.Join('\n', effective.Select(pair => $"{pair.Key} {pair.Value}")) : null;
        }

        private bool RefreshConfig(string root, string headPath, string? head)
        {
            var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
            var started = DateTime.UtcNow;
            // Git also resolves the process's inherited command-scope config.
            // Deployments use it for credential helpers and safe directories.
            var sources = GitConfigSignature.Capture(Path.GetFullPath(root), (key, value) =>
            {
                if (IsGraphConfig(key) || IsMergeConfig(key)) settings[key] = value;
            });
            // A capture racing an atomic config write must not associate the
            // old effective values with the new source files.
            if (sources.Files.Any(file => File.GetLastWriteTimeUtc(file.Path) >= started)
                || !GitConfigSignature.SourcesUnchanged(sources)
                || sources.DependsOnHead && head != ReadOptionalFile(headPath))
                return false;

            var objectFormat = settings.GetValueOrDefault("extensions.objectformat");
            if (objectFormat is not (null or "sha1" or "sha256")) return false;
            _objectNameLength = objectFormat == "sha256" ? 64 : 40;
            _graphConfig = ConfigValues(settings, IsGraphConfig);
            _mergeConfig = ConfigValues(settings, IsMergeConfig);
            _sources = sources;
            _configHead = head;
            return true;
        }

        private static bool IsGraphConfig(string key)
            => key is "core.usereplacerefs" or "core.repositoryformatversion"
                or "extensions.objectformat" or "extensions.compatobjectformat" or "extensions.refstorage"
                or "extensions.partialclone";

        private static bool IsMergeConfig(string key)
            => key is "merge.default" or "merge.renames" or "merge.renamelimit" or "merge.directoryrenames"
                or "merge.renormalize" or "merge.conflictstyle" or "diff.renames" or "diff.renamelimit"
                or "core.attributesfile" or "core.autocrlf" or "core.eol" or "core.safecrlf"
                or "core.checkroundtripencoding"
                || key.StartsWith("filter.", StringComparison.Ordinal)
                || key.StartsWith("merge.", StringComparison.Ordinal)
                    && (key.EndsWith(".driver", StringComparison.Ordinal)
                        || key.EndsWith(".recursive", StringComparison.Ordinal));

        private static string ConfigValues(Dictionary<string, string?> settings, Func<string, bool> include)
            => string.Join('\0', settings.Where(pair => include(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Value is null ? pair.Key : $"{pair.Key}\n{pair.Value}"));

        private static string? ReadOptionalFile(string path)
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
