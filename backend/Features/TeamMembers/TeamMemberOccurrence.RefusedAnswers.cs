using System.Text.Json;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>One answer with a wrong format. <see cref="Stored"/> is false when its text could not be written.</summary>
public sealed record TeamMemberRefusedAnswer(string Id, DateTime AtUtc, string Detail, bool Stored);

/// <summary>The stored text of a refused answer, next to the grounds of its session.</summary>
internal sealed record TeamMemberRefusedAnswerFile(DateTime AtUtc, string Detail, string Answer);

public sealed partial class TeamMemberOccurrenceService
{
    internal const int MaxRefusedAnswerBytes = 16 * 1024;

    /// <summary>
    /// The detail for the second try of this lease, or null when the session has ended.
    /// Only the first refused answer leaves the run claimed (AGT-5408).
    /// </summary>
    internal string? RetryDetail(TeamMemberLeaseCompletion completion) =>
        _scheduling.Receipts(completion.WorkspaceId).FirstOrDefault(row => row.Key == completion.Key) is
            { State: TeamMemberOccurrenceStates.Claimed, RefusedAnswers: [var refused] } receipt
            && receipt.HostId == completion.RunnerId && receipt.ClaimToken == completion.ClaimToken
            ? refused.Detail : null;

    /// <summary>Stores the refused answer with its tokens. Returns null when the lease is stale.</summary>
    private TeamMemberOccurrenceReceipt? RefuseAnswer(TeamMemberLeaseCompletion completion, string detail, DateTime now)
    {
        var id = Guid.NewGuid().ToString("N");
        var stored = true;
        try
        {
            RunSkillSelection.WriteAtomic(RefusedAnswerPath(completion.ClaimToken, id), new TeamMemberRefusedAnswerFile(
                now, detail, NeedsInputArtifact.TruncateUtf8(completion.Response!, MaxRefusedAnswerBytes)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The text helps to find the cause. The session continues without it.
            SilentCatch.Warn(ex, "Refused team member answer could not be stored.");
            stored = false;
        }
        return _scheduling.RecordRefusedAnswer(completion, new(id, now, detail, stored));
    }

    internal string? ReadRefusedAnswer(string workspace, TeamMemberActivationV1 activation, string answerId)
    {
        var receipt = _scheduling.Receipts(workspace).FirstOrDefault(row =>
            activation.OwnsRecord(row.TeamMemberId, row.InstanceId)
            && row.RefusedAnswers?.Any(answer => answer.Id == answerId && answer.Stored) == true);
        if (_root is null || receipt?.ClaimToken is not { } token) return null;
        var path = RefusedAnswerPath(token, answerId);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<TeamMemberRefusedAnswerFile>(File.ReadAllText(path), StrictJson)?.Answer : null;
    }

    private string RefusedAnswerPath(string claimToken, string id) =>
        Path.Combine(_root!, ".metadata", GroundsFolder, $"{claimToken}.refused-answer-{id}.json");
}

public sealed partial class TeamMemberSchedulingService
{
    /// <summary>
    /// Keeps the lease claimed and records the tokens used so far, so an expired second try still counts them.
    /// </summary>
    internal TeamMemberOccurrenceReceipt? RecordRefusedAnswer(TeamMemberLeaseCompletion completion, TeamMemberRefusedAnswer answer)
    {
        lock (_gate)
        {
            var state = Load(completion.WorkspaceId);
            var current = state.Receipts.FirstOrDefault(row => row.Key == completion.Key);
            if (current?.State != TeamMemberOccurrenceStates.Claimed || current.HostId != completion.RunnerId
                || current.ClaimToken != completion.ClaimToken) return null;
            var updated = current with
            {
                InputTokens = Math.Max(0, completion.InputTokens), OutputTokens = Math.Max(0, completion.OutputTokens),
                CacheReadTokens = Math.Max(0, completion.CacheReadTokens),
                CacheWriteTokens = Math.Max(0, completion.CacheWriteTokens), ActualModel = completion.Model,
                RefusedAnswers = [.. current.RefusedAnswers ?? [], answer],
            };
            Save(completion.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == completion.Key ? updated : row).ToArray() });
            return updated;
        }
    }
}
