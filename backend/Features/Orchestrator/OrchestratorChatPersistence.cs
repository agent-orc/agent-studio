using System.Net.Http.Json;
using System.Security.Cryptography;
using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Orchestrator;

public interface IOrchestratorChatPersistence
{
    bool IsCentralTaskServerStore { get; }

    Task<IReadOnlyList<OrchestratorChatTurn>> ReadAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        int limit,
        CancellationToken ct);

    Task AppendAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        OrchestratorChatTurn turn,
        CancellationToken ct);

    Task<IReadOnlyList<OrchestratorContextDto>> ListContextsAsync(
        bool includeHidden,
        CancellationToken ct);

    /// <summary>
    /// Sets or clears the operator archive marker on one context, addressed
    /// by its canonical key. Returns the updated context, or <c>null</c> when
    /// no such context exists. Archiving never deletes turns; a new turn
    /// clears the marker.
    /// </summary>
    Task<OrchestratorContextDto?> SetArchivedAsync(
        string contextKey,
        bool archived,
        CancellationToken ct);
}

/// <summary>
/// In-process context store for the monolith profile. The local host derives
/// project ownership from its registry-backed watch paths and uses the
/// existing context-keyed transcript files directly, so no self-HTTP URL is
/// required. Configuring a standalone Task Server selects the remote store
/// instead.
/// </summary>
public sealed class LocalOrchestratorChatPersistence(
    OrchestratorChat chat,
    TaskScannerService scanner)
    : IOrchestratorChatPersistence
{
    private const int ContextSummaryMaxLength = 180;

    private readonly OrchestratorContextArchiveMarkers _archive = new();

    public bool IsCentralTaskServerStore => false;

    public Task<IReadOnlyList<OrchestratorChatTurn>> ReadAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!chat.EnsureContext(watchPath, context))
            throw new InvalidOperationException(
                $"The local context store could not materialize a context for project '{projectName}'.");
        return Task.FromResult<IReadOnlyList<OrchestratorChatTurn>>(
            chat.Read(watchPath, context)
                .TakeLast(Math.Clamp(limit, 1, 1000))
                .ToArray());
    }

    public Task AppendAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        OrchestratorChatTurn turn,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!chat.Append(watchPath, turn, context))
            throw new InvalidOperationException(
                $"The local context store could not append a turn for project '{projectName}'.");
        // A new turn unarchives the context, mirroring the Task Server store.
        if (context?.IsGlobal != true)
            _archive.Clear(watchPath, StoredContextKey(projectName, context));
        return Task.CompletedTask;
    }

    public async Task<OrchestratorContextDto?> SetArchivedAsync(
        string contextKey,
        bool archived,
        CancellationToken ct)
    {
        if (!OrchestratorContextKey.TryParse(contextKey, out var parsed) || parsed.IsGlobal)
            throw new ArgumentException("Invalid orchestrator context key.");
        var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
            string.Equals(entry.Name, parsed.ProjectId, StringComparison.Ordinal));
        if (project is null) return null;
        var existing = (await ListContextsAsync(includeHidden: true, ct).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.ContextKey, parsed.Value, StringComparison.Ordinal));
        if (existing is null) return null;
        var archivedAt = _archive.Set(project.Path, parsed.Value, archived, DateTime.UtcNow);
        return existing with { ArchivedAt = archivedAt };
    }

    private static string StoredContextKey(string projectName, OrchestratorContextKey? context)
        => context?.Kind is OrchestratorContextKey.TaskKind or OrchestratorContextKey.WorkbenchKind
            ? context.Value
            : $"project:{projectName}";

    public Task<IReadOnlyList<OrchestratorContextDto>> ListContextsAsync(
        bool includeHidden,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tasks = scanner.ScanAllJobsWithArchive();
        var result = new List<OrchestratorContextDto>();
        foreach (var project in scanner.GetWatchPaths())
        {
            ct.ThrowIfCancellationRequested();
            if (!OrchestratorContextKey.TryParse($"project:{project.Name}", out var projectContext))
                continue;
            var archiveMarkers = _archive.Read(project.Path);

            var projectTurns = chat.Read(project.Path, projectContext);
            result.Add(BuildContext(
                projectContext,
                project.Name,
                task: null,
                projectTurns,
                OrchestratorChat.ResolveContextPath(project.Path, projectContext),
                project.Path,
                archiveMarkers));

            var contextDirectory = Path.Combine(
                project.Path,
                ".orchestrator",
                "context-chats");
            if (!Directory.Exists(contextDirectory)) continue;

            foreach (var path in Directory.EnumerateFiles(
                         contextDirectory,
                         "*.jsonl",
                         SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                var encoded = Path.GetFileNameWithoutExtension(path);
                if (!OrchestratorContextKey.TryDecode(encoded, out var isolatedContext)
                    || isolatedContext.Kind is not (OrchestratorContextKey.TaskKind or OrchestratorContextKey.WorkbenchKind)
                    || !string.Equals(
                        isolatedContext.ProjectId,
                        project.Name,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                // A Dossier (workbench) context has no task-lifecycle row to
                // key visibility off - it is never hidden, mirroring the
                // Task Server's OrchestratorContextVisibilityPolicy.
                AgentStudio.Shared.TaskInfo? task = null;
                if (isolatedContext.Kind == OrchestratorContextKey.TaskKind)
                {
                    task = tasks.FirstOrDefault(candidate =>
                        string.Equals(candidate.ProjectName, project.Name, StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(candidate.Key, isolatedContext.TaskKey, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(candidate.TaskKey, isolatedContext.TaskKey, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(candidate.Id, isolatedContext.TaskKey, StringComparison.OrdinalIgnoreCase)));
                    var hidden = OrchestratorContextVisibilityPolicy.IsHidden(
                        OrchestratorContextKinds.Task,
                        task?.State);
                    if (hidden && !includeHidden) continue;
                }

                result.Add(BuildContext(
                    isolatedContext,
                    project.Name,
                    task,
                    chat.Read(project.Path, isolatedContext),
                    path,
                    project.Path,
                    archiveMarkers));
            }
        }

        return Task.FromResult<IReadOnlyList<OrchestratorContextDto>>(result);
    }

    private static OrchestratorContextDto BuildContext(
        OrchestratorContextKey context,
        string projectName,
        AgentStudio.Shared.TaskInfo? task,
        IReadOnlyList<OrchestratorChatTurn> turns,
        string transcriptPath,
        string projectPath,
        IReadOnlyDictionary<string, DateTime> archiveMarkers)
    {
        var fallbackTimestamp = File.Exists(transcriptPath)
            ? File.GetCreationTimeUtc(transcriptPath)
            : Directory.Exists(projectPath)
                ? Directory.GetCreationTimeUtc(projectPath)
                : DateTime.UnixEpoch;
        var createdAt = turns.Count == 0 ? fallbackTimestamp : turns.Min(turn => turn.Ts);
        var updatedAt = turns.Count == 0 ? fallbackTimestamp : turns.Max(turn => turn.Ts);
        var hiddenAt = OrchestratorContextVisibilityPolicy.IsHidden(context.Kind, task?.State)
            ? updatedAt
            : (DateTime?)null;
        var fallbackSummary = task?.Title
                              ?? context.TaskKey
                              ?? (context.Kind == OrchestratorContextKey.WorkbenchKind
                                  ? $"Dossier chat for {context.WorkbenchKey}"
                                  : $"Project chat for {projectName}");
        var summary = BuildSummary(
            turns.LastOrDefault(turn => turn.Role == OrchestratorChatRoles.User)?.Text,
            fallbackSummary);
        var latestModel = turns.LastOrDefault(turn =>
            !string.IsNullOrWhiteSpace(turn.Model)
            || !string.IsNullOrWhiteSpace(turn.TokenUsage?.Model));

        return new OrchestratorContextDto(
            context.Value,
            context.Kind,
            projectName,
            projectName,
            task?.Id,
            context.TaskKey,
            summary,
            createdAt,
            updatedAt,
            hiddenAt,
            turns.Count,
            latestModel?.Model ?? latestModel?.TokenUsage?.Model,
            turns.Sum(turn => (long)(turn.TokenUsage?.InputTokens ?? 0)),
            turns.Sum(turn => (long)(turn.TokenUsage?.OutputTokens ?? 0)),
            turns.Sum(turn => (long)(turn.TokenUsage?.CacheReadTokens ?? 0)),
            turns.Sum(turn => (long)(turn.TokenUsage?.CacheCreationTokens ?? 0)),
            context.WorkbenchKey,
            archiveMarkers.TryGetValue(context.Value, out var archivedAt) ? archivedAt : null);
    }

    private static string BuildSummary(string? body, string fallback)
    {
        var compact = string.Join(
            ' ',
            (body ?? string.Empty).Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(compact)) return fallback;
        return compact.Length <= ContextSummaryMaxLength
            ? compact
            : compact[..(ContextSummaryMaxLength - 3)].TrimEnd() + "...";
    }
}

/// <summary>
/// Remote-ready persistence boundary for Orchestrator Chat. All transcript,
/// summary, lifecycle, and receipt state is owned by the configured Task
/// Server; the Studio host only resolves execution evidence and invokes the
/// coding CLI.
/// </summary>
public sealed class TaskServerOrchestratorChatPersistence(
    IHttpClientFactory clients,
    OrchestratorContextHubBroadcaster? contextBroadcaster = null)
    : IOrchestratorChatPersistence
{
    public bool IsCentralTaskServerStore => true;

    public async Task<IReadOnlyList<OrchestratorChatTurn>> ReadAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        int limit,
        CancellationToken ct)
    {
        using var response = await Client().GetAsync(
            ContextPath(projectName, context) + $"/turns?limit={Math.Clamp(limit, 1, 1000)}",
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var transcript = await response.Content.ReadFromJsonAsync<OrchestratorContextTranscriptResponse>(
            cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task Server returned an empty context transcript response.");
        if (contextBroadcaster is not null)
        {
            await contextBroadcaster.ContextChangedAsync(
                transcript.Context.ProjectName,
                transcript.Context.ContextKey,
                transcript.Context.UpdatedAt,
                ct).ConfigureAwait(false);
        }
        return transcript.Turns.Select(FromDto).ToArray();
    }

    public async Task AppendAsync(
        string projectName,
        string watchPath,
        OrchestratorContextKey? context,
        OrchestratorChatTurn turn,
        CancellationToken ct)
    {
        using var response = await Client().PostAsJsonAsync(
            ContextPath(projectName, context) + "/turns",
            new AppendOrchestratorContextTurnRequest(ToDto(turn)),
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        if (contextBroadcaster is not null)
        {
            var contextKey = context?.Kind is OrchestratorContextKey.TaskKind or OrchestratorContextKey.WorkbenchKind
                ? context.Value
                : $"project:{projectName}";
            await contextBroadcaster.ContextChangedAsync(
                projectName,
                contextKey,
                turn.Ts,
                ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<OrchestratorContextDto>> ListContextsAsync(
        bool includeHidden,
        CancellationToken ct)
    {
        using var response = await Client().GetAsync(
            $"/api/v1/orchestrator-contexts?includeHidden={includeHidden.ToString().ToLowerInvariant()}",
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<OrchestratorContextListResponse>(
            cancellationToken: ct).ConfigureAwait(false);
        return result?.Contexts ?? [];
    }

    public async Task<OrchestratorContextDto?> SetArchivedAsync(
        string contextKey,
        bool archived,
        CancellationToken ct)
    {
        using var response = await Client().PostAsJsonAsync(
            "/api/v1/orchestrator-contexts/archive-state",
            new SetOrchestratorContextArchivedRequest(contextKey, archived),
            ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
            throw new ArgumentException(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var context = await response.Content.ReadFromJsonAsync<OrchestratorContextDto>(
            cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task Server returned an empty archive-state response.");
        if (contextBroadcaster is not null)
        {
            await contextBroadcaster.ContextChangedAsync(
                context.ProjectName,
                context.ContextKey,
                context.UpdatedAt,
                ct).ConfigureAwait(false);
        }
        return context;
    }

    public async Task<ImportLegacyOrchestratorChatResponse> ImportLegacyAsync(
        string projectName,
        string sourceSha256,
        IReadOnlyList<OrchestratorChatTurn> turns,
        CancellationToken ct)
    {
        using var response = await Client().PostAsJsonAsync(
            $"/api/v1/orchestrator-contexts/projects/{Uri.EscapeDataString(projectName)}/legacy-import",
            new ImportLegacyOrchestratorChatRequest(
                sourceSha256,
                turns.Select(turn => ToDto(turn) with { Receipt = null }).ToArray()),
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ImportLegacyOrchestratorChatResponse>(
            cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task Server returned an empty legacy import response.");
    }

    private HttpClient Client() => clients.CreateClient(TaskServerPlaneProxy.ClientName);

    private static string ContextPath(string projectName, OrchestratorContextKey? context)
    {
        var project = Uri.EscapeDataString(projectName);
        if (context?.Kind == OrchestratorContextKey.WorkbenchKind && !string.IsNullOrWhiteSpace(context.WorkbenchKey))
            return $"/api/v1/orchestrator-contexts/projects/{project}/workbenches/{Uri.EscapeDataString(context.WorkbenchKey)}";
        var taskKey = context?.Kind == OrchestratorContextKey.TaskKind ? context.TaskKey : null;
        return string.IsNullOrWhiteSpace(taskKey)
            ? $"/api/v1/orchestrator-contexts/projects/{project}"
            : $"/api/v1/orchestrator-contexts/projects/{project}/tasks/{Uri.EscapeDataString(taskKey)}";
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new InvalidOperationException(
            $"Task Server context store returned {(int)response.StatusCode}: {detail}");
    }

    private static OrchestratorContextTurnDto ToDto(OrchestratorChatTurn turn)
    {
        var usage = turn.TokenUsage is null
            ? null
            : new OrchestratorContextTokenUsageDto(
                turn.TokenUsage.Model,
                turn.TokenUsage.InputTokens,
                turn.TokenUsage.OutputTokens,
                turn.TokenUsage.CacheReadTokens,
                turn.TokenUsage.CacheCreationTokens);
        OrchestratorContextReceiptDto? receipt = null;
        if (turn.ContextReceipt is
            {
                ReceiptId: not null,
                UserTurnId: not null,
                Budget: not null,
                Sources: not null,
            } sourceReceipt)
        {
            receipt = new OrchestratorContextReceiptDto(
                sourceReceipt.ReceiptId,
                sourceReceipt.UserTurnId,
                sourceReceipt.ContextKey,
                sourceReceipt.CapturedAt,
                new OrchestratorContextBudgetReceiptDto(
                    sourceReceipt.Budget.AutomaticSoftCapTokens,
                    sourceReceipt.Budget.AutomaticHardCapTokens,
                    sourceReceipt.Budget.TotalHardCapTokens,
                    sourceReceipt.Budget.EstimatedIncludedTokens),
                sourceReceipt.Sources.Select(source => new OrchestratorContextSourceReceiptDto(
                    source.SourceId,
                    source.Kind,
                    source.Revision,
                    source.Sha256,
                    source.Freshness,
                    source.IncludedCharacters,
                    source.EstimatedTokens,
                    source.Status,
                    source.Reason)).ToArray());
        }
        return new OrchestratorContextTurnDto(
            turn.Id,
            turn.Ts,
            turn.Role,
            turn.Text,
            turn.Model,
            usage,
            turn.ErrorMessage,
            turn.ErrorDetail,
            turn.Attachments?.Select(item =>
                new OrchestratorContextAttachmentDto(item.Alt, item.RelativePath)).ToArray(),
            receipt,
            turn.Metadata is { } metadata
                ? new OrchestratorChatMetadataDto(
                    metadata.Model, metadata.Effort, metadata.ProviderThreadId, metadata.Host,
                    metadata.QueuedAt, metadata.StartedAt, metadata.FinishedAt,
                    metadata.InputTokens, metadata.CachedInputTokens, metadata.OutputTokens,
                    metadata.ReasoningTokens, metadata.Cost, metadata.Currency,
                    metadata.PriceCatalogueVersion)
                {
                    Status = metadata.Status,
                    FirstEventAt = metadata.FirstEventAt,
                    FirstTextAt = metadata.FirstTextAt,
                }
                : null)
        {
            MemberInstanceId = turn.MemberInstanceId,
            MemberHandle = turn.MemberHandle,
            MemberName = turn.MemberName,
            MemberRole = turn.MemberRole,
            RecipientReason = turn.RecipientReason,
            RunId = turn.RunId,
            Handover = turn.Handover,
            Decisions = turn.Decisions?.Select(item => new OrchestratorChatDecisionDto(
                item.Id, item.Mode, item.LeadHandle, item.Question)).ToArray(),
            Noted = turn.Noted is { } noted ? new(noted.WorkspaceId, noted.InstanceId, noted.NoteIds) : null,
            Question = turn.Question is { } question
                ? new OrchestratorChatQuestionDto(question.Id, question.Question,
                    question.Options.Select(option => new OrchestratorChatQuestionOptionDto(
                        option.Id, option.Label, option.Detail, option.Recommended)).ToArray(),
                    question.AllowOther)
                : null,
            Answer = turn.Answer is { } answer
                ? new OrchestratorChatQuestionAnswerDto(answer.QuestionId, answer.OptionId, answer.Text)
                : null,
            ArtifactTurn = turn.ArtifactTurn,
            Artifacts = turn.Artifacts?.Select(item => new OrchestratorChatArtifactDto(
                item.Name, item.Version, item.Kind, item.Rejection)).ToArray(),
            Verdict = turn.Verdict is { } verdict ? new(verdict.Position, verdict.Stance, verdict.OptionId) : null,
            Mark = turn.Mark is { } mark
                ? new(mark.Mark, [.. mark.Sources.Select(source => new OrchestratorChatMarkSourceDto(source.Kind, source.Ref))]) : null,
            Opinion = turn.Opinion is { } opinion
                ? new(opinion.Role, opinion.QuestionTurnId, opinion.DecisionId, opinion.Turns) : null,
            SendContext = turn.SendContext?.Serialize(),
        };
    }

    private static OrchestratorChatTurn FromDto(OrchestratorContextTurnDto turn)
    {
        var usage = turn.TokenUsage is null
            ? null
            : new OrchestratorTokenUsage
            {
                Model = turn.TokenUsage.Model,
                InputTokens = checked((int)turn.TokenUsage.InputTokens),
                OutputTokens = checked((int)turn.TokenUsage.OutputTokens),
                CacheReadTokens = checked((int)turn.TokenUsage.CacheReadTokens),
                CacheCreationTokens = checked((int)turn.TokenUsage.CacheCreationTokens),
            };
        OrchestratorContextReceipt? receipt = null;
        if (turn.Receipt is not null)
        {
            receipt = new OrchestratorContextReceipt(
                turn.Receipt.ContextKey.StartsWith("task:", StringComparison.Ordinal) ? "task"
                    : turn.Receipt.ContextKey.StartsWith("workbench:", StringComparison.Ordinal) ? "workbench"
                    : "project",
                turn.Receipt.ContextKey,
                TaskKeyFromContext(turn.Receipt.ContextKey),
                turn.Receipt.Sources.Select(source => source.SourceId).ToArray(),
                turn.Receipt.CapturedAt,
                turn.Receipt.ReceiptId,
                turn.Receipt.UserTurnId,
                new OrchestratorContextBudgetReceipt(
                    turn.Receipt.Budget.AutomaticSoftCapTokens,
                    turn.Receipt.Budget.AutomaticHardCapTokens,
                    turn.Receipt.Budget.TotalHardCapTokens,
                    turn.Receipt.Budget.EstimatedIncludedTokens),
                turn.Receipt.Sources.Select(source => new OrchestratorContextSourceReceipt(
                    source.SourceId,
                    source.Kind,
                    source.Revision,
                    source.Sha256,
                    source.Freshness,
                    source.IncludedCharacters,
                    source.EstimatedTokens,
                    source.Status,
                    source.Reason)).ToArray());
        }
        return new OrchestratorChatTurn
        {
            Id = turn.TurnId,
            Ts = turn.CreatedAt,
            Role = turn.Role,
            Text = turn.Body,
            Model = turn.Model,
            MemberInstanceId = turn.MemberInstanceId,
            MemberHandle = turn.MemberHandle,
            MemberName = turn.MemberName,
            MemberRole = turn.MemberRole,
            RecipientReason = turn.RecipientReason,
            RunId = turn.RunId,
            Handover = turn.Handover,
            Decisions = turn.Decisions?.Select(item => new ChatDecisionResponse(
                item.Id, item.Mode, item.LeadHandle, item.Question)).ToArray(),
            Noted = turn.Noted is { } noted ? new(noted.WorkspaceId, noted.InstanceId, noted.NoteIds) : null,
            Question = turn.Question is { } question
                ? new ChatQuestion(question.Id, question.Question,
                    question.Options.Select(option => new ChatQuestionOption(
                        option.Id, option.Label, option.Detail, option.Recommended)).ToArray(),
                    question.AllowOther)
                : null,
            Answer = turn.Answer is { } answer
                ? new ChatQuestionAnswer(answer.QuestionId, answer.OptionId, answer.Text)
                : null,
            ArtifactTurn = turn.ArtifactTurn,
            Artifacts = turn.Artifacts?.Select(item => new StudioData.ChatArtifactOutcome(
                item.Name, item.Version, item.Kind, item.Rejection)).ToArray(),
            Verdict = turn.Verdict is { } verdict ? new(verdict.Position, verdict.Stance, verdict.OptionId) : null,
            Mark = turn.Mark is { } mark
                ? new(mark.Mark, [.. mark.Sources.Select(source => new MorningRound.RoundSource(source.Kind, source.Ref))]) : null,
            Opinion = turn.Opinion is { } opinion
                ? new(opinion.Role, opinion.QuestionTurnId, opinion.DecisionId, opinion.Turns) : null,
            SendContext = ChatSendContext.Parse(turn.SendContext),
            TokenUsage = usage,
            FirstEventAt = turn.Metadata?.FirstEventAt,
            FirstTextAt = turn.Metadata?.FirstTextAt,
            Metadata = turn.Metadata is { } metadata
                ? new ChatTurnMetadata
                {
                    Model = metadata.Model,
                    Effort = metadata.Effort,
                    ProviderThreadId = metadata.ProviderThreadId,
                    Host = metadata.Host,
                    QueuedAt = metadata.QueuedAt,
                    StartedAt = metadata.StartedAt,
                    FinishedAt = metadata.FinishedAt,
                    FirstEventAt = metadata.FirstEventAt,
                    FirstTextAt = metadata.FirstTextAt,
                    InputTokens = metadata.InputTokens,
                    CachedInputTokens = metadata.CachedInputTokens,
                    OutputTokens = metadata.OutputTokens,
                    ReasoningTokens = metadata.ReasoningTokens,
                    Cost = metadata.Cost,
                    Currency = metadata.Currency,
                    PriceCatalogueVersion = metadata.PriceCatalogueVersion,
                    Status = metadata.Status,
                    Capabilities = new ChatTurnMetadataCapabilities(
                        metadata.InputTokens.HasValue, metadata.Cost.HasValue,
                        metadata.ReasoningTokens.HasValue,
                        metadata.QueuedAt.HasValue && metadata.StartedAt.HasValue,
                        metadata.StartedAt.HasValue && metadata.FinishedAt.HasValue,
                        !string.IsNullOrWhiteSpace(metadata.ProviderThreadId)),
                }
                : null,
            ErrorMessage = turn.ErrorMessage,
            ErrorDetail = turn.ErrorDetail,
            Attachments = turn.Attachments?.Select(item => new OrchestratorChatAttachment
            {
                Alt = item.Alt,
                RelativePath = item.RelativePath,
            }).ToList(),
            ContextReceipt = receipt,
        };
    }

    private static string? TaskKeyFromContext(string contextKey)
    {
        var slash = contextKey.LastIndexOf('/');
        return slash < 0 || slash == contextKey.Length - 1 ? null : contextKey[(slash + 1)..];
    }
}

public sealed class OrchestratorChatLegacyMigrationHostedService(
    IOrchestratorChatPersistence persistence,
    TaskScannerService scanner,
    OrchestratorChat legacy,
    ILogger<OrchestratorChatLegacyMigrationHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (persistence is not TaskServerOrchestratorChatPersistence central)
            return;
        foreach (var project in scanner.GetWatchPaths())
        {
            var path = OrchestratorChat.ResolveContextPath(project.Path, context: null);
            if (!File.Exists(path)) continue;
            try
            {
                var digest = await HashFileAsync(path, stoppingToken).ConfigureAwait(false);
                var result = await central.ImportLegacyAsync(
                    project.Name,
                    digest,
                    legacy.Read(project.Path),
                    stoppingToken).ConfigureAwait(false);
                logger.LogInformation(
                    "orchestrator-context-legacy-migrated project={Project} imported={Imported} alreadyPresent={AlreadyPresent} rejected={Rejected} sourceSha256={SourceSha256}",
                    project.Name, result.Imported, result.AlreadyPresent, result.Rejected, digest);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "orchestrator-context-legacy-migration-failed project={Project} source={Source}",
                    project.Name,
                    path);
            }
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }
}
