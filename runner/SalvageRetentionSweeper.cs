using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Runner-owned timer that applies <see cref="SalvageRetentionPolicy"/> to the
/// host salvage directory and this runner's salvage refs (AGT-2999), and keeps
/// the salvage store snapshot the capability advertisement reports.
///
/// <para>
/// Order per sweep: inventory tarballs and refs, resolve card facts from the
/// Task Server, decide, then delete. Each deletion rechecks active runs while
/// holding the same gate as run admission, so a newly claimed card cannot
/// start while its salvage is being deleted. In <c>report</c> mode the sweep
/// logs what it would delete and deletes nothing.
/// </para>
/// </summary>
internal sealed class SalvageRetentionSweeper
{
    public const string ModeApply = "apply";
    public const string ModeReport = "report";
    public const string ModeOff = "off";

    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan InventoryInterval = TimeSpan.FromMinutes(15);
    internal const string StateFileName = "salvage-retention.json";

    private readonly string _salvageDir;
    private readonly string _mode;
    private readonly SalvageRetentionSettings _settings;
    private readonly TimeSpan _sweepInterval;
    private readonly string? _statePath;
    private readonly ISalvageCardDirectory _cards;
    private readonly ISalvageRefStore? _refs;
    private readonly Func<IReadOnlyCollection<string>> _activeCardKeys;
    private readonly SemaphoreSlim _runAdmissionGate;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<CancellationToken, Task>? _worktreeSweep;
    private readonly Func<CancellationToken, Task>? _repositoryMaintenance;
    private readonly ReadTarballIdentity _readIdentity;
    private SalvageSweepDto? _lastSweep;
    private SalvageStoreDto? _current;

    public SalvageRetentionSweeper(
        RunnerOptions options,
        ISalvageCardDirectory cards,
        ISalvageRefStore? refs,
        Func<IReadOnlyCollection<string>> activeCardKeys,
        Action<string> log,
        Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        SemaphoreSlim? runAdmissionGate = null,
        Func<CancellationToken, Task>? worktreeSweep = null,
        Func<CancellationToken, Task>? repositoryMaintenance = null,
        ReadTarballIdentity? readIdentity = null)
    {
        _salvageDir = Path.GetFullPath(options.SalvageDir);
        _mode = options.SalvageRetentionMode;
        _settings = new SalvageRetentionSettings(options.SalvageRetentionDays, options.SalvageMaxPerCard);
        _sweepInterval = TimeSpan.FromHours(Math.Max(1, options.SalvageSweepHours));
        _statePath = string.IsNullOrWhiteSpace(options.StateDir)
            ? null
            : Path.Combine(options.StateDir, StateFileName);
        _cards = cards;
        _refs = refs;
        _activeCardKeys = activeCardKeys;
        _runAdmissionGate = runAdmissionGate ?? new SemaphoreSlim(1, 1);
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
        _worktreeSweep = worktreeSweep;
        _repositoryMaintenance = repositoryMaintenance;
        _readIdentity = readIdentity ?? SalvageTarballIdentity.Read;
        _lastSweep = LoadLastSweep();
    }

    /// <summary>Latest measured store with the last sweep; null before the first inventory.</summary>
    public SalvageStoreDto? Current => Volatile.Read(ref _current);

    public async Task RunAsync(CancellationToken shutdown)
    {
        _log(
            $"salvage-retention started mode={_mode} path={_salvageDir} retentionDays={_settings.RetentionDays} " +
            $"maxPerCard={_settings.MaxPerCard} sweepHours={_sweepInterval.TotalHours:0} refs={(_refs is null ? "off" : "on")}");
        UpdateInventory(shutdown);
        var nextSweep = _utcNow() + InitialDelay;
        while (!shutdown.IsCancellationRequested)
        {
            var wait = nextSweep - _utcNow();
            if (wait > InventoryInterval) wait = InventoryInterval;
            if (wait > TimeSpan.Zero)
            {
                try { await _delay(wait, shutdown); }
                catch (OperationCanceledException) { return; }
            }
            if (_utcNow() >= nextSweep)
            {
                if (_mode != ModeOff)
                {
                    try
                    {
                        await SweepOnceAsync(shutdown);
                        if (_mode == ModeApply && _worktreeSweep is not null)
                            await _worktreeSweep(shutdown);
                    }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        var now = _utcNow();
                        RecordSweep(new SalvageSweepDto(
                            now, now, _mode, "failed", 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, OneLine(exception.Message)));
                        _log($"salvage-retention sweep failed; retrying next interval: {exception.Message}");
                    }
                }
                // Separate from the sweep above: it needs no Task Server, so an
                // unreachable server must not keep a full disk from being cleaned.
                if (_mode == ModeApply && _repositoryMaintenance is not null)
                {
                    try
                    {
                        await _repositoryMaintenance(shutdown);
                    }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        _log($"shared-repository-maintenance failed; retrying next interval: {OneLine(exception.Message)}");
                    }
                }
                nextSweep = _utcNow() + _sweepInterval;
            }
            UpdateInventory(shutdown);
        }
    }

    private void UpdateInventory(CancellationToken shutdown)
    {
        try { RefreshInventory(shutdown); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    public SalvageStoreDto RefreshInventory() => RefreshInventory(CancellationToken.None);

    private SalvageStoreDto RefreshInventory(CancellationToken ct)
    {
        SalvageStoreDto store;
        try
        {
            store = ToStore(SalvageTarballStore.Inventory(_salvageDir, ct, forDeletion: false));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Measurement is diagnostics only; it must never end the daemon's timer.
            _log($"salvage-retention inventory failed path={_salvageDir}: {exception.Message}");
            store = new SalvageStoreDto(_utcNow(), _salvageDir, Directory.Exists(_salvageDir), 0, 0, 0, 0,
                null, null, _mode, _settings.RetentionDays, _settings.MaxPerCard, _lastSweep);
        }
        Volatile.Write(ref _current, store);
        return store;
    }

    public async Task<SalvageSweepDto> SweepOnceAsync(CancellationToken ct)
    {
        var startedAt = _utcNow();
        var apply = _mode == ModeApply;
        var inventory = SalvageTarballStore.Inventory(_salvageDir, ct, readIdentity: _readIdentity);
        // A restored publication must wait for a fresh retention decision.
        var failures = apply ? SalvageTarballStore.RestoreInterruptedClaims(_salvageDir, _log, ct) : 0;
        IReadOnlyList<SalvageRefRepository> repositories = _refs is null ? [] : await _refs.CollectAsync(ct);
        foreach (var failed in repositories.Where(repository => repository.Error is not null))
        {
            failures++;
            _log($"salvage-retention refs-skipped repo={failed.RepoPath} error={OneLine(failed.Error!)}");
        }

        var refs = repositories.SelectMany(repository => repository.Refs).ToArray();
        var entries = inventory.Tarballs.Concat(refs).ToArray();
        var references = entries
            .Where(entry => entry.CardKey is not null)
            .Select(entry => new SalvageCardReference(entry.ProjectId, entry.CardKey!))
            .Distinct()
            .ToArray();
        var cards = references.Length == 0
            ? new Dictionary<string, SalvageCardFacts>()
            : await _cards.ResolveAsync(references, ct);
        var decisions = SalvageRetentionPolicy.Decide(
            entries,
            cards,
            ActiveCardKeys(),
            _settings,
            _utcNow(),
            startedAt);

        var protectedByActiveRun = decisions.Count(decision => decision.Reason == SalvageRetentionReason.KeepActiveRun);
        var withoutCreationTime = inventory.Tarballs.Count(entry => entry.MissingBirthTime);
        var tarballsEligible = 0;
        long tarballBytesEligible = 0;
        var tarballsDeleted = 0;
        long tarballBytesDeleted = 0;
        var refsEligible = 0;
        var refsDeleted = 0;

        foreach (var decision in decisions.Where(item => item.Delete && item.Entry.Kind == SalvageEntryKind.Tarball))
        {
            var entry = decision.Entry;
            if (entry.MissingBirthTime) continue;
            if (!apply)
            {
                if (ActiveCardKeys().Contains(entry.CardKey!))
                {
                    protectedByActiveRun++;
                    continue;
                }
                tarballsEligible++;
                tarballBytesEligible += entry.SizeBytes;
                _log($"salvage-retention would-delete kind=tarball entry={entry.Id} card={entry.CardKey} bytes={entry.SizeBytes} reason={SalvageRetentionPolicy.Slug(decision.Reason)}");
                continue;
            }

            await _runAdmissionGate.WaitAsync(ct);
            try
            {
                if (ActiveCardKeys().Contains(entry.CardKey!))
                {
                    protectedByActiveRun++;
                    continue;
                }
                tarballsEligible++;
                tarballBytesEligible += entry.SizeBytes;
                if (SalvageTarballStore.TryDelete(_salvageDir, entry, out var error, readIdentity: _readIdentity))
                {
                    tarballsDeleted++;
                    tarballBytesDeleted += entry.SizeBytes;
                    _log($"salvage-retention deleted kind=tarball entry={entry.Id} card={entry.CardKey} bytes={entry.SizeBytes} reason={SalvageRetentionPolicy.Slug(decision.Reason)}");
                }
                else if (error == SalvageTarballStore.MissingCreationTime)
                {
                    withoutCreationTime++;
                }
                else
                {
                    failures++;
                    _log($"salvage-retention delete-failed kind=tarball entry={entry.Id} card={entry.CardKey} error={OneLine(error ?? "unknown")}");
                }
            }
            finally
            {
                _runAdmissionGate.Release();
            }
        }

        foreach (var repository in repositories.Where(repository => repository.Error is null))
        {
            var selected = new List<SalvageRetentionDecision>();
            foreach (var decision in decisions.Where(item =>
                         item.Delete
                         && item.Entry.Kind == SalvageEntryKind.GitRef
                         && repository.Refs.Contains(item.Entry)))
            {
                selected.Add(decision);
            }
            if (selected.Count == 0) continue;
            if (!apply)
            {
                foreach (var decision in selected)
                {
                    if (ActiveCardKeys().Contains(decision.Entry.CardKey!))
                    {
                        protectedByActiveRun++;
                        continue;
                    }
                    refsEligible++;
                    _log($"salvage-retention would-delete kind=ref ref={decision.Entry.Id} card={decision.Entry.CardKey} sha={decision.Entry.Sha} integration={repository.IntegrationBranch} reason={SalvageRetentionPolicy.Slug(decision.Reason)}");
                }
                continue;
            }
            if (_refs is null) continue;

            // Bound each admission pause to one Git push batch. Another run
            // may start between batches; the active set is re-read each time.
            foreach (var batch in selected.Chunk(50))
            {
                await _runAdmissionGate.WaitAsync(ct);
                try
                {
                    var active = ActiveCardKeys();
                    var eligible = batch.Where(decision => !active.Contains(decision.Entry.CardKey!)).ToArray();
                    protectedByActiveRun += batch.Length - eligible.Length;
                    if (eligible.Length == 0) continue;
                    refsEligible += eligible.Length;

                    var results = await _refs.DeleteAsync(repository, eligible.Select(item => item.Entry).ToArray(), ct);
                    foreach (var decision in eligible)
                    {
                        var entry = decision.Entry;
                        if (results.TryGetValue(entry.Id, out var error) && error is null)
                        {
                            refsDeleted++;
                            _log($"salvage-retention deleted kind=ref ref={entry.Id} card={entry.CardKey} sha={entry.Sha} integration={repository.IntegrationBranch} reason={SalvageRetentionPolicy.Slug(decision.Reason)}");
                        }
                        else
                        {
                            failures++;
                            _log($"salvage-retention delete-failed kind=ref ref={entry.Id} card={entry.CardKey} error={OneLine(error ?? "no result")}");
                        }
                    }
                }
                finally
                {
                    _runAdmissionGate.Release();
                }
            }
        }

        var skipReason = withoutCreationTime == 0
            ? null
            : $"kept {withoutCreationTime} {(withoutCreationTime == 1 ? "tarball" : "tarballs")} because {SalvageTarballStore.MissingCreationTime}";
        var sweep = new SalvageSweepDto(
            startedAt,
            _utcNow(),
            _mode,
            failures == 0 ? "completed" : "completed-with-failures",
            inventory.Tarballs.Count,
            tarballsEligible,
            tarballBytesEligible,
            tarballsDeleted,
            tarballBytesDeleted,
            refs.Length,
            refsEligible,
            refsDeleted,
            protectedByActiveRun,
            failures,
            skipReason);
        var kept = decisions
            .Where(decision => !decision.Delete && !decision.Entry.MissingBirthTime)
            .GroupBy(decision => SalvageRetentionPolicy.Slug(decision.Reason))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}:{group.Count()}");
        _log(
            $"salvage-retention sweep mode={sweep.Mode} status={sweep.Status} " +
            $"tarballs={sweep.TarballsInspected} tarballsEligible={sweep.TarballsEligible} " +
            $"tarballsDeleted={sweep.TarballsDeleted} bytesDeleted={sweep.TarballBytesDeleted} " +
            $"bytesEligible={sweep.TarballBytesEligible} refs={sweep.RefsInspected} " +
            $"refsEligible={sweep.RefsEligible} refsDeleted={sweep.RefsDeleted} " +
            $"protectedByActiveRun={sweep.ProtectedByActiveRun} failures={sweep.Failures} " +
            $"kept=[{string.Join(',', kept)}]" + (skipReason is null ? "" : $" {skipReason}"));
        RecordSweep(sweep);
        return sweep;
    }

    private IReadOnlySet<string> ActiveCardKeys()
        => _activeCardKeys()
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(SalvageRetentionPolicy.NormalizeCardKey)
            .ToHashSet(StringComparer.Ordinal);

    private SalvageStoreDto ToStore(SalvageTarballInventory inventory)
        => new(
            _utcNow(),
            inventory.Root,
            inventory.Exists,
            inventory.SizeBytes,
            inventory.EntryCount,
            inventory.Tarballs.Count,
            inventory.UnrecognizedCount,
            inventory.OldestEntry,
            inventory.OldestEntryAt,
            _mode,
            _settings.RetentionDays,
            _settings.MaxPerCard,
            _lastSweep);

    private void RecordSweep(SalvageSweepDto sweep)
    {
        _lastSweep = sweep;
        if (_statePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var temporary = _statePath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(sweep));
            File.Move(temporary, _statePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log($"salvage-retention state write failed path={_statePath}: {exception.Message}");
        }
    }

    private SalvageSweepDto? LoadLastSweep()
    {
        if (_statePath is null || !File.Exists(_statePath)) return null;
        try
        {
            return JsonSerializer.Deserialize<SalvageSweepDto>(File.ReadAllText(_statePath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string OneLine(string value)
    {
        var line = value.ReplaceLineEndings(" ").Trim();
        return line.Length <= 300 ? line : line[..300];
    }
}
