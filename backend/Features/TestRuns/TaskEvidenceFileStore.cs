namespace AgentStudio.TestRuns;

/// <summary>Length and last write time of an evidence file, read together once per use.</summary>
internal readonly record struct EvidenceFileStamp(string Name, long Length, DateTime LastWriteTimeUtc)
{
    /// <exception cref="IOException">The file does not exist or cannot be examined.</exception>
    public static EvidenceFileStamp Read(string path)
    {
        var info = new FileInfo(path);
        return new(info.Name, info.Length, info.LastWriteTimeUtc);
    }

    public string Signature => $"{Name}:{Length}:{LastWriteTimeUtc.Ticks}";
}

/// <summary>
/// The parsed result of one evidence file. Both results are null for a readable
/// file that holds no valid report or gate verdict. The values are shared
/// between callers, so everything reachable from here is immutable.
/// </summary>
internal sealed record ParsedEvidenceFile(
    EvidenceFileStamp Stamp,
    RemoteReviewAttemptFacts? Attempt = null,
    GateLogFacts? Gate = null);

/// <summary>
/// Keeps the parsed review reports and gate logs of the task folders until a
/// file changes (AGT-5612). The board projection asks for thousands of cards
/// on each rebuild, while their files almost never change. The files are
/// grouped by folder: a listing replaces what is kept for its folder, and the
/// folders read least recently are dropped above the file limit.
/// </summary>
internal sealed class TaskEvidenceFileStore
{
    internal const int DefaultMaxFiles = 20_000;

    private static readonly Dictionary<string, ParsedEvidenceFile> NoFiles = new(StringComparer.Ordinal);

    private readonly Lock _writes = new();
    private readonly Func<string, string?> _readText;

    // The budget counts files: a folder weighs as much as the files it keeps.
    // A stored dictionary is never changed, only replaced.
    private readonly ByteBudgetLruCache<Dictionary<string, ParsedEvidenceFile>> _folders;

    /// <param name="readText">Opens a file; null means that it is over the size limit.</param>
    public TaskEvidenceFileStore(Func<string, string?>? readText = null, int maxFiles = DefaultMaxFiles)
    {
        // An oversized results/ file is treated like an unreadable one (AGT-2991).
        _readText = readText ?? (path => BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.EvidenceTextBytes));
        _folders = new(maxFiles);
    }

    /// <summary>Number of files kept.</summary>
    internal long Count => _folders.Usage().UsedBytes;

    public FolderReader Open(string folder)
    {
        var key = Key(folder);
        return new FolderReader(this, key, Kept(key));
    }

    /// <summary>Drops the files of a folder that no longer exists.</summary>
    public void Forget(string folder) => _folders.Remove(Key(folder));

    private Dictionary<string, ParsedEvidenceFile> Kept(string key) =>
        _folders.TryGet(key, static _ => true, out var files) ? files : NoFiles;

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <summary>Reads files of one folder against what the store kept at the start.</summary>
    internal sealed class FolderReader(
        TaskEvidenceFileStore store, string key, Dictionary<string, ParsedEvidenceFile> kept)
    {
        private readonly Dictionary<string, ParsedEvidenceFile> _read = new(StringComparer.Ordinal);
        private bool _parsed;

        /// <summary>
        /// The kept result when the file still has the same stamp, or else a new
        /// parse. Null, and nothing to keep, when the file cannot be read.
        /// </summary>
        public ParsedEvidenceFile? Read(
            string path, EvidenceFileStamp stamp, Func<string, EvidenceFileStamp, ParsedEvidenceFile> parse)
        {
            if (!kept.TryGetValue(stamp.Name, out var file) || file.Stamp != stamp)
            {
                // The stamp is older than the text. A write in between changes
                // the stamp of the next call, which then parses again.
                string? text;
                try { text = store._readText(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
                if (text is null) return null;
                file = parse(text, stamp);
                _parsed = true;
            }
            _read[stamp.Name] = file;
            return file;
        }

        /// <summary>After a complete listing: keeps the files read here and drops all others of the folder.</summary>
        public void KeepOnlyRead()
        {
            if (!_parsed && _read.Count == kept.Count) return;
            lock (store._writes)
            {
                if (_read.Count == 0) store._folders.Remove(key);
                else store._folders.Set(key, _read, _read.Count);
            }
        }

        /// <summary>After reading single files: keeps them next to the other files of the folder.</summary>
        public void KeepAlsoRead()
        {
            if (!_parsed) return;
            lock (store._writes)
            {
                var files = new Dictionary<string, ParsedEvidenceFile>(store.Kept(key), StringComparer.Ordinal);
                foreach (var (name, file) in _read) files[name] = file;
                store._folders.Set(key, files, files.Count);
            }
        }
    }
}
