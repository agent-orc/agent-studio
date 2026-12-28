using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>
/// Lookups (AGT-5519): one self-contained question to a team member's chat model, answered with a
/// checked result. The turn service streams it and the chat service dispatches it like any chat
/// turn; this service adds the queue of its own, the time limit, the check of the answer and the
/// stored record.
/// </summary>
public sealed class ChatLookupService
{
    /// <summary>Lookups of one project that run at the same time; later ones wait in arrival order.</summary>
    public const int MaxParallel = 3;

    /// <summary>Running time of one lookup. Waiting for a slot does not count.</summary>
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(120);

    internal const string NoCheckedResult = "No checked result";

    private readonly OrchestratorChatService chat;
    private readonly OrchestratorChatTurnService turns;
    private readonly ChatRecipientResolver recipients;
    private readonly ChatLookupEvidence evidence;
    private readonly ChatLookupStore store;
    private readonly ILogger<ChatLookupService> logger;
    private readonly TimeSpan limit;
    private readonly ConcurrentDictionary<string, OrchestratorChatTurnGate> queues = new(StringComparer.OrdinalIgnoreCase);

    internal ChatLookupService(OrchestratorChatService chat, OrchestratorChatTurnService turns, ChatRecipientResolver recipients,
        ChatLookupEvidence evidence, ChatLookupStore store, ILogger<ChatLookupService> logger, TimeSpan? limit = null) =>
        (this.chat, this.turns, this.recipients, this.evidence, this.store, this.logger, this.limit) =
            (chat, turns, recipients, evidence, store, logger, limit ?? DefaultLimit);

    private sealed record Ask(string Project, string WatchPath, OrchestratorContextKey Context, StartChatLookupRequest Request,
        ProjectRecord Record, TeamMemberActivationV1 Member, ChatRecipient Recipient, ChatModelRoute Route,
        string? ClientId, ChatSessionSender? Sender);

    /// <summary>Checks the body and the member, then starts the lookup in the background.</summary>
    internal ChatLookupStart Start(string project, string watchPath, OrchestratorContextKey context, JsonElement body,
        string? clientId, ChatSessionSender? sender)
    {
        var (request, invalid) = ChatLookupRequests.Read(body);
        if (request is null) return new(StatusCodes.Status400BadRequest, "chat-lookup-invalid", invalid);
        var instanceId = request.Recipient!.InstanceId!;
        if (recipients.ReadContext(project, watchPath, context) is not { } facts)
            return Refuse("chat-lookup-project-unavailable", "This project takes no lookups.");
        var selection = recipients.Resolve(request.Question!, facts, previousMemberId: null, new ChatRecipientChoice(instanceId));
        if (selection.Member is not { } member || selection.Response.Recipient is not { } recipient)
            return Refuse("chat-recipient-" + selection.Response.Reason, selection.Refusal ?? "The team member cannot answer.");
        if (chat.MemberRoute(facts, instanceId) is not { } route)
            return Refuse("chat-model-not-allowed", $"{recipient.Handle} has no allowed chat model.");
        if (route.CliType == CliTypes.Gemini)
            return Refuse("chat-lookup-model-unsupported",
                $"{recipient.Handle} runs on agy, which has no read-only lookup. Choose a Claude or Codex chat model for this member.");

        var ask = new Ask(project, watchPath, context, request, facts.Project, member, recipient, route, clientId, sender);
        return new(StatusCodes.Status202Accepted, Accepted: turns.Start(project, watchPath, Send(ask), clientId, context, sender,
            opinion: null, lookup: new ChatLookupTurn(watchPath, stream => RunAsync(stream, ask))));

        static ChatLookupStart Refuse(string code, string error) => new(StatusCodes.Status409Conflict, code, error);
    }

    private static SendOrchestratorChatRequest Send(Ask ask) => new(ask.Request.Question!, Attachments: null,
        ask.Request.Place is { } place ? new ChatNavigationContext(PageRef: place.PageRef, PageTitle: place.PageTitle) : null,
        Recipient: new(ask.Recipient.InstanceId));

    private async Task RunAsync(OrchestratorChatTurnStream stream, Ask ask)
    {
        var askedAt = DateTime.UtcNow;
        DateTime? startedAt = null;
        OrchestratorChatTurn? reply = null;
        (string State, ChatLookupResult? Result, string? Error) end;
        var timedOut = false;
        try
        {
            var entering = queues.GetOrAdd(ask.Project, _ => new OrchestratorChatTurnGate(MaxParallel))
                .EnterAsync(stream.TurnId, askedAt, stream.Token);
            var waits = !entering.IsCompleted;
            if (waits) stream.ReportStep("queue", "Waiting for a free lookup", OrchestratorChatTurnStatus.Running);
            using var slot = await entering.ConfigureAwait(false);
            if (waits) stream.ReportStep("queue", "Waiting for a free lookup", OrchestratorChatTurnStatus.Completed);
            startedAt = DateTime.UtcNow;
            using var clock = new CancellationTokenSource(limit);
            using var expiry = clock.Token.Register(() =>
            {
                if (stream.StopRequested) return;
                timedOut = true;
                stream.RequestStop();
            });
            stream.ReportStep("lookup", $"{ask.Recipient.Name} looks it up", OrchestratorChatTurnStatus.Running);
            stream.Lookup!.Brief = ChatLookupPrompt.Brief(ask.Request,
                evidence.Read(ask.Project, ask.WatchPath, ask.Request, ask.Record, ask.Member, startedAt.Value));
            reply = await chat.SendAsync(ask.Project, ask.WatchPath, Send(ask), ask.ClientId, ask.Context, stream,
                stream.Token, ask.Sender).ConfigureAwait(false);
            end = stream.StoppedReplyStored ? Stopped() : Check(reply);
        }
        catch (OperationCanceledException) when (stream.StopRequested)
        {
            end = Stopped();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "chat_lookup_failed project={Project} lookup={LookupId}", ask.Project, stream.TurnId);
            end = (ChatLookupStates.Failed, null,
                exception is OrchestratorContextEnvelopeException ? exception.Message : "The lookup failed.");
        }

        try
        {
            // Stored before the end is announced, so an announced lookup always has its record.
            await store.AppendAsync(ask.WatchPath, Record()).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "chat_lookup_not_recorded project={Project} lookup={LookupId}", ask.Project, stream.TurnId);
            end = (ChatLookupStates.Failed, null, "The lookup could not be recorded.");
        }
        var status = end.State switch
        {
            ChatLookupStates.Done => OrchestratorChatTurnStatus.Completed,
            ChatLookupStates.Stopped => OrchestratorChatTurnStatus.Stopped,
            _ => OrchestratorChatTurnStatus.Failed,
        };
        if (startedAt is not null) stream.ReportStep("lookup", $"{ask.Recipient.Name} looks it up", status);
        stream.Finish(status, replyTurnId: null, end.Error, lookup: end.Result);

        (string, ChatLookupResult?, string?) Stopped() => timedOut
            ? (ChatLookupStates.Failed, null, string.Create(CultureInfo.InvariantCulture,
                $"The lookup took longer than {limit.TotalSeconds:0.##} seconds and was stopped."))
            : (ChatLookupStates.Stopped, null, null);

        (string, ChatLookupResult?, string?) Check(OrchestratorChatTurn answer)
        {
            if (!string.IsNullOrEmpty(answer.ErrorMessage)) return (ChatLookupStates.Failed, null, answer.ErrorMessage);
            var (result, reason) = ChatLookupParser.Parse(answer.Text, key => evidence.Cards(ask.WatchPath)
                .FirstOrDefault(card => key.Equals(card.Key, StringComparison.OrdinalIgnoreCase))?.Key);
            if (result is not null) return (ChatLookupStates.Done, result, null);
            logger.LogWarning("chat_lookup_unchecked project={Project} lookup={LookupId} reason={Reason}",
                ask.Project, stream.TurnId, reason);
            return (ChatLookupStates.Failed, null, NoCheckedResult);
        }

        ChatLookupRecord Record() => new(stream.TurnId, askedAt, ask.Request.Question!, ask.Recipient.InstanceId,
            ask.Recipient.Handle, reply?.CliType ?? ask.Route.CliType, reply?.Model ?? ask.Route.Model,
            startedAt is { } started ? Math.Max(0, (long)(DateTime.UtcNow - started).TotalMilliseconds) : 0,
            reply?.TokenUsage is { } usage
                ? new(usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheCreationTokens) : null,
            end.Result?.Mark, end.State, end.Error);
    }
}
