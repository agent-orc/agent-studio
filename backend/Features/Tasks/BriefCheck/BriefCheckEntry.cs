using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>
/// Starts the brief check when a card enters Ready (AGT-4727). The lane writers
/// call it under the lane lock, so the pending record is on the card before any
/// claimer can see the card in Ready.
///
/// <para>A record is written only while <see cref="BriefCheckService"/> runs:
/// the check can hold a card only when a worker is there to settle it. The
/// configuration key <see cref="EnabledKey"/> switches the check off for a whole
/// host; the project setting <see cref="BriefCheckSetting.Enabled"/> for one
/// project.</para>
/// </summary>
public sealed class BriefCheckEntry(IConfiguration configuration, ProjectSettingsService settings,
    ILogger<BriefCheckEntry> logger, TimeProvider? clock = null)
{
    public const string EnabledKey = "BriefCheck:Enabled";

    /// <summary>
    /// The value of <see cref="EnabledKey"/> when the configuration does not
    /// set it. The test assemblies set it to false before their first test, so
    /// a host in an unrelated test never holds a Ready card or starts a model
    /// call; a test that wants the check sets the key.
    /// </summary>
    public static bool EnabledByDefault { get; set; } = true;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private volatile bool _workerRunning;

    public bool Enabled => configuration.GetValue(EnabledKey, EnabledByDefault);

    /// <summary>True while the worker runs on a host where the check is enabled.</summary>
    public bool Active => _workerRunning && Enabled;

    internal void SetWorkerRunning(bool running) => _workerRunning = running;

    public BriefCheckSetting Setting(string project) => settings.Get(project).BriefCheck ?? new BriefCheckSetting();

    internal bool Applies(string project, string? creationSource) =>
        Active && Setting(project).EffectiveEnabled && !BriefCheckGate.IsExempt(creationSource);

    /// <summary>The record of a card created directly in Ready, or null when no check applies.</summary>
    public JsonElement? ForCreate(string project, string? creationSource, string? summary, string? brief) =>
        Applies(project, creationSource)
            ? BriefCheckGate.ToJson(new BriefCheckRecord
            {
                Status = BriefCheckStatuses.Pending,
                Hash = BriefCheckGate.Hash(summary, brief),
                UpdatedAt = _clock.GetUtcNow().UtcDateTime,
            })
            : null;

    /// <summary>
    /// Records the entry of a card into Ready. Writes a pending record unless
    /// the same summary and brief already have a verdict. A failure leaves the
    /// card claimable: the check never stops a card.
    /// </summary>
    public void OnReadyEntry(string folderPath, string project)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folderPath, "task.json")));
            var raw = document.RootElement;
            if (!Applies(project, ReadString(raw, "creationSource"))) return;
            var record = BriefCheckGate.Read(raw);
            if (record?.Status == BriefCheckStatuses.Skipped) return;
            var hash = BriefCheckGate.Hash(ReadString(raw, "summary"), ReadBrief(folderPath));
            if (Next(record, hash, _clock.GetUtcNow().UtcDateTime) is { } next)
                TaskJsonFile.UpdateField(folderPath, BriefCheckGate.Field, BriefCheckGate.ToJson(next), logger);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "brief-check entry could not be recorded for {Folder}; the card stays claimable", folderPath);
        }
    }

    /// <summary>
    /// The record after an entry into Ready. The same hash with a pass, an
    /// unavailable check or a release needs no new call. The same hash with
    /// findings holds the card again so the routing returns it to Preparation.
    /// </summary>
    internal static BriefCheckRecord? Next(BriefCheckRecord? record, string hash, DateTime nowUtc)
    {
        if (record is null || record.Hash != hash)
            return new BriefCheckRecord { Status = BriefCheckStatuses.Pending, Hash = hash, UpdatedAt = nowUtc };
        return record.Status is BriefCheckStatuses.Pass or BriefCheckStatuses.Unavailable or BriefCheckStatuses.Released
            ? null
            : record with { UpdatedAt = nowUtc };
    }

    internal static string ReadBrief(string folderPath)
    {
        var path = Path.Combine(folderPath, "prompt.md");
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    internal static string? ReadString(JsonElement raw, string name) =>
        raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
