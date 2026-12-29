using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Review;

public sealed class DesignReviewDecisions : IHostedService
{
    internal const string ReviewUi = OperatorOperationIds.DesignReviewUi;
    internal const string RuleChange = OperatorOperationIds.DesignRuleChange;
    internal const string GroundsStep = "design-review-grounds";
    internal const string DirectoryPath = "docs/quality/design/";
    internal const string Accept = "accept";
    internal const string Waive = "waive";
    internal const string ChangesRequired = "changes-required";

    private readonly StudioDecisionStore _records;
    private readonly TeamDecisionCoordinator _coordinator;
    private readonly ProjectRegistry _projects;
    private readonly TimeProvider _clock;
    private readonly IConfiguration _configuration;
    private readonly ITeamVerdictRunner _runner;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _running = new(StringComparer.Ordinal);

    internal DesignReviewDecisions(StudioDecisionStore records, TeamDecisionCoordinator coordinator,
        ProjectRegistry projects, TimeProvider clock, IConfiguration configuration, ITeamVerdictRunner runner)
        => (_records, _coordinator, _projects, _clock, _configuration, _runner)
            = (records, coordinator, projects, clock, configuration, runner);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_configuration["TaskRepository"]))
            _records.DesignReviewDeployment(_clock.GetUtcNow());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal bool IsShadow()
    {
        var mode = _configuration["DesignReviewDecisions:Mode"];
        if (string.Equals(mode, "Active", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(mode, "Shadow", StringComparison.OrdinalIgnoreCase)) return true;
        var now = _clock.GetUtcNow();
        return now - _records.DesignReviewDeployment(now) < TimeSpan.FromDays(14);
    }

    internal async Task<StudioDecisionRecord> DecideAsync(TaskInfo card, DesignDecisionGrounds grounds,
        Func<string?> currentRevision, Func<DesignDecisionGrounds, IReadOnlyList<CliOneShotImage>> images, CancellationToken ct)
    {
        var project = _projects.FindByStorageLocation(card.WatchPath)
            ?? _projects.FindByIdOrDisplayName(card.ProjectName);
        var scope = project is null ? null : new TeamScope(project.WorkspaceId, project.Id);
        var options = OperatorOperationCatalog.Find(grounds.DecisionKind)!.TeamDecision!.Outcomes
            .Select(outcome => new StudioDecisionOption(outcome.Id, outcome.Id)).ToArray();
        var question = grounds.DecisionKind == ReviewUi
            ? $"How should visual review concerns on {card.Id} be resolved?"
            : $"Should the design rule changes on {card.Id} be accepted?";
        var id = _records.Create(Source(card, grounds.DecisionKind, grounds.ResultSha),
            project?.Id ?? card.ProjectName, question, options,
            new StudioDecisionPlaces { CardKeys = [card.Key ?? card.Id] },
            new StudioDecisionStep(GroundsStep, _clock.GetUtcNow().UtcDateTime, StudioDecisionStatuses.Open,
                null, null, []) { DesignGrounds = grounds })!;

        // A retry shares an in-flight call and otherwise resumes the durable coordinator steps.
        var work = _running.GetOrAdd(id, _ => new Lazy<Task>(RunAsync));
        try
        {
            await work.Value.ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(KeyValuePair.Create(id, work));
        }
        return _records.Read(id)!;

        async Task RunAsync()
        {
            var record = _records.Read(id)!;
            var savedGrounds = record.Timeline[0].DesignGrounds!;
            var outcomes = options.Select(option => option.Id).ToArray();
            var request = new TeamDecisionRequest(id, scope ?? new TeamScope(""),
                TeamDecisionRight.Owner, grounds.DecisionKind, card.Key ?? card.Id,
                savedGrounds.ResultSha, outcomes, new DesignVerdictMaterial(card, savedGrounds, () => images(savedGrounds)),
                savedGrounds.Shadow);
            await _coordinator.DecideAsync(request,
                () => _coordinator.ReadHolderPlan(scope, request), _runner,
                currentRevision, _ => currentRevision() == savedGrounds.ResultSha, ct).ConfigureAwait(false);
        }
    }

    internal StudioDecisionRecord? Read(TaskInfo card, string kind, string resultSha) =>
        _records.FindId(Source(card, kind, resultSha)) is { } id ? _records.Read(id) : null;

    internal IReadOnlyList<TaskDesignDecision> ForDelivery(TaskInfo card, AttemptAuthorityService? authority)
    {
        var sha = authority?.GetTaskProjection(TaskIdentity.AuthorityKey(card)).CurrentRunAttempt?.ResultSha
            ?? ReviewSubjectStore.Read(card.FolderPath)?.ResultSha
            ?? card.CompletionClaim?.ResultSha ?? card.Commits.LastOrDefault()?.Sha ?? card.Commit?.Sha;
        return sha is null ? [] : ForRevision(card, sha).ToArray();
    }

    internal IEnumerable<TaskDesignDecision> ForRevision(TaskInfo card, string sha)
    {
        foreach (var kind in new[] { ReviewUi, RuleChange })
        {
            if (Read(card, kind, sha) is { } record && record.Timeline[0].DesignGrounds is { Shadow: false })
                yield return new(record.Id, kind, record.Question, record.Choice, Blocks(record));
        }
    }

    internal static bool IsRulePath(string path) => path.StartsWith(DirectoryPath, StringComparison.Ordinal);

    internal static bool Blocks(StudioDecisionRecord record) =>
        record.Timeline[0].DesignGrounds is { Shadow: false } && record.Choice is not (Accept or Waive);

    internal static bool ValidWaiver(DesignDecisionGrounds grounds, string? ruleId, string? reason) =>
        !string.IsNullOrWhiteSpace(reason) && grounds.Rules.Any(rule => rule.Id == ruleId);

    private static string Source(TaskInfo card, string kind, string resultSha) =>
        $"{kind}:{card.WatchPath}:{card.Key ?? card.Id}:{resultSha.ToLowerInvariant()}";
}

internal sealed record DesignVerdictMaterial(TaskInfo Card, DesignDecisionGrounds Grounds,
    Func<IReadOnlyList<CliOneShotImage>> Images);

internal sealed class DesignVerdictRunner(CliOneShotRegistry calls, TeamMemberActivationStore activations,
    AccessSecurityStore security, TimeProvider clock, RuntimePromptService prompts) : ITeamVerdictRunner
{
    internal const string PromptTemplate = "design-review-decision.md";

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
        if (security.OperatorKillRequested
            || activations.FindInstance(workspace, input.MemberId) is not { State: TeamMemberStates.Active, Steering: null } member)
            throw new InvalidOperationException("The deciding team member is unavailable.");

        const string cli = CliTypes.Claude;
        var oneShot = calls.Get(cli) ?? throw new InvalidOperationException("The team decision CLI is unavailable.");
        var material = (DesignVerdictMaterial)input.Request.Grounds!;
        var model = ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet);
        var prompt = RenderPrompt(prompts, member.Descriptor, input, material.Grounds,
            new(material.Card.ProjectName, input.Request.DecisionKind, model));
        var timeout = TimeSpan.FromMinutes(2);
        var workingDirectory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "agent-studio-design-decisions")).FullName;
        using var attribution = ModelInvocationPublisher.Attribute(new("team-member", workspace, material.Card.ProjectName,
            material.Card.Id, Guid.NewGuid().ToString("N"), ManifestId: input.Request.DecisionKind,
            TeamMember: input.MemberId, DecisionId: input.Request.DecisionId, Decider: input.MemberId));
        var result = await oneShot.RunAsync(new CliOneShotRequest(cli, model, prompt)
        {
            SelectionConsumer = SelectionConsumers.TeamMember,
            ThinkingLevel = member.Descriptor.Model.Thinking,
            Timeout = timeout,
            Source = input.Request.DecisionKind,
            Project = material.Card.ProjectName,
            WorkspaceId = workspace,
            WatchPath = material.Card.WatchPath,
            JobId = material.Card.Id,
            WorkingDirectory = workingDirectory,
            ExtraArgs = ["--tools", ""],
            InlineImages = material.Images(),
        }, ct).WaitAsync(timeout, ct).ConfigureAwait(false);
        if (!result.Ok) throw new InvalidOperationException("The team member's design decision call failed.");
        return Parse(input, material.Grounds, result, clock.GetUtcNow().UtcDateTime);
    }

    internal static string RenderPrompt(RuntimePromptService prompts, TeamMemberDescriptorV1 member,
        TeamVerdictInput input, DesignDecisionGrounds grounds, PromptCallContext? context = null) =>
        prompts.Render(PromptTemplate, new Dictionary<string, string?>
        {
            ["member_title"] = member.Title,
            ["member_charter"] = member.Charter,
            ["decision_kind"] = input.Request.DecisionKind,
            ["decision_role"] = input.Role,
            ["allowed_outcomes"] = string.Join(", ", input.Request.Outcomes),
            ["evidence_json"] = JsonSerializer.Serialize(new { Grounds = grounds, input.Verdicts },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        }, context).TrimEnd('\r', '\n');

    internal static TeamMemberVerdict Parse(TeamVerdictInput input, DesignDecisionGrounds grounds, CliOneShotResult result, DateTime now)
    {
        var text = result.ParsedText.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal))
            text = text[(text.IndexOf('\n') + 1)..^3].Trim();
        var reply = JsonSerializer.Deserialize<Reply>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (reply is not { Outcome: { } outcome, Reason: { } reason, Sensitivity: "sensitive" or "not-sensitive" }
            || string.IsNullOrWhiteSpace(reason)
            || outcome == DesignReviewDecisions.Waive && !DesignReviewDecisions.ValidWaiver(grounds, reply.RuleId, reason))
            throw new InvalidOperationException("The team member did not return a valid design decision.");

        return new(input.MemberId, outcome, CredentialRedactor.Redact(reason), reply.Sensitivity)
        {
            RuleId = outcome == DesignReviewDecisions.Waive ? reply.RuleId : null,
            Decider = new StudioDecisionDecider("team-member", input.MemberId, outcome, now)
            {
                Model = result.EffectiveModel,
                ThinkingLevel = result.EffectiveThinkingLevel,
            },
        };
    }

    private sealed record Reply(string? Outcome, string? Reason, string? Sensitivity, string? RuleId);
}
