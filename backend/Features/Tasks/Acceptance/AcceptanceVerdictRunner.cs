using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>Independent read-only model calls with the same captured acceptance grounds.</summary>
internal sealed class AcceptanceVerdictRunner(CliOneShotRegistry calls, TeamMemberActivationStore activations,
    ProjectRegistry projects, AccessSecurityStore security, RuntimePromptService prompts, TimeProvider clock,
    QuotaService quota) : ITeamVerdictRunner
{
    internal const string PromptTemplate = "acceptance-decision.md";

    public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
    {
        var verdict = ReadAsync(input, ct);
        return new(RatingAsync(verdict), verdict);
    }

    private static async Task<string> RatingAsync(Task<TeamMemberVerdict> verdict) =>
        (await verdict.ConfigureAwait(false)).Sensitivity;

    private async Task<TeamMemberVerdict> ReadAsync(TeamVerdictInput input, CancellationToken ct)
    {
        var workspace = input.Request.Team.WorkspaceId;
        var project = projects.FindById(input.Request.Team.ProjectId!);
        var member = activations.FindInstance(workspace, input.MemberId);
        if (project is null || member is null || security.OperatorKillRequested
            || member.State != TeamMemberStates.Active && !(input.Request.Shadow && member.State == TeamMemberStates.Shadow)
            || !TeamMemberGroundsPolicy.AllowsProject(member, project.Id, project.DisplayName))
            throw NotAsked("the member is not available for this card");

        const string cli = CliTypes.Claude;
        var oneShot = calls.Get(cli) ?? throw NotAsked("the Claude CLI is not available");
        var grounds = (StudioAcceptanceGrounds)input.Request.Grounds!;
        var model = ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet);
        var prompt = prompts.Render(PromptTemplate, new Dictionary<string, string?>
        {
            ["member_title"] = member.Descriptor.Title,
            ["member_charter"] = member.Descriptor.Charter,
            ["evidence_json"] = grounds.EvidenceJson,
        }, new(project.DisplayName, input.Request.DecisionKind, model));
        var timeout = TimeSpan.FromMinutes(2);
        var workingDirectory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "agent-studio-acceptance-decisions")).FullName;
        using var attribution = ModelInvocationPublisher.Attribute(new("team-member", workspace, project.DisplayName,
            grounds.TaskId, Guid.NewGuid().ToString("N"), ManifestId: input.Request.DecisionKind,
            TeamMember: input.MemberId, DecisionId: input.Request.DecisionId, Decider: input.MemberId));
        var result = await oneShot.RunAsync(new CliOneShotRequest(cli, model, prompt)
        {
            SelectionConsumer = SelectionConsumers.TeamMember,
            ThinkingLevel = member.Descriptor.Model.Thinking,
            Timeout = timeout,
            Source = input.Request.DecisionKind,
            TemplateRef = PromptTemplate,
            Project = project.DisplayName,
            WorkspaceId = workspace,
            WatchPath = grounds.WatchPath,
            JobId = grounds.TaskId,
            WorkingDirectory = workingDirectory,
            ExtraArgs = ["--tools", ""],
        }, ct).WaitAsync(timeout, ct).ConfigureAwait(false);
        var current = activations.FindInstance(workspace, input.MemberId);
        if (security.OperatorKillRequested || current is null
            || current.State != member.State || current.ActivationRevision != member.ActivationRevision)
            throw NotAsked("the review was stopped or the member's activation changed");
        if (!result.Ok)
            throw AcceptanceMissingVerdictPolicy.Classify(result, quota.GetRoutingEvidence(cli), clock.GetUtcNow());

        var text = result.ParsedText.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal))
            text = text[(text.IndexOf('\n') + 1)..^3].Trim();
        Reply? reply;
        try { reply = JsonSerializer.Deserialize<Reply>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { reply = null; }
        if (reply is not { Outcome: AcceptanceTeamDecisions.Accept or AcceptanceTeamDecisions.Reject,
                Sensitivity: "sensitive" or "not-sensitive" }
            || string.IsNullOrWhiteSpace(reply.Reason))
            throw new TeamVerdictMissingException("the answer had no valid verdict and reason", countsAsAttempt: true);
        return new(input.MemberId, reply.Outcome, reply.Reason, reply.Sensitivity)
        {
            Decider = new StudioDecisionDecider("team-member", input.MemberId, reply.Outcome, clock.GetUtcNow().UtcDateTime)
            {
                Model = result.EffectiveModel ?? model,
                ThinkingLevel = result.EffectiveThinkingLevel ?? member.Descriptor.Model.Thinking,
            },
        };
    }

    private static TeamVerdictMissingException NotAsked(string reason) => new(reason, countsAsAttempt: false);

    private sealed record Reply(string Outcome, string Reason, string Sensitivity);
}
