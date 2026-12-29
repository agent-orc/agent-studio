using System.Collections.Concurrent;
using System.Text;
using AgentStudio.AdHoc;
using AgentStudio.Cli;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>One answer, or the reason why there is none.</summary>
internal sealed record PresentationSampleAnswer(string? Text, string? Error);

/// <summary>One question with its answer in the stored and in the draft tone. Without both answers there is no comparison.</summary>
internal sealed record PresentationSample(string Question, string Facts, PresentationSampleAnswer Current, PresentationSampleAnswer Draft,
    SampleComparison? Comparison);

/// <summary>The tokens of the calls that ended in time. The usage of the workspace gets a later call from its own transport.</summary>
internal sealed record PresentationSampleResult(long Tokens, IReadOnlyList<PresentationSample> Samples);

/// <summary>
/// "Try it" of the page Look and voice (AGT-5579): the member answers three fixed questions in its stored and in a draft
/// tone. Nothing is stored but the token usage, and the answers are in no chat.
/// </summary>
internal sealed class PresentationSamples(ITeamMemberPresentations presentations, ITeamMemberChatModels chatModels, CliOneShotRegistry models,
    IConfiguration configuration, TimeProvider clock, ILogger<PresentationSamples> logger)
{
    internal const string TimeLimit = "time-limit";
    internal const string NoQuota = "no-quota";
    internal const string NoHost = "no-host";
    internal const string ModelFailed = "model-failed";

    /// <summary>For the whole try, not for each answer.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>Thinking counts too, so this is far above the length of an answer. On Claude it also takes all tools away.</summary>
    private const int MaxOutputTokens = 8_000;

    internal static readonly IReadOnlyList<(string Question, string Facts)> Questions =
    [
        ("How is the deploy?", "The deploy of 14:20 is red. 3 of 212 tests fail."),
        ("Is there anything I have to do?", "The deploy of 09:30 is green. 212 of 212 tests pass. The Owner has nothing to do."),
        ("What do you need from me?", "The Owner has to decide by 17:00 whether release 2.9 goes out. 4 cards are blocked until then."),
    ];

    private readonly ConcurrentDictionary<string, bool> _trying = new(StringComparer.Ordinal);

    /// <summary>Starts a try, or refuses it before a model is asked.</summary>
    internal Task<PresentationSampleResult> Start(string workspaceId, ProjectRecord? project, TeamMemberActivationV1 member, string? voice,
        string personId, CancellationToken ct)
    {
        var instanceId = member.InstanceId ?? member.TeamMemberId;
        var chosen = ChatModelPolicy.ResolveConversation(ChatModelAllowList.FromConfiguration(configuration), null,
            chatModels.Find(workspaceId, project?.Id, instanceId));
        if (chosen.Route is not { } route || models.Get(route.CliType) is not { } model)
            throw new SecurityOperationException(409, "sample-model-unsupported",
                chosen.Refusal ?? $"The chat model '{chosen.Route!.Model}' of this team member cannot answer samples.");
        var look = presentations.For(workspaceId, project?.Id);
        string?[] notes = [look.StyleNote(instanceId, TeamMemberPlaceOfAnswer.Chat), look.StyleNoteWith(instanceId, voice, TeamMemberPlaceOfAnswer.Chat)];
        if (!_trying.TryAdd(personId, true))
            throw new SecurityOperationException(409, "samples-running", "Your last try is still running. Wait until it has ended.");
        return RunAsync();

        async Task<PresentationSampleResult> RunAsync()
        {
            // The calls may run on after the answer, so EndAsync disposes this one.
            var stop = new CancellationTokenSource();
            string? empty = null;
            Task<(PresentationSampleAnswer Answer, long Tokens)>[] calls = [];
            try
            {
                using var limit = new CancellationTokenSource(Limit, clock);
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                // Codex runs here in its read-only sandbox and finds no project. Claude gets an empty folder of its own.
                empty = Directory.CreateTempSubdirectory("studio-tone-sample-").FullName;
                using var attribution = ModelInvocationPublisher.Attribute(new("team-member", workspaceId, project?.Id, null,
                    Guid.NewGuid().ToString("N"), personId, TeamMember: instanceId));
                // A host may answer one after another. In this order the first questions have both answers when the time ends.
                calls = Questions.SelectMany(sample => notes.Select(note =>
                    AskAsync(model, new(route.CliType, route.Model, Prompt(member, note, sample.Facts, sample.Question))
                    {
                        IsExplicitPin = true, ThinkingLevel = route.ThinkingLevel, Timeout = Limit, WorkingDirectory = empty,
                        ClaudeMaxOutputTokens = route.CliType == CliTypes.Claude ? MaxOutputTokens : null,
                        Source = AdHocUsageSources.ToneSample, Project = project?.DisplayName, WorkspaceId = workspaceId, ActorId = personId,
                    }, stop.Token))).ToArray();
                // At the time limit the try is over, even while a call takes longer to stop.
                await Task.WhenAny(Task.WhenAll(calls), Task.Delay(Timeout.InfiniteTimeSpan, ended.Token));
                var answers = calls.Select(call => call.IsCompletedSuccessfully ? call.Result : (Answer: new(null, TimeLimit), Tokens: 0)).ToArray();
                return new(answers.Sum(answer => answer.Tokens), Questions.Select((sample, index) =>
                {
                    var (current, draft) = (answers[index * 2].Answer, answers[index * 2 + 1].Answer);
                    return new PresentationSample(sample.Question, sample.Facts, current, draft,
                        current.Text is null || draft.Text is null ? null : SampleFacts.Compare(sample.Facts, current.Text, draft.Text));
                }).ToArray());
            }
            finally
            {
                _trying.TryRemove(personId, out _);
                _ = EndAsync(calls, stop, empty);
            }
        }
    }

    /// <summary>Stops the calls that still run and cleans up after the last one. Nobody waits for it, and AskAsync never throws.</summary>
    private async Task EndAsync(Task[] calls, CancellationTokenSource stop, string? folder)
    {
        var all = Task.WhenAll(calls);
        try
        {
            if (!all.IsCompleted) await stop.CancelAsync();
        }
        catch (AggregateException error) { logger.LogWarning(error, "tone-sample-stop-failed"); }
        await all;
        stop.Dispose();
        if (folder is not null) Remove(folder);
    }

    private void Remove(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "tone-sample-folder-kept folder={Folder}", folder);
        }
    }

    private async Task<(PresentationSampleAnswer Answer, long Tokens)> AskAsync(ICliOneShot model, CliOneShotRequest request, CancellationToken stop)
    {
        try
        {
            var result = await model.RunAsync(request, stop);
            var text = result.Ok ? result.ParsedText?.Trim() : null;
            var tokens = result.Usage is { } usage ? (long)usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens + usage.CacheCreationTokens : 0;
            if (!string.IsNullOrEmpty(text)) return (new(text, null), tokens);
            var reason = stop.IsCancellationRequested || result.Cause == ProviderCallCauses.TimedOut ? TimeLimit
                : result.QuotaDeferred ? NoQuota : result.HostWaiting ? NoHost : ModelFailed;
            logger.LogWarning("tone-sample-failed model={Model} reason={Reason} error={Error}", request.Model, reason, result.Error);
            return (new(null, reason), tokens);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return (new(null, TimeLimit), 0); }
        // One answer that fails leaves the other five.
        catch (Exception error)
        {
            logger.LogWarning(error, "tone-sample-failed model={Model} reason={Reason}", request.Model, ModelFailed);
            return (new(null, ModelFailed), 0);
        }
    }

    /// <summary>The member as the chat introduces it, the style note, then the example.</summary>
    internal static string Prompt(TeamMemberActivationV1 member, string? styleNote, string facts, string question)
    {
        var charter = member.Descriptor.Charter;
        var prompt = new StringBuilder("=== TEAM MEMBER ===\n")
            .AppendLf($"Name: {member.Name ?? member.DisplayName ?? member.Descriptor.Title}")
            .AppendLf($"Role: {member.Descriptor.Title}")
            .AppendLf($"Charter: {charter[..Math.Min(charter.Length, TeamMemberDescriptorValidator.MaxCharterLength)]}")
            .AppendLf("Answer as yourself in the first person. Stay within your role. The Owner of the team asks you.");
        if (styleNote is not null) prompt.AppendLf(styleNote);
        return prompt.AppendLf("Use only the facts below and no tools. Write numbers and times as digits. Answer in English and return only the answer.")
            .Append("\nFacts: ").AppendLf(facts)
            .Append("Question: ").AppendLf(question)
            .ToString();
    }
}
