using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

public partial class OrchestratorChatService
{
    internal ChatTeamRoster Roster(string project, string path, OrchestratorContextKey context)
    {
        if (_recipients?.ReadContext(project, path, context) is not { } facts)
            throw new OrchestratorContextEnvelopeException("team-unavailable", "The project team could not be read.");
        var roster = _recipients.TeamRoster(facts);
        var portraits = Portraits(project, path);
        return new(portraits.On(roster.Chief), roster.Candidates.Select(candidate =>
            candidate with { Member = portraits.On(candidate.Member)! }).ToArray());
    }
}

public sealed partial class OrchestratorChatTurnService
{
    // Like streamed turn handles, the latest question is available across page visits within this host.
    // The question and each stored answer live in the regular project transcript.
    private readonly Dictionary<string, ChatTeamQuestion> _teamQuestions = new(StringComparer.OrdinalIgnoreCase);

    internal TeamQuestionResponse? TeamQuestion(OrchestratorContextKey context)
    {
        lock (_followUpGate) return _teamQuestions.GetValueOrDefault(context.Value)?.Snapshot();
    }

    internal TeamQuestionResponse? AskTeam(string project, string path, OrchestratorContextKey context,
        TeamQuestionRequest input, string? clientId, ChatSessionSender? sender)
    {
        if (context.Kind != OrchestratorContextKey.ProjectKind) return null;
        if (input.QuestionId is null)
        {
            if (string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 4000 || !ChatRoundTurn.AsksTeam(input.NavigationContext)
                || input.AskInstanceId is not null || input.Stop) return null;
            var request = new SendOrchestratorChatRequest(input.Text.Trim(), null, input.NavigationContext);
            _chat.ValidateSend(project, request, context, DateTime.UtcNow);
            var team = new ChatTeamQuestion(request, _chat.Roster(project, path, context));
            lock (_followUpGate)
            {
                if (_teamQuestions.GetValueOrDefault(context.Value)?.Running == true || _disposed) return null;
                Start(project, path, team.NextRequest(), clientId, context, sender, opinion: null, teamQuestion: team);
                _teamQuestions[context.Value] = team;
                return team.Snapshot();
            }
        }

        OrchestratorChatTurnStream? stop;
        TeamQuestionResponse snapshot;
        lock (_followUpGate)
        {
            if (!_teamQuestions.TryGetValue(context.Value, out var team) || team.Question.Id != input.QuestionId
                || input.Text is not null || input.NavigationContext is not null || _disposed) return null;
            if (input.Stop && input.AskInstanceId is null)
            {
                if (!team.Running) return team.Snapshot();
                stop = team.Current;
                team.Stop();
                snapshot = team.Snapshot();
            }
            else
            {
                if (input.Stop || input.AskInstanceId is not { } id || !team.AskToo(id)) return null;
                StartNextAnswer(team, project, path, context, clientId, sender);
                return team.Snapshot();
            }
        }
        stop?.RequestStop();
        return snapshot;
    }

    private bool StartNextAnswer(ChatTeamQuestion team, string project, string path, OrchestratorContextKey context,
        string? clientId, ChatSessionSender? sender)
    {
        if (_disposed) team.Stop();
        if (!team.Running) return false;
        if (team.Current is not null) return true;
        try
        {
            Start(project, path, team.NextRequest(), clientId, context, sender, opinion: null, teamQuestion: team);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Team answers could not continue in {ContextKey}", context.Value);
            team.Stop("The chat could not start the next answer.");
            return false;
        }
    }
}
