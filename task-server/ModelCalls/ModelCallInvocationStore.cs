using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    internal async Task<OneShotLedgerAck> IngestCodingInvocationAsync(TaskServerStore tasks,
        TaskServerPrincipal principal, CodingModelInvocation invocation, CancellationToken ct)
    {
        if (invocation.Launch is not { ReviewStepId: null, ReviewDeliverySha: null } launch || invocation.Usage is not { } usage ||
            invocation.Cli != "claude" ||
            !Matches(invocation.Id, "[0-9a-f]{32}"))
            throw new ArgumentException("The coding invocation is invalid.");

        var claim = await tasks.AuthorizeCodexCaptureAsync(principal, launch, ct);
        if (launch.HostId != claim.HostId || launch.StartedAtMs < claim.FromMs - ClockToleranceMs ||
            usage.FinishedAtMs < launch.StartedAtMs || usage.FinishedAtMs > (claim.UntilMs ?? clock.GetUtcNow()
                .ToUnixTimeMilliseconds()) + ClockToleranceMs)
            throw new StudioAuthorizationException("coding-capture-time-denied",
                "The observation is outside the recorded coding claim.");

        var kind = invocation.CardMode is "concept" or "research" or "planning" ? "research" : "coding";
        var provenance = claim.Provenance ?? new ModelCallProvenance(new(ModelCallCause.Unknown), StepId: "coding");
        var source = new OneShotCallSource(invocation.Id, claim.RunnerId, claim.HostId, invocation.Cli,
            invocation.Model ?? "unknown", invocation.Thinking, "coding", null, principal.PrincipalId, "", null,
            null, usage.Outcome, CardMode: invocation.CardMode,
            Invocation: new(kind, claim.Project.WorkspaceId, claim.Project.ProjectId, claim.TaskId, launch.RunId),
            CodingProvenance: provenance, Truncated: usage.Truncated);
        var authority = new OneShotCallAuthority(claim.Project.WorkspaceId, claim.Project.ProjectId, claim.TaskId, claim.Card,
            claim.FromMs, claim.UntilMs ?? long.MaxValue, source);
        var delivery = new OneShotLedgerDelivery(claim.RunnerId, launch.InstanceId, $"osj_{invocation.Id}", invocation.Id,
            usage.FinishedAtMs, usage.Outcome, usage.ProcessStarted, usage.Receipt, usage.Responses);
        if (usage.ReceiptGranularity != "session" ||
            invocation.CardMode is not (null or "coding" or "concept" or "research" or "planning") ||
            invocation.Model is not null && !IsReference(invocation.Model) ||
            invocation.Thinking is not null && !IsReference(invocation.Thinking))
            throw new ArgumentException("The coding usage evidence is invalid.");
        ValidateOneShot(delivery);
        return await IngestOneShotAsync(authority, delivery, ct, usage.ReceiptGranularity);
    }

    internal static bool ValidInvocationContext(ModelInvocationContext context)
    {
        static bool OptionalRef(string? value) => value is null || IsReference(value);
        return context.Kind is ("workspace-chat" or "project-chat" or "card-chat" or "orchestrator-session"
                or "orchestrator-decision" or "team-member" or TeamMemberDataNames.LegacyKind or "decision-job" or "coding" or "research" or "local-one-shot") &&
            IsReference(context.Correlation) && OptionalRef(context.Workspace) && OptionalRef(context.Project) &&
            OptionalRef(context.Task) && OptionalRef(context.Actor) && OptionalRef(context.ManifestId) &&
            OptionalRef(context.ManifestRevision) && OptionalRef(context.TeamMember) && OptionalRef(context.SelectionId) &&
            OptionalRef(context.DecisionId) && OptionalRef(context.Decider) &&
            (context.Decider is null || context.DecisionId is not null) &&
            context.Mode is null or "live" or "shadow";
    }

    private static bool ValidPromptHash(string value)
    {
        var separator = value.IndexOf(':');
        return separator >= 0 && value[..separator] is "launch-hmac-v1" or "assembly-hmac-v1"
            && IsHash(value[(separator + 1)..]);
    }

    internal async Task<OneShotLedgerAck> IngestInvocationAsync(TaskServerStore tasks, ModelInvocationDelivery delivery,
        string principal, CancellationToken ct)
    {
        static bool Model(string? value) => value is null || Matches(value, "[a-zA-Z0-9][a-zA-Z0-9._:-]*");

        if (delivery.Context is not { } context || delivery.Usage is not { } usage ||
            !Matches(delivery.Id, "[0-9a-f]{32}") || !IsReference(delivery.Host) ||
            !Model(delivery.Model) || !Model(delivery.Thinking) ||
            delivery.Cli is not ("claude" or "codex" or "gemini") ||
            delivery.PromptHash is not null && !ValidPromptHash(delivery.PromptHash) ||
            !ValidInvocationContext(context) ||
            usage.ReceiptGranularity is not ("turn" or "session"))
            throw new ArgumentException("The invocation usage envelope is invalid.");

        var envelope = new OneShotLedgerDelivery(delivery.Runner, delivery.Runner, $"osj_{delivery.Id}", delivery.Id,
            usage.FinishedAtMs, usage.Outcome, usage.ProcessStarted, usage.Receipt, usage.Responses);
        ValidateOneShot(envelope);
        var project = context.Project is null ? null : await tasks.RequireProjectAsync(context.Project, ct);
        var workspace = project?.WorkspaceId ?? context.Workspace;
        if (project is null && workspace is not null &&
            !(await tasks.ListWorkspacesAsync(ct)).Any(item => item.WorkspaceId == workspace))
            throw new KeyNotFoundException("The invocation workspace was not found.");
        if (context.Workspace is not null && workspace != context.Workspace)
            throw new ArgumentException("The invocation workspace and project do not match.");
        var task = project is not null && context.Task is { } taskId
            ? await tasks.GetTaskAsync(project.ProjectId, taskId, ct) : null;
        if (context.Task is not null && task is null)
            throw new KeyNotFoundException("The invocation card was not found.");

        var source = new OneShotCallSource(delivery.Id, delivery.Runner, delivery.Host, delivery.Cli,
            delivery.Model ?? "unknown", delivery.Thinking, TeamMemberDataNames.CurrentToken(context.Kind), null, context.Actor ?? principal,
            delivery.PromptHash ?? "", null, null, usage.Outcome, Invocation: context, Truncated: usage.Truncated,
            DecisionTrigger: context.DecisionId is null ? null
                : new(ModelCallCause.DecisionMaking, context.DecisionId, Decider: context.Decider));
        var authority = new OneShotCallAuthority(workspace ?? "", project?.ProjectId ?? "", task?.TaskId,
            task?.TaskKey, 0, long.MaxValue, source);
        return await IngestOneShotAsync(authority, envelope, ct, usage.ReceiptGranularity);
    }
}
