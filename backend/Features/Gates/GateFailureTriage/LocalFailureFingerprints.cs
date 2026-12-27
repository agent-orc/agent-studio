using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Gates;

/// <summary>
/// The failure history of an installation without a standalone Task Server
/// (AGT-5420). One card has one name in the store, <c>task.Key ?? task.Id</c>:
/// the gate reports the key and a runner reports the id of the same card.
/// </summary>
public sealed class LocalFailureFingerprints(
    FailureFingerprintStore store, TaskScannerService scanner, ProjectRegistry projects,
    TimeProvider time, ILogger<LocalFailureFingerprints> logger)
{
    /// <summary>The window of the diagnosis contract (<see cref="DeliveryFailureDiagnosisInput"/>).</summary>
    private static readonly TimeSpan DiagnosisWindow = TimeSpan.FromHours(24);

    /// <summary>Keeps the history a small part of a gate request; the newest fingerprints stay.</summary>
    internal const int MaxGateHistoryEntries = 500;

    public bool Available => store.Available;

    /// <summary>Records a platform observation and returns the cards of the fingerprint by their stored name.</summary>
    public IReadOnlyList<string> RecordAndReadCards(RecordFailureFingerprintRequest request, TimeSpan window)
    {
        FailureFingerprintStore.Validate(request);
        store.Record(request with { CardKey = StoredName(request.CardKey, Find(request.CardKey)) });
        return store.Read(request.Fingerprint, time.GetUtcNow().UtcDateTime - window,
                stored => StoredName(stored, Find(stored)))
            .FirstOrDefault()?.CardKeys ?? [];
    }

    /// <summary>
    /// Records an event for <paramref name="runner"/>; null when the credential
    /// is not bound to the project of the card.
    /// </summary>
    public FailureFingerprintHistoryDto? Record(RecordFailureFingerprintRequest request, RunnerPrincipal? runner, bool asIds)
    {
        FailureFingerprintStore.Validate(request);
        var card = Find(request.CardKey);
        if (!Allows(runner, card)) return null;
        store.Record(request with { CardKey = StoredName(request.CardKey, card) });
        return Read(request.Fingerprint, null, runner, asIds).Single();
    }

    /// <summary>
    /// The history a caller may see. A runner compares cards by id
    /// (<see cref="ReviewSubjectDto.TaskId"/>). A card that no longer exists
    /// keeps its stored name; its project is unknown, so a credential bound to
    /// named projects does not see it.
    /// </summary>
    public IReadOnlyList<FailureFingerprintHistoryDto> Read(
        string? fingerprint, DateTime? sinceUtc, RunnerPrincipal? runner, bool asIds)
        => store.Read(fingerprint, sinceUtc, stored =>
        {
            var card = Find(stored);
            return !Allows(runner, card) ? null : asIds ? card?.Id ?? stored : StoredName(stored, card);
        });

    /// <summary>
    /// The gate failures of the last 24 hours for a gate request. The card of
    /// the request appears as <paramref name="jobId"/>, the name its worker
    /// compares with. Null when the history cannot be read.
    /// </summary>
    public IReadOnlyList<FailureFingerprintHistoryDto>? ReadForGate(string jobId)
    {
        try
        {
            var own = StoredName(jobId, Find(jobId));
            return store.Read(null, time.GetUtcNow().UtcDateTime - DiagnosisWindow, stored =>
                {
                    var name = StoredName(stored, Find(stored));
                    return string.Equals(name, own, StringComparison.OrdinalIgnoreCase) ? jobId : name;
                })
                .Where(entry => entry.Fingerprint.StartsWith(BuildTestGateRunner.DiagnosticFingerprintPrefix, StringComparison.Ordinal))
                .OrderByDescending(entry => entry.LastSeen)
                .Take(MaxGateHistoryEntries)
                .ToArray();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "build_test_gate_fingerprint_history_unavailable job_id={JobId}", jobId);
            return null;
        }
    }

    /// <summary>Records a diagnosed gate failure. A failed write does not change the gate result.</summary>
    public void RecordGate(string jobId, string executor, string fingerprint, string reportKey)
    {
        try
        {
            var request = new RecordFailureFingerprintRequest(fingerprint, jobId, executor, "gate", reportKey);
            FailureFingerprintStore.Validate(request);
            store.Record(request with { CardKey = StoredName(jobId, Find(jobId)) });
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "build_test_gate_fingerprint_report_failed job_id={JobId}", jobId);
        }
    }

    private TaskInfo? Find(string card) => scanner.FindJobInPublication(card.Trim(), null);

    private static string StoredName(string name, TaskInfo? card) => card is null ? name.Trim() : card.Key ?? card.Id;

    private bool Allows(RunnerPrincipal? runner, TaskInfo? card)
        => card is null
            ? runner is null || runner.Projects.Contains(RunnerProjectBinding.AllProjects)
            : RunnerProjectBinding.Allows(runner, card.ProjectName, projects);
}

/// <summary>
/// Counts in the local failure ledger when the installation has no standalone
/// Task Server. Window, source and executor are those of
/// <see cref="TaskServerGateFailureFingerprintCounter"/>.
/// </summary>
public sealed class LocalGateFailureFingerprintCounter(
    LocalFailureFingerprints fingerprints, ILogger<LocalGateFailureFingerprintCounter> logger) : IGateFailureFingerprintCounter
{
    public Task<IReadOnlyList<string>?> RecordAndReadCardsAsync(
        string fingerprint, string cardKey, string reportKey, CancellationToken ct)
    {
        try
        {
            return Task.FromResult<IReadOnlyList<string>?>(fingerprints.RecordAndReadCards(
                new(fingerprint, cardKey, TaskServerGateFailureFingerprintCounter.Executor,
                    TaskServerGateFailureFingerprintCounter.Source, reportKey),
                TaskServerGateFailureFingerprintCounter.CountingWindow));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "gate-failure-fingerprint counter unavailable fingerprint={Fingerprint} card={CardKey}",
                fingerprint, cardKey);
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }
    }
}
