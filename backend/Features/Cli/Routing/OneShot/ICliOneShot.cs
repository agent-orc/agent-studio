using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>
/// Single point of code for one-shot CLI calls (Claude/Codex/Gemini in
/// <c>-p</c> / <c>exec</c> / one-prompt-one-response mode).
/// </summary>
/// <remarks>
/// <para>
/// Replaces eight independent <c>DefaultRunCliAsync</c> helpers scattered
/// across the runner / supervisor / ad-hoc services. Three of those eight
/// historically passed the prompt as a positional argv argument
/// (<c>-p &lt;multi-KB prompt&gt;</c>), which fails silently on Windows
/// shims for prompts over ~8 KB and was the root cause of the 2026-05-11
/// "every aspect verdict comes back Concerns" incident. The OneShot
/// service exposes one contract that enforces stdin-piped prompts,
/// captures latency, parses token + context-window data via
/// <see cref="ICliUsageParser"/>, and surfaces stderr + non-zero exit
/// codes that the legacy helpers ignored.
/// </para>
/// <para>
/// Stateless and thread-safe; safe to share across the process. Per-CLI
/// implementations live alongside this file and are dispatched via
/// <see cref="CliOneShotRegistry"/>.
/// </para>
/// </remarks>
public interface ICliOneShot
{
    /// <summary>CLI identifier this implementation handles (lowercase).</summary>
    string CliType { get; }

    /// <summary>
    /// Run one prompt and return the full result envelope. Never throws on
    /// CLI-level failures - those land as <c>Ok=false</c> with a populated
    /// <see cref="CliOneShotResult.Error"/>. Process-spawn failures or
    /// cancellation surface the same way so call sites can treat all
    /// failure modes uniformly.
    /// </summary>
    Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default);
}

/// <summary>One CLI invocation request. All optional fields fall back to
/// project / configuration defaults; the only required fields are the
/// CLI type, model, and prompt.</summary>
public sealed record CliOneShotRequest(
    string CliType,
    string Model,
    string Prompt)
{
    /// <summary>Consumer policy key when the step id is more specific than the selection class.</summary>
    public string? SelectionConsumer { get; init; }
    /// <summary>Use the caller's route as the primary for this workload.</summary>
    public bool IsExplicitPin { get; init; }
    public string? PipelineType { get; init; }
    /// <summary>Optional thinking/reasoning level for CLIs and models that
    /// support one. Unsupported combinations are normalized away by the
    /// concrete runner.</summary>
    public string? ThinkingLevel { get; init; }

    /// <summary>Host Claude uses this directory in the local profile. Networked
    /// host calls use an empty temporary directory instead.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Wall-clock cap. The child is killed when this elapses.
    /// Defaults to two minutes when null.</summary>
    public TimeSpan? Timeout { get; init; }

    public int? ClaudeMaxOutputTokens { get; init; }

    /// <summary>Tag for <see cref="AdHoc.AdHocUsageRecorder"/> so the
    /// per-source usage chart can attribute spend.</summary>
    public string? Source { get; init; }

    /// <summary>Project slug for usage attribution. Optional.</summary>
    public string? Project { get; init; }

    public string? WorkspaceId { get; init; }
    public string? CreationCorrelationId { get; init; }
    public string? ActorId { get; init; }
    public string? CardClass { get; init; }
    public string? CardMode { get; init; }

    /// <summary>Job slug for usage attribution. Optional.</summary>
    public string? JobId { get; init; }

    /// <summary>When false, the OneShot does not record this call into
    /// <see cref="AdHoc.AdHocUsageRecorder"/>. Used by call sites that
    /// own their own bookkeeping (e.g. ProjectRunner).</summary>
    public bool RecordUsage { get; init; } = true;

    /// <summary>Extra argv tokens appended after the standard print and model
    /// args. Networked host Claude allows only a budget; local calls retain
    /// the caller's extra arguments. Tokens are
    /// passed through ProcessStartInfo.ArgumentList so no manual quoting
    /// is required.</summary>
    public IReadOnlyList<string>? ExtraArgs { get; init; }

    /// <summary>
    /// Multimodal fast path. When non-empty, the one-shot driver switches
    /// to <c>--input-format stream-json</c> and writes a single user
    /// message envelope to stdin containing <see cref="Prompt"/> as a text
    /// content block followed by one image content block per entry. The
    /// model sees the images in the same turn as the text - no Read tool
    /// call required. Claude uses stream JSON; Codex materializes bounded
    /// temporary files and supplies repeated <c>--image</c> arguments.
    /// </summary>
    public IReadOnlyList<CliOneShotImage>? InlineImages { get; init; }

    /// <summary>
    /// Absolute path to the task's job folder. When set together with
    /// <see cref="StepId"/>, the central dispatch decorator
    /// (<see cref="PromptLoggingCliOneShot"/>) records the final
    /// <see cref="Prompt"/> raw into <c>.metadata/prompts.jsonl</c> in this
    /// folder before the call runs - the "Rohdaten" capture for step-call
    /// prompts that otherwise land in no raw file at the task. Leave null for
    /// the main run and follow-ups (already logged in the task's
    /// <c>prompt.md</c> / chat) so the prompt is not double-booked.
    /// </summary>
    public string? JobFolderPath { get; init; }

    /// <summary>
    /// Pipeline step id this call belongs to, e.g.
    /// <c>aspect-requirement-fit</c> or <c>post-code-review-grade</c>. Keys
    /// the recorded prompt to the matching step so the UI can show it next to
    /// the step / timeline entry. Required (with <see cref="JobFolderPath"/>)
    /// for prompt logging to fire.
    /// </summary>
    public string? StepId { get; init; }

    internal bool RequiresHeavyProcess => StepId is not null
        || Source?.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase) == true
        || Source is "code-review-step" or "review-decision" or "drift-analysis"
        || SelectionConsumer is { } consumer && SelectionConsumers.IsReview(consumer);

    /// <summary>
    /// Runtime prompt template the final prompt was rendered from, e.g.
    /// <c>review-aspect-requirement-fit.md</c>. Recorded as provenance
    /// alongside the prompt. Null when the prompt is built inline.
    /// </summary>
    public string? TemplateRef { get; init; }

    /// <summary>
    /// Task-server project storage path used for project-scoped quota decision
    /// feed entries. This is deliberately separate from
    /// <see cref="WorkingDirectory"/>, which normally points at source code and
    /// must never receive task-server observability files.
    /// </summary>
    public string? WatchPath { get; init; }

    /// <summary>
    /// Called with every complete stdout line while the CLI runs, before the
    /// process exits. Streamed chat turns use it to publish step events; the
    /// result still parses the whole output. Implementations that cannot
    /// stream ignore it. The callback must not block or throw.
    /// </summary>
    public Action<string>? OutputLineObserver { get; init; }

    /// <summary>
    /// AGT-5165: the absolute scratch folder of a chat turn that may write artifacts. Claude and
    /// Codex then may write only there (<see cref="AgentStudio.TaskServer.Contracts.ChatArtifactSandbox"/>);
    /// a Codex call must use it as <see cref="WorkingDirectory"/>. Null keeps the usual posture.
    /// </summary>
    public string? ArtifactScratch { get; init; }

    /// <summary>
    /// AGT-5519: set for a lookup, which reads and never writes. It stays on the request when quota
    /// admission changes the CLI. Null keeps the usual posture.
    /// </summary>
    public CliLookupPosture? Lookup { get; init; }
}

/// <summary>
/// One image attached to a one-shot CLI call. <see cref="Base64"/> is the
/// raw image bytes encoded without any data-URL prefix; <see cref="MediaType"/>
/// is the MIME type the Claude SDK expects in the
/// <c>{"type":"image","source":{...}}</c> block (e.g. <c>image/png</c>,
/// <c>image/jpeg</c>, <c>image/gif</c>, <c>image/webp</c>).
/// </summary>
public sealed record CliOneShotImage(string Base64, string MediaType);

/// <summary>Full result envelope. All fields are populated even on
/// failure so call sites can log a consistent shape.</summary>
public sealed record CliOneShotResult(
    bool Ok,
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration,
    string ParsedText,
    OrchestratorTokenUsage? Usage,
    ParsedTurnUsage? RichUsage,
    AgentMessageLatency Latency,
    string? Error)
{
    /// <summary>The quota decision used immediately before this call.</summary>
    public QuotaAdmissionPlan? QuotaAdmission { get; init; }

    /// <summary>The route actually dispatched after quota admission.</summary>
    public string? EffectiveCliType { get; init; }
    public string? EffectiveModel { get; init; }
    public string? EffectiveThinkingLevel { get; init; }

    /// <summary>
    /// How the call ended, one of <see cref="ProviderCallCauses"/>, when the transport knows it.
    /// Null leaves the decision to the output of the call.
    /// </summary>
    public string? Cause { get; init; }

    /// <summary>True when admission intentionally did not launch a provider.</summary>
    public bool QuotaDeferred { get; init; }

    /// <summary>True when the transport cannot place the job on a compatible host.</summary>
    public bool HostWaiting { get; init; }

    /// <summary>Convenience: zero-token empty failure used when a child
    /// could not be started at all.</summary>
    public static CliOneShotResult SpawnFailure(string error, DateTime requestedAt, DateTime completedAt) => new(
        Ok: false,
        ExitCode: -1,
        Stdout: string.Empty,
        Stderr: string.Empty,
        Duration: completedAt - requestedAt,
        ParsedText: string.Empty,
        Usage: null,
        RichUsage: null,
        Latency: new AgentMessageLatency(
            RequestedAt: requestedAt,
            CompletedAt: completedAt,
            TotalMs: (long)(completedAt - requestedAt).TotalMilliseconds),
        Error: error);
}

/// <summary>Dispatcher that picks the right one-shot implementation by
/// CLI type. Singleton; the underlying implementations are stateless.</summary>
public sealed class CliOneShotRegistry
{
    private readonly Dictionary<string, ICliOneShot> _byCli;
    private readonly Dictionary<string, ICliOneShot> _quotaAware = new(StringComparer.OrdinalIgnoreCase);
    private readonly IModelSelectionService? _selection;
    private readonly QuotaAdmissionRecorder? _quotaRecorder;
    private readonly OneShotHostAvailability? _hosts;
    private readonly object _dispatcherLock = new();

    public CliOneShotRegistry(
        IEnumerable<ICliOneShot> implementations,
        QuotaAdmissionService? quotaAdmission = null,
        QuotaAdmissionRecorder? quotaRecorder = null,
        IModelSelectionService? modelSelection = null,
        OneShotHostAvailability? hosts = null)
    {
        _byCli = implementations.ToDictionary(i => i.CliType, StringComparer.OrdinalIgnoreCase);
        _selection = modelSelection ?? quotaAdmission?.Selection;
        _hosts = hosts;
        _quotaRecorder = quotaRecorder;
    }

    /// <summary>Returns the implementation for the given CLI type, or null
    /// when no implementation is registered. Caller decides whether to
    /// throw or fall back.</summary>
    public ICliOneShot? Get(string? cliType)
    {
        if (string.IsNullOrWhiteSpace(cliType)) return null;
        if (!_byCli.ContainsKey(cliType)) return null;
        if (_selection is null) return _byCli[cliType];
        lock (_dispatcherLock)
        {
            if (!_quotaAware.TryGetValue(cliType, out var dispatcher))
            {
                dispatcher = new QuotaAwareOneShot(this, cliType);
                _quotaAware[cliType] = dispatcher;
            }
            return dispatcher;
        }
    }

    /// <summary>Convenience: get the implementation or throw a clear
    /// error. Use at call sites that cannot meaningfully recover from a
    /// missing implementation.</summary>
    public ICliOneShot Require(string cliType)
    {
        var impl = Get(cliType);
        if (impl == null) throw new InvalidOperationException($"No ICliOneShot registered for CLI '{cliType}'");
        return impl;
    }

    /// <summary>Check the same routes as dispatch without emitting a selection or reserving capacity.</summary>
    internal QuotaAdmissionPlan? PreviewAdmission(CliOneShotRequest request)
    {
        var source = request.StepId ?? request.Source ?? "one-shot";
        return _byCli.ContainsKey(request.CliType)
            ? _selection?.Select(DispatchSelectionCall(request, source) with { Preview = true }).Admission
            : null;
    }

    private ModelSelectionCall DispatchSelectionCall(CliOneShotRequest request, string source)
        => SelectionCallFor(request, source) with
        {
            OneShotHostAccepts = (cli, _) => _byCli.ContainsKey(cli),
            HostAcceptsFallback = (cli, _) => _byCli.ContainsKey(cli),
        };

    internal async Task<CliOneShotResult> DispatchAsync(
        CliOneShotRequest request,
        CancellationToken ct,
        Action<CliOneShotRequest>? beforeLaunch = null)
    {
        if (_selection is null)
        {
            beforeLaunch?.Invoke(request);
            return await _byCli[request.CliType].RunAsync(request, ct).ConfigureAwait(false);
        }

        var source = request.StepId ?? request.Source ?? "one-shot";
        var call = DispatchSelectionCall(request, source);
        if (_hosts is not null && !request.IsExplicitPin
            && OneShotEffortDial.IsOneShot(call.Request.Consumer)
            && await _hosts.ReadAsync(ct).ConfigureAwait(false) is { } accepts)
            call = call with { OneShotHostAccepts = (cli, model) => _byCli.ContainsKey(cli) && accepts(cli, model) };
        var plan = _selection.Select(call).Admission;
        var task = TaskFrom(request);
        if (task is not null)
            _quotaRecorder?.EmitAdmissionDecision(task, plan, source);
        else if (!string.IsNullOrWhiteSpace(request.WatchPath))
            _quotaRecorder?.EmitProjectAdmissionDecision(
                request.WatchPath, request.Project, plan, source, request.CliType, request.Model);
        else
            _quotaRecorder?.EmitUnscopedAdmissionDecision(plan, source, request.CliType, request.Model, request.Project);

        if (!plan.ShouldLaunch)
        {
            var now = DateTime.UtcNow;
            return CliOneShotResult.SpawnFailure($"[quota-deferred] {plan.Reason}", now, now) with
            {
                QuotaAdmission = plan,
                EffectiveCliType = plan.CliType,
                EffectiveModel = plan.Model,
                EffectiveThinkingLevel = plan.ThinkingLevel,
                QuotaDeferred = true,
            };
        }

        if (!_byCli.TryGetValue(plan.CliType, out var implementation))
        {
            var now = DateTime.UtcNow;
            return CliOneShotResult.SpawnFailure(
                $"Quota admission selected CLI '{plan.CliType}', but no one-shot implementation is registered.",
                now,
                now) with
            {
                QuotaAdmission = plan,
                EffectiveCliType = plan.CliType,
                EffectiveModel = plan.Model,
                EffectiveThinkingLevel = plan.ThinkingLevel,
            };
        }

        var effective = request with
        {
            CliType = plan.CliType,
            Model = plan.Model ?? request.Model,
            ThinkingLevel = plan.ThinkingLevel,
            ClaudeMaxOutputTokens = plan.CliType == CliTypes.Claude ? request.ClaudeMaxOutputTokens : null,
            // Provider-native session ids cannot cross CLI families.
            ExtraArgs = string.Equals(plan.CliType, request.CliType, StringComparison.OrdinalIgnoreCase)
                ? request.ExtraArgs
                : null,
        };

        beforeLaunch?.Invoke(effective);
        var transientTaskMarker = false;
        if (task is not null)
        {
            if (plan.IsFallback)
            {
                QuotaFallbackMarker.Write(task.FolderPath, new QuotaFallbackRecord
                {
                    CliType = effective.CliType,
                    Model = effective.Model,
                    ThinkingLevel = effective.ThinkingLevel,
                    Reason = plan.Reason,
                    ModelFallback = plan.ModelFallback,
                });
                transientTaskMarker = true;
                _quotaRecorder?.EmitFallbackActivated(
                    task,
                    request.CliType,
                    request.Model,
                    new CliRouteDecision(
                        effective.CliType,
                        effective.Model,
                        effective.ThinkingLevel,
                        true,
                        plan.Reason,
                        CapEvaluation.NotBlocked),
                    source,
                    plan.ModelFallback);
            }
            else
            {
                QuotaFallbackMarker.Clear(task.FolderPath);
            }
        }

        // Dispatch directly to the concrete target. Re-entering Get/Require
        // here would plan a second time and could create a fallback cycle.
        try
        {
            var result = await implementation.RunAsync(effective, ct).ConfigureAwait(false);
            if (!result.QuotaDeferred && !result.HostWaiting)
                _selection.RecordExecution(plan.SelectionEventId, HealthProvider(effective),
                    result.Cause ?? ProviderOutagePolicy.ForCall(result.Ok, result.ParsedText, effective.CliType, result.ExitCode,
                        result.Stdout, string.IsNullOrWhiteSpace(result.Stderr) ? result.Error : result.Stderr));
            return result with
            {
                QuotaAdmission = plan,
                EffectiveCliType = effective.CliType,
                EffectiveModel = effective.Model,
                EffectiveThinkingLevel = effective.ThinkingLevel,
            };
        }
        finally
        {
            // A local one-shot marker is only live while the invocation is in
            // flight. Its durable timeline/feed evidence remains, but leaving
            // the sidecar behind would make a later primary coding run look as
            // if it were still using this completed fallback.
            if (task is not null && transientTaskMarker)
                QuotaFallbackMarker.Clear(task.FolderPath);
        }
    }

    /// <summary>
    /// The provider whose health this result describes. Short card versions and short briefs are optional
    /// background text: they reach the ledger, but never open or lift the provider circuit.
    /// </summary>
    private static string? HealthProvider(CliOneShotRequest request)
        => request.TemplateRef is RuntimePromptService.CardShortVersion or RuntimePromptService.CardShortBrief ? null : request.CliType;

    /// <summary>
    /// The selection question of one one-shot. Review aspects and the grade
    /// accept only a fallback of the same capability class (D4).
    /// </summary>
    internal static ModelSelectionCall SelectionCallFor(CliOneShotRequest request, string source)
    {
        var pipelineType = request.PipelineType;
        if (pipelineType is null && !string.IsNullOrWhiteSpace(request.JobFolderPath))
        {
            var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            TaskJsonFile.TryReadStringField(request.JobFolderPath, "mode", logger, out var mode);
            TaskJsonFile.TryReadStringField(request.JobFolderPath, "taskType", logger, out var taskType);
            pipelineType = PipelineTypes.Resolve(taskType, mode);
        }
        var consumer = request.SelectionConsumer ?? (source.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
            ? SelectionConsumers.ReviewAspect
            : source.Contains("review-grade", StringComparison.OrdinalIgnoreCase)
                || source.Contains("code-review", StringComparison.OrdinalIgnoreCase)
                ? SelectionConsumers.ReviewGrade
                : SelectionConsumers.OneShot(source));
        return new ModelSelectionCall(
            new SelectionRequest
            {
                Consumer = consumer,
                PipelineType = pipelineType,
                Project = request.Project,
                StepId = request.StepId,
                TaskKey = request.JobId,
                IsExplicitPin = request.IsExplicitPin,
                Pins = new SelectionPins(request.CliType, request.Model, request.ThinkingLevel),
                Required = new SelectionRequirements(SameClassOnly: SelectionConsumers.IsReview(consumer)),
            },
            source, RecordEveryCall: true);
    }

    /// <summary>Admit a CLI whose aspect adapter does not use the one-shot protocol.</summary>
    public ModelSelectionDecision? SelectDirect(CliOneShotRequest request)
    {
        if (_selection is null) return null;
        var source = request.StepId ?? request.Source ?? "one-shot";
        return _selection.Select(SelectionCallFor(request, source) with
        {
            HostAcceptsFallback = (cli, _) => _byCli.ContainsKey(cli)
                || string.Equals(cli, request.CliType, StringComparison.OrdinalIgnoreCase),
        });
    }

    /// <summary>Dispatch a route already admitted by <see cref="SelectDirect"/>.</summary>
    public Task<CliOneShotResult> RunSelectedAsync(CliOneShotRequest request, CancellationToken ct)
        => _byCli.TryGetValue(request.CliType, out var implementation)
            ? implementation.RunAsync(request, ct)
            : throw new InvalidOperationException($"No one-shot implementation is registered for '{request.CliType}'.");

    private static TaskInfo? TaskFrom(CliOneShotRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.JobFolderPath)) return null;
        var lane = Directory.GetParent(request.JobFolderPath);
        var watch = lane?.Parent?.FullName;
        if (string.IsNullOrWhiteSpace(watch)) return null;
        return new TaskInfo
        {
            Id = string.IsNullOrWhiteSpace(request.JobId)
                ? Path.GetFileName(request.JobFolderPath)
                : request.JobId,
            ProjectName = request.Project ?? Path.GetFileName(watch),
            FolderPath = request.JobFolderPath,
            WatchPath = watch,
        };
    }

    private sealed class QuotaAwareOneShot(CliOneShotRegistry owner, string cliType) : ICliOneShot
    {
        public string CliType { get; } = cliType;

        public Task<CliOneShotResult> RunAsync(
            CliOneShotRequest request,
            CancellationToken ct = default)
            => owner.DispatchAsync(request, ct);
    }
}

/// <summary>
/// Stable Claude-shaped envelope for legacy pipeline parsers, independent of
/// which provider the quota-aware dispatcher actually selected.
/// </summary>
public static class CliOneShotCompatibility
{
    public static string ToClaudeResultEnvelope(CliOneShotResult result, string? configuredModel)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "result",
            result = result.ParsedText,
            usage = result.Usage is null ? null : new
            {
                input_tokens = result.Usage.InputTokens,
                output_tokens = result.Usage.OutputTokens,
                cache_read_input_tokens = result.Usage.CacheReadTokens,
                cache_creation_input_tokens = result.Usage.CacheCreationTokens,
            },
            model = result.EffectiveModel ?? result.Usage?.Model ?? configuredModel,
            cliType = result.EffectiveCliType ?? result.Usage?.CliType,
            thinkingLevel = result.EffectiveThinkingLevel ?? result.Usage?.ThinkingLevel,
            quotaDeferred = result.QuotaDeferred,
            hostWaiting = result.Error?.StartsWith("waiting for a host with ", StringComparison.Ordinal) == true,
            error = result.Error,
        });
}
