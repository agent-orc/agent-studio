using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.DecisionRecords;

namespace AgentStudio.Tasks;

/// <summary>
/// Starts the brief check on eligible entries into Ready. The lane writers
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
    ILogger<BriefCheckEntry> logger, TimelineLog timeline, AttemptAuthorityService? attemptAuthority = null,
    TimeProvider? clock = null, StudioDecisionStore? decisions = null)
{
    public const string EnabledKey = "BriefCheck:Enabled";
    internal const string IneligibleActorDetail = "brief-check-recheck-ineligible-actor";

    private static readonly HashSet<string> ExcludedCauses = new(StringComparer.Ordinal)
    {
        LaneChangeCauses.IntegrationRecovery,
        LaneChangeCauses.QualityLoop,
        LaneChangeCauses.GateFailure,
        LaneChangeCauses.ClaimEnvironmentRetry,
        LaneChangeCauses.RunnerRequeue,
        LaneChangeCauses.LeaseRecovery,
        LaneChangeCauses.ReviewInfrastructure,
        LaneChangeCauses.AcceptanceIntegrationFailed,
    };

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
            ? Pending(BriefCheckGate.Hash(summary, brief))
            : null;

    /// <summary>
    /// Records a first check or a recheck of an edited brief promoted by a person
    /// or operator. Returns a lane-change detail when the actor prevents a
    /// recheck and leaves old findings open. Recovery and review rounds bypass entry.
    /// </summary>
    public string? OnReadyEntry(string folderPath, TaskInfo source, string? actor, string? transitionCause)
    {
        try
        {
            transitionCause = transitionCause?.Trim();
            if (transitionCause is not null && ExcludedCauses.Contains(transitionCause)) return null;
            if (!Applies(source.ProjectName, source.CreationSource)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folderPath, "task.json")));
            var raw = document.RootElement;
            var record = BriefCheckGate.Read(raw);
            if (record?.Status == BriefCheckStatuses.Skipped) return null;

            var hasVerdict = record?.Status is BriefCheckStatuses.Pass or BriefCheckStatuses.Findings
                or BriefCheckStatuses.Unavailable or BriefCheckStatuses.Released;
            if (hasVerdict && source.State is not (TaskStates.Backlog or TaskStates.Preparation)) return null;
            if (!hasVerdict && HasBeenClaimed(source, folderPath)) return null;

            var hash = BriefCheckGate.Hash(ReadString(raw, "summary"), ReadBrief(folderPath));
            if (record?.Hash == hash) return null;
            if (hasVerdict && !IsOperatorPromotion(actor, transitionCause))
                return record?.Status == BriefCheckStatuses.Findings ? IneligibleActorDetail : null;

            var holdId = record?.Status is BriefCheckStatuses.Findings or BriefCheckStatuses.Pending or BriefCheckStatuses.Running
                ? record.DecisionId : null;
            if (record?.Status == BriefCheckStatuses.Findings && holdId is { } id
                && decisions?.Read(id)?.Timeline.Any(step => step.BriefHold is not null) == true)
            {
                var now = _clock.GetUtcNow().UtcDateTime;
                var step = new StudioDecisionStep("edited", now, StudioDecisionStatuses.Decided, "edited",
                    "The revised brief was promoted for a new check.",
                    [new(StudioDecisionDecider.ActorKind(actor), actor ?? TimelineActors.System, "edited", now)]);
                decisions.Append(id, "brief-check-edited", step,
                    _ => TaskJsonFile.UpdateField(folderPath, BriefCheckGate.Field, Pending(hash), logger));
            }
            else
                TaskJsonFile.UpdateField(folderPath, BriefCheckGate.Field, Pending(hash, holdId), logger);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "brief-check entry could not be recorded for {Folder}; the card stays claimable", folderPath);
        }
        return null;
    }

    private static bool IsOperatorPromotion(string? actor, string? transitionCause) =>
        TimelineActors.IsHuman(actor) || TimelineActors.IsOperatorAgent(actor)
        || (transitionCause == LaneChangeCauses.Promoted && TimelineActors.IsServiceAccount(actor));

    private JsonElement Pending(string hash, string? decisionId = null) => BriefCheckGate.ToJson(new BriefCheckRecord
    {
        Status = BriefCheckStatuses.Pending,
        Hash = hash,
        DecisionId = decisionId,
        UpdatedAt = _clock.GetUtcNow().UtcDateTime,
    });

    private bool HasBeenClaimed(TaskInfo source, string folderPath)
    {
        // The authority snapshot includes compacted attempts and can be read under the lane lock.
        var known = attemptAuthority?.ReadBoardAuthoritySnapshot().KnownTaskKeys;
        if (known is not null && (known.Contains(source.TaskKey) || known.Contains(source.Id)
            || (source.Key is { } key && known.Contains(key)))) return true;

        // Older cards and local pickups can have execution evidence outside attempt authority.
        return source.State == TaskStates.Progress || source.LastUsage is not null
            || !string.IsNullOrWhiteSpace(source.SessionName) || source.SessionChain.Count > 0
            || source.Provenance?.Transitions.Any(entry => entry.Lane == TaskStates.Progress) == true
            || timeline.ReadAll(folderPath).Any(entry => entry.Kind == TimelineEventKinds.AgentRunStarted
                || (entry.Kind == TimelineEventKinds.LaneChanged
                    && (entry.Details?.GetValueOrDefault("to") == TaskStates.Progress
                        || entry.Details?.GetValueOrDefault("from") == TaskStates.Progress)));
    }

    internal static string ReadBrief(string folderPath)
    {
        var path = Path.Combine(folderPath, "prompt.md");
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    internal static string? ReadString(JsonElement raw, string name) =>
        raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
