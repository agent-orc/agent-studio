using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentRunner;

internal sealed partial class CodexSessionCapture(
    CodexCaptureRegistration registration, Action<string> log)
{
    private const int MaxFrameBytes = 16 * 1024 * 1024;
    private const int TargetScanBytes = 8 * 1024 * 1024;
    private const int MaxSources = 256;
    private static readonly EnumerationOptions SourceEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    private readonly CodexCallOutbox outbox = new(registration.StateRoot);
    private readonly object gate = new();
    private CodexCallLaunch? launch;
    private CodexReaderState? state;
    private int capacityBand;

    public void Register(ProcessStartInfo start, string? resume)
    {
        try
        {
            start.Environment.TryGetValue("HOME", out var home);
            start.Environment.TryGetValue("CODEX_HOME", out var codexHome);
            home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var sessions = Path.GetFullPath(Path.Combine(codexHome ?? Path.Combine(home, ".codex"), "sessions"),
                start.WorkingDirectory);
            var resumeId = CodexResponseParser.ThreadId(resume);
            var baseline = new Dictionary<string, CodexFileCursor>(StringComparer.Ordinal);
            if (resumeId is not null && Directory.Exists(sessions) && !IsLink(sessions))
            {
                foreach (var path in Directory.EnumerateFiles(sessions, $"rollout-*{resumeId}*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true, MaxRecursionDepth = 3,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    }).Take(MaxSources))
                {
                    using var source = OpenSource(path);
                    if (ReadMetadata(source) is not { } metadata || ReadThread(metadata) != resumeId) continue;
                    var offset = source.Length;
                    baseline[path] = new(offset, Anchor(source, offset), resumeId, Baseline: true);
                }
            }

            using var worker = Process.GetCurrentProcess();
            var version = ReadVersion(start);
            var started = Now();
            var manifest = new CodexCallLaunch(CodexResponseParser.Hash(Guid.NewGuid().ToByteArray()),
                registration.ProjectId, registration.RunId, registration.LeaseId, registration.InstanceId,
                registration.HostId, registration.Fence, started, version, ReadCgroupRef());
            var reader = new CodexReaderState(sessions, worker.Id, new DateTimeOffset(worker.StartTime.ToUniversalTime())
                .ToUnixTimeMilliseconds(), null, baseline, new(started, null, 0, null, null, "open"));
            outbox.Register(registration.RunnerId, manifest, reader);
            lock (gate)
            {
                launch = manifest;
                state = reader;
            }
        }
        catch (Exception ex) when (IsCaptureFault(ex))
        {
            log($"model-call capture registration failed ({ex.GetType().Name})");
        }
    }

    public void ObserveOutput(string line)
    {
        if (!line.Contains("thread.started", StringComparison.Ordinal)) return;
        lock (gate)
        {
            if (launch is null || state is null || state.RootThread is not null) return;
            try
            {
                using var output = JsonDocument.Parse(line);
                if (CodexResponseParser.Text(output.RootElement, "type") != "thread.started" ||
                    CodexResponseParser.ThreadId(CodexResponseParser.Text(output.RootElement, "thread_id")) is not { } thread)
                    return;
                state = state with { RootThread = thread };
                var next = state with { Progress = state.Progress with
                    { ObservedAtMs = Math.Max(Now(), state.Progress.ObservedAtMs + 1) } };
                if (outbox.SaveCheckpoint(launch.StreamId, state.Progress.ObservedAtMs, next))
                    state = next;
            }
            catch (Exception ex) when (IsCaptureFault(ex))
            {
                log($"model-call thread registration failed ({ex.GetType().Name})");
            }
        }
    }

    public async Task MonitorAsync(CancellationToken ct)
    {
        try
        {
            using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await ticks.WaitForNextTickAsync(ct))
            {
                lock (gate) DrainLocked(null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public void Finish(bool interrupted)
    {
        lock (gate) DrainLocked(interrupted ? "interrupted" : "closed");
    }

    private void DrainLocked(string? terminal)
    {
        if (launch is not null && state is not null)
            state = Drain(outbox, launch, state, terminal, log, percent =>
            {
                var band = percent >= 90 ? 90 : percent >= 70 ? 70 : 0;
                if (band > capacityBand) log($"model-call outbox reached {band}% of its host budget");
                capacityBand = band;
            });
    }

    internal static bool WorkerAlive(CodexReaderState reader)
    {
        try
        {
            using var worker = Process.GetProcessById(reader.WorkerPid);
            return !worker.HasExited
                && new DateTimeOffset(worker.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() == reader.WorkerStartMs;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    internal static CodexReaderState Drain(CodexCallOutbox outbox, CodexCallLaunch launch,
        CodexReaderState persisted, string? terminal, Action<string> log, Action<int>? capacity = null, TimeProvider? clock = null)
    {
        terminal = persisted.PendingTerminal ?? terminal;
        var state = persisted;
        clock ??= TimeProvider.System;
        try
        {
            // Keep the terminal scan bounded even for a dead producer with a large backlog.
            for (var pass = 0; pass < (terminal is null ? 1 : 32); pass++)
            {
                var now = clock.GetUtcNow();
                var (next, calls, more) = Read(launch, state, terminal, now);
                next = next with { PendingTerminal = more ? terminal : null };
                if (!outbox.Save(launch.StreamId, state.Progress.ObservedAtMs, next, calls, capacity))
                    break;
                state = next;
                if (!more) break;
            }
        }
        catch (Exception ex) when (IsCaptureFault(ex))
        {
            log($"model-call source drain incomplete ({ex.GetType().Name})");
            var gap = WithGap(state, launch, terminal, clock.GetUtcNow().ToUnixTimeMilliseconds());
            try
            {
                if (outbox.SaveCheckpoint(launch.StreamId, state.Progress.ObservedAtMs, gap))
                    state = gap;
            }
            catch (Exception write) when (IsCaptureFault(write))
            {
                log($"model-call coverage checkpoint failed ({write.GetType().Name})");
            }
        }
        return state;
    }

    private static CodexReaderState WithGap(CodexReaderState state, CodexCallLaunch launch, string? terminal, long observed)
    {
        var progress = state.Progress;
        var now = Math.Max(observed, progress.ObservedAtMs + 1);
        return state with { PendingTerminal = terminal, Progress = progress with
        {
            ObservedAtMs = now,
            GapFromMs = progress.GapFromMs ?? progress.LastSourceAtMs ?? launch.StartedAtMs,
            GapUntilMs = now,
            State = "open",
        } };
    }

    private static (CodexReaderState State, List<CodexCallEvent> Calls, bool More) Read(
        CodexCallLaunch launch, CodexReaderState state, string? terminal, DateTimeOffset observed)
    {
        var files = new Dictionary<string, CodexFileCursor>(state.Files, StringComparer.Ordinal);
        var calls = new List<CodexCallEvent>();
        var progress = state.Progress;
        long? last = progress.LastSourceAtMs;
        var rejected = progress.RejectedFrames;
        var partialFrames = 0;
        var more = false;
        var gap = false;
        long bytes = 0;
        if (state.RootThread is { } root)
        {
            foreach (var entry in files.Where(entry => entry.Value.Thread != root && entry.Value.Baseline).ToArray())
                files.Remove(entry.Key);
            var candidates = Candidates(state, launch, files, observed.UtcDateTime.Date);
            var threads = new HashSet<string>(files.Values.Where(x => x.Thread is not null).Select(x => x.Thread!)) { root };
            var awaitingParent = new List<(string Path, string Thread, string Parent)>();
            foreach (var path in candidates)
            {
                if (files.ContainsKey(path)) continue;
                try
                {
                    using var journal = OpenSource(path);
                    if (ReadMetadata(journal) is not { } meta || ReadThread(meta) is not { } id) continue;
                    if (id == root)
                        files.Add(path, ResumeRotated(journal, files, id));
                    else if (ReadParent(meta) is { } parent)
                        awaitingParent.Add((path, id, parent));
                }
                catch (FileNotFoundException) { }
            }
            bool added;
            do
            {
                added = false;
                for (var i = awaitingParent.Count - 1; i >= 0; i--)
                {
                    var member = awaitingParent[i];
                    if (!threads.Contains(member.Parent)) continue;
                    files.Add(member.Path, new(Thread: member.Thread));
                    threads.Add(member.Thread);
                    awaitingParent.RemoveAt(i);
                    added = true;
                }
            }
            while (added);

            foreach (var (path, existing) in files.ToArray())
            {
                if (bytes >= TargetScanBytes || calls.Count >= CodexCallBatch.MaxEvents)
                {
                    more = true;
                    break;
                }
                FileStream source;
                try { source = OpenSource(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Renamed segments are discovered by their verified session
                    // header. An unread missing file is an observable gap.
                    if (!files.Any(other => other.Key != path && other.Value.Thread == existing.Thread))
                        gap = true;
                    files.Remove(path);
                    continue;
                }

                using var journal = source;
                var cursor = existing;
                if (journal.Length < cursor.Offset || Anchor(journal, cursor.Offset) != cursor.Anchor)
                {
                    if (ReadMetadata(journal) is not { } meta || ReadThread(meta) != existing.Thread)
                    {
                        // A replacement with an incomplete header may finish on the next sweep.
                        if (terminal is not null) gap = true;
                        continue;
                    }
                    cursor = new(Thread: existing.Thread);
                    gap = true;
                }

                journal.Position = cursor.Offset;
                while (journal.Position < journal.Length && bytes < TargetScanBytes && calls.Count < CodexCallBatch.MaxEvents)
                {
                    var start = journal.Position;
                    var (line, complete) = ReadLine(journal, MaxFrameBytes);
                    bytes += journal.Position - start;
                    if (!complete)
                    {
                        partialFrames++;
                        break;
                    }

                    if (line is null)
                    {
                        rejected++;
                        gap = true;
                    }
                    else
                    {
                        try
                        {
                            using var frame = JsonDocument.Parse(line);
                            cursor = CodexResponseParser.Read(frame.RootElement, cursor, launch, start,
                                state.Sequence + calls.Count + 1, out var call, out var bad);
                            if (bad) { rejected++; gap = true; }
                            if (call is not null)
                            {
                                calls.Add(call);
                                last = Math.Max(last ?? 0, call.HappenedAtMs);
                            }
                        }
                        catch (JsonException) { rejected++; gap = true; }
                    }
                    cursor = cursor with { Offset = journal.Position };
                }
                if (journal.Position < journal.Length) more = true;
                files[path] = cursor with { Anchor = Anchor(journal, cursor.Offset) };
            }
        }

        var now = Math.Max(observed.ToUnixTimeMilliseconds(), progress.ObservedAtMs + 1);
        if (terminal is not null && !more)
        {
            rejected += partialFrames;
            gap |= partialFrames > 0 || last is null;
        }
        var next = state with
        {
            Files = files,
            Sequence = state.Sequence + calls.Count,
            Progress = new(now, last, rejected, gap ? progress.GapFromMs ?? progress.LastSourceAtMs ?? launch.StartedAtMs : progress.GapFromMs,
                gap ? now : progress.GapUntilMs, more ? "open" : terminal ?? "open"),
        };
        return (next, calls, more);
    }

    private static CodexFileCursor ResumeRotated(FileStream journal, Dictionary<string, CodexFileCursor> files, string thread)
    {
        foreach (var (path, cursor) in files)
            if (cursor.Thread == thread && cursor.Offset > 0 && !File.Exists(path) && journal.Length >= cursor.Offset &&
                Anchor(journal, cursor.Offset) == cursor.Anchor)
                return cursor;
        return new(Thread: thread);
    }

    private static IEnumerable<string> Candidates(CodexReaderState state, CodexCallLaunch launch,
        Dictionary<string, CodexFileCursor> tracked, DateTime observedDay)
    {
        if (!Directory.Exists(state.SessionsRoot) || IsLink(state.SessionsRoot)) yield break;
        var first = DateTimeOffset.FromUnixTimeMilliseconds(launch.StartedAtMs).UtcDateTime.Date.AddDays(-1);
        var last = observedDay.AddDays(1);
        var found = new HashSet<string>(StringComparer.Ordinal);
        // Start at the newest day and keep discovery bounded after a long outage.
        for (var day = last; day >= first && (last - day).TotalDays <= 8; day = day.AddDays(-1))
        {
            var year = Path.Combine(state.SessionsRoot, day.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture));
            var month = Path.Combine(year, day.ToString("MM", System.Globalization.CultureInfo.InvariantCulture));
            var folder = Path.Combine(month, day.ToString("dd", System.Globalization.CultureInfo.InvariantCulture));
            if (!Directory.Exists(folder) || IsLink(year) || IsLink(month) || IsLink(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "rollout-*.jsonl*", SourceEnumeration))
            {
                if (tracked.ContainsKey(path) || !found.Add(path) ||
                    new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds() < launch.StartedAtMs)
                    continue;
                yield return path;
                if (found.Count >= MaxSources) yield break;
            }
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static FileStream OpenSource(string path)
    {
        if (IsLink(path)) throw new IOException("A Codex source is a symbolic link.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
    }

    private static JsonElement? ReadMetadata(FileStream source)
    {
        var (line, complete) = ReadLine(source, 2 * 1024 * 1024);
        if (!complete || line is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            return CodexResponseParser.Text(doc.RootElement, "type") == "session_meta"
                ? CodexResponseParser.Property(doc.RootElement, "payload").Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadThread(JsonElement meta) =>
        CodexResponseParser.Text(meta, "model_provider") is null or "openai"
            ? CodexResponseParser.ThreadId(CodexResponseParser.Text(meta, "id")) : null;

    private static string? ReadParent(JsonElement meta)
    {
        var source = CodexResponseParser.Property(meta, "source");
        var subagent = CodexResponseParser.Property(source, "subagent");
        var spawn = CodexResponseParser.Property(subagent, "thread_spawn");
        return CodexResponseParser.ThreadId(CodexResponseParser.Text(spawn, "parent_thread_id"));
    }

    private static (byte[]? Line, bool Complete) ReadLine(FileStream source, int limit)
    {
        using var bytes = new MemoryStream();
        var oversized = false;
        while (source.ReadByte() is var next && next >= 0)
        {
            if (next == '\n') return (oversized ? null : bytes.ToArray(), true);
            if (bytes.Length >= limit) oversized = true;
            if (!oversized) bytes.WriteByte((byte)next);
        }
        return (null, false);
    }

    private static string? Anchor(FileStream source, long offset)
    {
        if (offset == 0) return null;
        Span<byte> tail = stackalloc byte[(int)Math.Min(offset, 512)];
        source.Position = offset - tail.Length;
        source.ReadExactly(tail);
        return CodexResponseParser.Hash(tail);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string? ReadCgroupRef()
    {
        const string path = "/proc/self/cgroup";
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return null;
        try { return CodexResponseParser.Hash("codex-cgroup-v1:" + File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadVersion(ProcessStartInfo cli)
    {
        var start = new ProcessStartInfo(cli.FileName) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cli.WorkingDirectory };
        foreach (var key in start.Environment.Keys.ToArray())
            if (!cli.Environment.ContainsKey(key)) start.Environment.Remove(key);
        foreach (var item in cli.Environment) start.Environment[item.Key] = item.Value;
        start.ArgumentList.Add("--version");
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            var line = process.StandardOutput.ReadLine();
            return process.ExitCode == 0 && line is { Length: <= 64 } && CliVersion().Match(line) is { Success: true } version
                ? version.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    internal static bool IsCaptureFault(Exception error)
        => error is IOException or UnauthorizedAccessException or SqliteException or JsonException or ArgumentException;

    [GeneratedRegex(@"\Acodex-cli ([0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}(?:-[a-z0-9.]{1,20})?)\s*\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex CliVersion();
}
