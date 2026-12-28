using AgentStudio.Orchestrator;
using AgentStudio.Projects;
using AgentStudio.Prompts;
using AgentStudio.Runner;
using AgentStudio.Secrets;

namespace AgentStudio.MorningRound.Voice;

/// <summary>A started session, or a refusal with a stable code and a message for the person.</summary>
internal sealed record VoiceSessionStart(int StatusCode, string? Code = null, string? Error = null, VoiceSessionResponse? Session = null);

/// <summary>
/// Conversations of the Owner with one member, in the morning round (AGT-5520) and on the phone (AGT-5595). It reads the Google key,
/// builds the setup and hands out a single-use token; speech goes from the browser to Google directly.
/// </summary>
internal sealed class VoiceSessionService(ProjectSettingsService settings, ISecretProvider secrets, GeminiLiveTokens tokens,
    ChatRecipientResolver recipients, OrchestratorChatService chat, RuntimePromptService prompts, ILogger<VoiceSessionService> logger)
{
    internal const int MaxPageTextLength = 12_000;
    internal const int MaxPageTitleLength = 300;
    private const string Purpose = "voice-conversation";
    private static readonly SecretReference Key = new(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName);

    /// <summary>Whether a usable key is stored, from metadata alone: no value is read.</summary>
    internal async Task<bool> KeyStoredAsync(CancellationToken ct)
    {
        try
        {
            return (await secrets.ListAsync(SecretScope.Workspace, ct)).Records.Any(record =>
                record.Name == Key.Name && record.Versions.Any(version => version.RevokedAt is null));
        }
        catch (Exception exception) when (IsUnreadable(exception))
        {
            logger.LogWarning("voice-key-unreadable error={Error}", exception.GetType().Name);
            return false;
        }
    }

    /// <summary>Checks the setting, the member and the key in this order; Google is asked only when all three hold.</summary>
    internal async Task<VoiceSessionStart> StartAsync(string project, string watchPath, StartVoiceSessionRequest request, CancellationToken ct)
    {
        var member = request.InstanceId?.Trim() ?? "";
        var text = request.PageText?.Trim() ?? "";
        if (member.Length is 0 or > 200) return Refuse(400, "voice-invalid", "instanceId is required.");
        if (text.Length is 0 or > MaxPageTextLength)
            return Refuse(400, "voice-invalid", $"pageText is required and takes at most {MaxPageTextLength} characters.");
        if (VoicePlaces.Find(request.Place) is not { } place) return Refuse(400, "voice-invalid", "This place is not known.");
        var title = request.PageTitle?.Trim() ?? "";
        if (title.Length > MaxPageTitleLength)
            return Refuse(400, "voice-invalid", $"pageTitle takes at most {MaxPageTitleLength} characters.");
        if (!settings.Get(project).VoiceConversation)
            return Refuse(409, "voice-off", "The voice conversation is off for this project.");
        if (recipients.ReadContext(project, watchPath, key: null) is not { } facts)
            return Refuse(409, "voice-project-unavailable", "This project takes no conversation.");
        var selection = recipients.Resolve("", facts, previousMemberId: null, new ChatRecipientChoice(member));
        if (selection.Response.Recipient is not { } recipient)
            return Refuse(409, "voice-member-" + selection.Response.Reason, selection.Refusal ?? "The team member cannot answer.");

        string apiKey;
        try
        {
            apiKey = (await secrets.GetForPlatformAsync(Key, Purpose, ct)).Value;
        }
        catch (Exception exception) when (exception is SecretNotFoundException or SecretRevokedException)
        {
            return Refuse(409, "voice-key-missing", $"No Google key is stored. Store it in the workspace secrets as {Key.Name}.");
        }
        catch (Exception exception) when (IsUnreadable(exception))
        {
            logger.LogWarning("voice-key-unreadable error={Error}", exception.GetType().Name);
            return Refuse(503, "voice-key-unreadable", "The stored Google key cannot be read.");
        }

        var setup = VoiceSetup.Build(prompts.Render(place.Prompt, new Dictionary<string, string?>
        {
            ["member_name"] = recipient.Name,
            ["role_title"] = recipient.Role,
            ["project_name"] = facts.Project.DisplayName,
            ["page_about"] = place.About,
            ["proposal_rule"] = place.Proposes ? VoicePlace.ProposalRule : "",
            ["page_title"] = title,
            ["page_text"] = text,
        }, new PromptCallContext(project, Purpose, VoiceSetup.Model)), place.Proposes);
        var token = await tokens.CreateAsync(apiKey, setup, ct);
        if (token.Value is null) return Refuse(502, "voice-provider-failed", token.Failure!);
        logger.LogInformation("voice-session-started project={Project} member={Member}", project, recipient.InstanceId);
        return new(200, Session: new(token.Value, token.ExpiresAt, setup, chat.MemberRoute(facts, recipient.InstanceId)?.Model));

        static VoiceSessionStart Refuse(int status, string code, string error) => new(status, code, error);
    }

    private static bool IsUnreadable(Exception exception) => exception is SecretValidationException or SecretIntegrityException
        or SecretKeyUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException;
}
