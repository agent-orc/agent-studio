using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Orchestrator;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

internal sealed record ChatMemberMemory(string Text, IReadOnlyList<OrchestratorContextSourceReceipt> Sources,
    IReadOnlyList<TeamMemberGoalGround> Goals, IReadOnlyList<StudioDecisionSource> Reads);

public sealed class ChatMemberGrounds(TeamMemberNotesService notes, TeamMemberItemStore items,
    TeamMemberGoals goals, StudioDecisionStore versions)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal ChatMemberMemory Read(ChatRecipientContext context, TeamMemberActivationV1 member, DateTime now)
    {
        var project = context.Project;
        var availableNotes = member.Place switch
        {
            { Kind: TeamMemberPlaces.Workspace } => notes.WorkspacePreferences(project.WorkspaceId, member),
            { Kind: TeamMemberPlaces.Project } when notes.IsAvailable(member) => notes.ReadForOwner(member),
            _ => [],
        };
        var decisions = items.List(project.WorkspaceId)
            .Where(item => member.OwnsRecord(item.TeamMemberId, item.InstanceId) && TeamMemberDecisionV1.Includes(item) &&
                (item.Project is null || item.Project.Equals(project.Id, StringComparison.OrdinalIgnoreCase) ||
                 item.Project.Equals(project.DisplayName, StringComparison.OrdinalIgnoreCase)) &&
                (item.Area is null || TeamMemberGroundsPolicy.AllowsArea(member, item.Area)))
            .Select(TeamMemberDecisionV1.FromItem)
            .Concat(goals.DraftDecisions(member, [project]));
        var memory = Compose(context, member, [.. availableNotes, .. notes.DecisionLessons(member, [project])], decisions, now);
        if (versions.ChatProposals(TeamPresentationProposal.Kind, member.InstanceId ?? member.TeamMemberId).FirstOrDefault() is not { } last)
            return memory;
        // Outside the budget of the other decisions: without it the member would repeat a rejected proposal.
        var line = JsonSerializer.Serialize(TeamPresentationProposal.Ground(last), Json);
        return memory with
        {
            Text = memory.Text + line + "\n",
            Sources = [.. memory.Sources, new(last.Id, "decision", null, null, "current", line.Length, 0, "included")],
        };
    }

    internal bool CanWriteNotes(TeamMemberActivationV1 member) => notes.IsAvailable(member);

    internal ChatNotesReceiptResponse? AcceptNotes(ChatRecipientContext context, TeamMemberActivationV1 member,
        OrchestratorChatTurn reply, bool isOwner, IReadOnlyList<TeamMemberNoteChange?> changes)
    {
        if (changes.Count == 0 || !CanWriteNotes(member)) return null;
        var receipt = reply.ContextReceipt!;
        var runId = reply.RunId!;
        var grounds = new TeamMemberGroundsV1(1, runId, member.TeamMemberId,
            member.RoleId ?? member.Descriptor.Id, context.Project.WorkspaceId, member.DescriptorRevision,
            member.DescriptorDigest, [], []) { AllowedAreas = member.Scope.Areas };
        var accepted = notes.AcceptRun(member, runId, reply.FinishedAt ?? reply.Ts, grounds, changes,
            ($"chat:{receipt.ContextKey}/{receipt.UserTurnId}", isOwner));
        return accepted.Count == 0 ? null : new(context.Project.WorkspaceId, reply.MemberInstanceId!, accepted);
    }

    internal static ChatMemberMemory Compose(ChatRecipientContext context, TeamMemberActivationV1 member,
        IEnumerable<TeamMemberNoteView> notes, IEnumerable<TeamMemberDecisionV1> decisions, DateTime now)
    {
        var builder = new StringBuilder();
        var sources = new List<OrchestratorContextSourceReceipt>();
        var reads = new List<StudioDecisionSource>();
        var includedGoals = new List<TeamMemberGoalGround>();
        var areas = (context.Kind == OrchestratorContextKey.ProjectKind ? member.Scope.Areas : context.Areas)
            .Where(area => TeamMemberGroundsPolicy.AllowsArea(member, area)).ToArray();
        var omitted = new List<string>();
        var (includedNotes, _) = TeamMemberGroundsPolicy.NoteGrounds(notes.DistinctBy(note => note.Note.Id), areas,
            DateOnly.FromDateTime(now), 0, Json, omitted, byteLimit: 4_000, useBareIds: true);
        foreach (var row in includedNotes ?? [])
        {
            var id = row.Note.Id;
            Add("note", id, JsonSerializer.Serialize(row, Json), row.Revision);
            reads.Add(StudioDecisionSource.CaptureContext("note", id, row, row.Revision,
                key: TeamMemberNoteView.Key(member.InstanceId ?? member.TeamMemberId, id), json: Json));
        }
        AddOmitted("note", omitted);

        omitted.Clear();
        var (includedDecisions, _) = TeamMemberGroundsPolicy.DecisionGrounds(
            decisions.Select(row => row with { Id = row.DecisionId ?? row.Id }).DistinctBy(row => row.Id),
            0, Json, omitted, byteLimit: 2_000, recentCount: 5);
        foreach (var row in includedDecisions ?? [])
            Add("decision", row.Id, JsonSerializer.Serialize(row, Json));
        AddOmitted("decision", omitted);

        var remaining = 2_000;
        foreach (var goal in context.Goals.Where(goal => Owns(goal, member) &&
                     TeamMemberGroundsPolicy.PathAllowed(member, goal.Path) &&
                     TeamMemberGroundsPolicy.PathAllowed(member, $"{GoalService.Folder}/{goal.Key}.json")))
        {
            var line = JsonSerializer.Serialize(new
            {
                goal.Key, goal.Title, goal.Type, goal.State, goal.Rank, goal.HardLimit, goal.Measure,
                goal.TargetDate, goal.Check, goal.Threshold, goal.Consequence
            }, Json);
            var cost = Encoding.UTF8.GetByteCount(line) + 1;
            if (cost > remaining)
            {
                AddOmitted("goal", [goal.Key]);
                continue;
            }

            remaining -= cost;
            Add("goal", goal.Key, line, goal.Revision);
            includedGoals.Add(new(context.Project.Id, context.Project.DisplayName, goal.Key, goal.Title,
                goal.Type, goal.State, goal.Owner, goal.Rank, goal.HardLimit, goal.TargetDate, goal.Check,
                goal.Threshold, goal.Measure, goal.Health, [], 0, null)
            {
                Revision = goal.Revision,
                Content = JsonSerializer.Serialize(goal, Json),
            });
        }
        return new(builder.ToString(), sources, includedGoals, reads);

        void Add(string kind, string id, string content, string? revision = null)
        {
            builder.Append(content).Append('\n');
            sources.Add(new(id, kind, revision, null, "current", content.Length, 0, "included"));
        }

        void AddOmitted(string kind, IEnumerable<string> ids)
        {
            foreach (var id in ids)
                sources.Add(new(id, kind, null, null, "current", 0, 0, "omitted-budget",
                    "The item did not fit within the member grounds byte budget."));
        }
    }

    private static bool Owns(GoalView goal, TeamMemberActivationV1 member) =>
        goal.OwnerInstanceId is { } instance ? instance == member.InstanceId :
            TeamMemberActivationStore.MatchesHandle(member, goal.Owner);

    internal string StartRun(ChatRecipientContext context, TeamMemberActivationV1 member, string contextKey,
        string turnId, ChatMemberMemory memory, string cli, string model, string? thinking, string prompt, DateTime at)
    {
        var runId = StudioRunIds.TeamMember(context.Project.WorkspaceId, $"chat:{contextKey}:{turnId}");
        var capture = versions.Capture ?? throw new InvalidOperationException("Team member version capture is unavailable.");
        versions.StartRun(runId, capture.TeamMemberRun(context.Project.WorkspaceId, member,
            cli, model, thinking, prompt, memory.Goals, memory.Reads, at,
            promptName: "team-member-chat", projectId: context.Project.Id), at);
        return runId;
    }

    internal void RecordSelectedModel(string runId, string cli, string model, string? thinking) =>
        versions.AddRunVersions(runId, [StudioVersionIdentity.Model(cli, model, thinking)]);
}
