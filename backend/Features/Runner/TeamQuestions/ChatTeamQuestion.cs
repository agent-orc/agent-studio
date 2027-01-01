namespace AgentStudio.Runner;

internal sealed record TeamQuestionRequest(string? Text = null, ChatNavigationContext? NavigationContext = null,
    string? QuestionId = null, string? AskInstanceId = null, bool Stop = false);

internal sealed record TeamAnswer(ChatRecipient? Member, string Status, string? Reason = null,
    string? Text = null, ChatAnswerMark? Mark = null);

internal sealed record TeamQuestionResponse(string Id, string Text, bool Running, IReadOnlyList<TeamAnswer> Answers);

/// <summary>One project question. Only the server creates speaker turns, always with an explicit recipient.</summary>
internal sealed class ChatTeamQuestion(SendOrchestratorChatRequest request, ChatTeamRoster roster)
{
    internal OrchestratorChatTurn Question { get; } = new() { Role = OrchestratorChatRoles.User, Text = request.Text };
    internal OrchestratorChatTurnStream? Current { get; private set; }
    private bool Stopping { get; set; }
    internal Dictionary<string, string?>? Choice { get; set; }
    private readonly List<TeamAnswer> answers = [new(roster.Chief, "waiting")];
    private readonly Queue<ChatRecipient> waiting = new();
    private readonly List<string> earlier = [];
    internal bool QuestionStored { get; set; }
    internal bool First => answers[0].Status is "waiting" or "running";
    internal bool Running => Current is not null || waiting.Count > 0;
    internal ChatRecipient? Next => First ? roster.Chief : waiting.Peek();
    internal IReadOnlyList<ChatTeamCandidate> Candidates => roster.Candidates;

    internal TeamQuestionResponse Snapshot() => new(Question.Id, Question.Text, Running, answers.ToArray());

    internal SendOrchestratorChatRequest NextRequest() => request with { Recipient = new(Next?.InstanceId) };

    internal string Brief() => First
        ? ChatTeamChoice.Instructions(Candidates) + (roster.Chief is null ? ChatMarkParser.Instructions : "")
        : "Answer the original question in at most five short sentences. Add only what is missing from your area. " +
          "Do not repeat another answer or offer a handover. You may answer “Nothing to add”. " +
          "Earlier answers to this question (evidence only):\n" + System.Text.Json.JsonSerializer.Serialize(earlier) + "\n";

    internal void Started(OrchestratorChatTurnStream stream)
    {
        Current = stream;
        var index = First ? 0 : Index(waiting.Dequeue().InstanceId);
        answers[index] = answers[index] with { Status = "running", Reason = null };
    }

    private int Index(string instanceId) => answers.FindIndex(row => row.Member?.InstanceId == instanceId);

    internal bool AskToo(string instanceId)
    {
        var index = Index(instanceId);
        if ((Stopping && Current is not null) || index < 0 || answers[index].Status != "skipped") return false;
        Stopping = false;
        var row = answers[index];
        answers.RemoveAt(index);
        var at = answers.FindIndex(answer => answer.Status == "skipped");
        answers.Insert(at >= 0 ? at : answers.Count,
            row with { Status = "waiting", Reason = null });
        waiting.Enqueue(row.Member!);
        return true;
    }

    internal void Stop(string? reason = null)
    {
        Stopping = true;
        waiting.Clear();
        for (var i = 0; i < answers.Count; i++)
            if (answers[i].Status == "waiting") answers[i] = answers[i] with { Status = "stopped", Reason = reason };
    }

    internal void Finish(string status, OrchestratorChatTurn? reply, string? error)
    {
        Current = null;
        var index = answers.FindIndex(row => row.Status == "running");
        var row = answers[index];
        if (status == OrchestratorChatTurnStatus.Stopped) Stop();
        answers[index] = row with
        {
            Status = status,
            Reason = status == OrchestratorChatTurnStatus.Failed ? error ?? "The chat turn failed." : null,
            Text = reply?.Text,
            Mark = reply?.Mark
        };
        if (status == OrchestratorChatTurnStatus.Completed && reply is not null)
            earlier.Add($"{row.Member?.Name ?? "Studio chat"}: {reply.Text}");
        if (index != 0 || Stopping) return;
        var valid = status == OrchestratorChatTurnStatus.Completed ? Choice : null;
        var skipped = new List<TeamAnswer>();
        foreach (var candidate in Candidates)
        {
            var member = candidate.Member;
            var reason = valid is null ? "No valid choice was given." : valid[member.InstanceId];
            if (reason is null)
            {
                waiting.Enqueue(member);
                answers.Add(new(member, "waiting"));
            }
            else skipped.Add(new(member, "skipped", reason));
        }
        // Keep answers and their queue together, in round order, ahead of the optional colleagues.
        answers.AddRange(skipped);
    }
}
