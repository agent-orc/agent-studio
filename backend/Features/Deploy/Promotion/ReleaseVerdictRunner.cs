using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Deploy;

/// <summary>What the release manager is asked about; <c>Project</c> is the display name of the released project.</summary>
public interface IReleaseVerdictGrounds
{
    string Project { get; }
}

/// <summary>A read-only model verdict on one release question. The coordinator owns decision rights and settlement.</summary>
internal sealed class ReleaseVerdictRunner(CliOneShotRegistry calls, TeamMemberActivationStore activations,
    AccessSecurityStore security, TimeProvider clock, RuntimePromptService prompts) : ITeamVerdictRunner
{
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
        var grounds = (IReleaseVerdictGrounds)input.Request.Grounds!;
        var template = input.Request.DecisionKind == BetaReleasePolicy.Kind ? "beta-release-verdict.md" : "prod-promotion-verdict.md";
        var prompt = prompts.Render(template, new Dictionary<string, string?>
        {
            ["title"] = member.Descriptor.Title,
            ["charter"] = member.Descriptor.Charter,
            ["evidence_json"] = JsonSerializer.Serialize(new { input.Request.Grounds, input.Verdicts }),
        }, new PromptCallContext(Project: grounds.Project, Step: input.Request.DecisionKind, Model: model));
        var timeout = TimeSpan.FromMinutes(2);
        var directory = Directory.CreateTempSubdirectory("studio-release-verdict-");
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
            if (reply is not { Sensitivity: "sensitive" or "not-sensitive" } || string.IsNullOrWhiteSpace(reply.Reason)
                || !input.Request.Outcomes.Contains(reply.Outcome, StringComparer.Ordinal))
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

    private sealed record Reply(string Outcome, string Reason, string Sensitivity);
}
