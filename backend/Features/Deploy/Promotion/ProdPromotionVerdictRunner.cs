using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Deploy;

/// <summary>A read-only model verdict. The coordinator owns decision rights and settlement.</summary>
internal sealed class ProdPromotionVerdictRunner(CliOneShotRegistry calls, TeamMemberActivationStore activations,
    AccessSecurityStore security, RuntimePromptService prompts, TimeProvider clock) : ITeamVerdictRunner
{
    internal const string PromptTemplate = "prod-promotion-decision.md";

    public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
    {
        var verdict = ReadAsync(input, ct);
        return new(RatingAsync(verdict), verdict);
    }

    private static async Task<string> RatingAsync(Task<TeamMemberVerdict> verdict) => (await verdict).Sensitivity;

    private async Task<TeamMemberVerdict> ReadAsync(TeamVerdictInput input, CancellationToken ct)
    {
        var workspace = input.Request.Team.WorkspaceId;
        if (security.OperatorKillRequested
            || activations.FindInstance(workspace, input.MemberId) is not { State: TeamMemberStates.Active } member)
            throw new InvalidOperationException("The deciding team member is unavailable.");
        var oneShot = calls.Get(CliTypes.Claude) ?? throw new InvalidOperationException("The team decision CLI is unavailable.");
        var model = ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet);
        var grounds = (ProdPromotionRequest)input.Request.Grounds!;
        var prompt = RenderPrompt(prompts, member.Descriptor, input,
            new(grounds.Project, input.Request.DecisionKind, model));
        var timeout = TimeSpan.FromMinutes(2);
        var directory = Directory.CreateTempSubdirectory("studio-prod-promotion-");
        try
        {
            using var attribution = ModelInvocationPublisher.Attribute(new("team-member", workspace, grounds.Project,
                null, Guid.NewGuid().ToString("N"), ManifestId: input.Request.DecisionKind,
                TeamMember: input.MemberId, DecisionId: input.Request.DecisionId, Decider: input.MemberId));
            var result = await oneShot.RunAsync(new CliOneShotRequest(CliTypes.Claude, model, prompt)
            {
                SelectionConsumer = SelectionConsumers.TeamMember,
                ThinkingLevel = member.Descriptor.Model.Thinking,
                Timeout = timeout,
                Source = input.Request.DecisionKind,
                TemplateRef = PromptTemplate,
                Project = grounds.Project,
                WorkspaceId = workspace,
                WorkingDirectory = directory.FullName,
                ExtraArgs = ["--tools", ""],
            }, ct).WaitAsync(timeout, ct);
            if (!result.Ok || security.OperatorKillRequested
                || activations.FindInstance(workspace, input.MemberId) is not { State: TeamMemberStates.Active } current
                || current.ActivationRevision != member.ActivationRevision)
                throw new InvalidOperationException("The deciding team member is no longer available.");
            var text = result.ParsedText.Trim();
            if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal))
                text = text[(text.IndexOf('\n') + 1)..^3].Trim();
            var reply = JsonSerializer.Deserialize<Reply>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (reply is not { Outcome: ProdPromotionPolicy.Approve or ProdPromotionPolicy.Hold,
                    Sensitivity: "sensitive" or "not-sensitive" } || string.IsNullOrWhiteSpace(reply.Reason))
                throw new InvalidOperationException("The release decision did not supply a valid verdict.");
            return new(input.MemberId, reply.Outcome, CredentialRedactor.Redact(reply.Reason), reply.Sensitivity)
            {
                Decider = new("team-member", input.MemberId, reply.Outcome, clock.GetUtcNow().UtcDateTime)
                {
                    Model = result.EffectiveModel ?? model,
                    ThinkingLevel = result.EffectiveThinkingLevel ?? member.Descriptor.Model.Thinking,
                },
            };
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static string RenderPrompt(RuntimePromptService prompts, TeamMemberDescriptorV1 member,
        TeamVerdictInput input, PromptCallContext? context = null) =>
        prompts.Render(PromptTemplate, new Dictionary<string, string?>
        {
            ["member_title"] = member.Title,
            ["member_charter"] = member.Charter,
            ["grounds_json"] = JsonSerializer.Serialize(new { input.Request.Grounds, input.Verdicts }),
        }, context).TrimEnd('\r', '\n');

    private sealed record Reply(string Outcome, string Reason, string Sensitivity);
}
