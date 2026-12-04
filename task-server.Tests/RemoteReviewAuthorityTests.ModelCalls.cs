using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class RemoteReviewAuthorityTests
{
    [Fact]
    public async Task Model_call_review_settlement_keeps_shell_spans_and_replays_response_charges_once()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        const string reviewer = "ledger-review";
        const string instance = "review:instance";
        const string host = "review-host";
        const string principalId = "runner:ledger-review";
        const string model = "gpt-6.2-sol";
        const string step = "aspect-code-quality";
        var aspect = new ReviewCommandDto(step, "code-quality", "codex", [], ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Review the delivery.", CliType: "codex", Model: model, ThinkingLevel: "high");
        var gate = new ReviewCommandDto("verify", "build-tests", "sh", ["-c", "true"]);
        var subject = await SeedReviewSubjectAsync(store, plan: new([gate, aspect], ["code-quality", "build-tests"], IntegrationRef: "refs/heads/develop"));
        await RegisterReviewerAsync(store, reviewer, instance, host);
        await AdvertiseCheckoutAsync(store, reviewer, instance, "ready");
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime, reviewer, instance);
        var claim = await store.ClaimReviewAsync(new(reviewer, instance), reviewer, default, principalId);
        Assert.Equal("claimed", claim.Status);
        var project = Assert.IsType<string>(claim.Subject!.ModelCallProjectId);
        var lease = claim.Lease!;
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var manifest = new CodexCallLaunch(new string('f', 64), project, lease.AttemptId,
            lease.LeaseId, instance, host, lease.Fence, at, null, null, ReviewStepId: step);
        var principal = new TaskServerPrincipal(principalId, TaskServerPrincipalKinds.Runner,
            new HashSet<string> { TaskServerScopes.ReviewsWrite }, reviewer);
        await Assert.ThrowsAsync<StudioAuthorizationException>(() => store.AuthorizeReviewCodexCaptureAsync(
            principal, manifest with { ReviewStepId = gate.StepId }, default));
        await Assert.ThrowsAsync<StudioAuthorizationException>(() => store.AuthorizeReviewCodexCaptureAsync(
            principal with { PrincipalId = "different-principal" }, manifest, default));
        await Assert.ThrowsAsync<StudioAuthorizationException>(() => store.AuthorizeReviewCodexCaptureAsync(
            principal, manifest with { Fence = lease.Fence + 1 }, default));

        var report = PassingReport(claim);
        report = report with
        {
            Commands = report.Commands.Select(command => command with
            {
                StartedAt = clock.GetUtcNow().UtcDateTime.AddSeconds(-1),
                FinishedAt = clock.GetUtcNow().UtcDateTime,
                ModelUsage = command.StepId == step ? [new(model, 40, 10, 60, 0, false)] : null,
            }).ToArray(),
        };
        var firstReport = await store.ReportReviewAsync(lease.AttemptId, report, reviewer, default);
        var replay = await store.ReportReviewAsync(lease.AttemptId, report, reviewer, default);
        Assert.Equal(firstReport.ReportId, replay.ReportId);

        var ledger = new ModelCallStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new AgentStudio.Tokens.TokenEconomyPriceProvider(), clock);
        var call = new CodexCallEvent(1, new string('a', 64), new string('a', 64), new string('b', 64),
            at, "work", "work-item", model, "high", 100, 60, 10, 2, "standard");
        var batch = new CodexCallBatch(1, manifest, [call], new(at, at, 0, null, null, "closed"));
        ModelCallStore.Validate(batch);
        var authority = await store.AuthorizeReviewCodexCaptureAsync(principal, manifest, default);
        Assert.Equal(1, (await ledger.IngestCodexAsync(authority, batch, default)).Inserted);
        Assert.Equal(1, (await ledger.IngestCodexAsync(authority, batch, default)).Duplicate);
        var settlement = await store.ReadReviewModelCallSettlementAsync(project, lease.AttemptId, default);
        Assert.NotNull(settlement);
        Assert.Equal("process-span", Assert.Single(settlement.Controls, control => control.StepId == gate.StepId).Kind);
        var controls = await store.ReadStandingControlsAsync(authority.Project, at - 500, at + 1, null, new(), 0, false, default);
        var shell = Assert.Single(controls, control => control.Step == gate.StepId);
        Assert.Equal(500, shell.ProcessMs);
        Assert.Equal(1, shell.ProcessIntervals);
        Assert.Null(shell.Executions);
        var execution = Assert.Single(controls, control => control.Step == step);
        Assert.Equal(1, execution.Executions);
        Assert.Null(execution.ProcessMs);
        var reconciled = await ledger.ReconcileReviewModelCallsAsync(authority.Project, settlement, default);
        var comparison = Assert.Single(reconciled.Reconciliation);
        Assert.Equal("counter-match", comparison.Comparison);
        Assert.Equal(1, comparison.Responses);
        var detail = await ledger.DetailAsync(authority.Project, Assert.Single(reconciled.ResponseIds), default);
        Assert.Equal("priced", detail!.PriceStatus);
        var provenance = Assert.IsType<ModelCallProvenance>(detail.LiveSource?.Provenance);
        Assert.Equal(ModelCallCause.Initial, provenance.Trigger.Cause);
        Assert.Equal(subject.SubjectId, provenance.ReviewSubjectId);
        Assert.Equal(subject.ExpectedResultSha, provenance.DeliverySha);
        Assert.Equal(step, provenance.StepId);
        Assert.Equal(lease.Fence, detail.LiveSource!.Fence);
    }

    [Fact]
    public async Task Model_call_review_retry_links_the_failed_attempt_and_failure_reason()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        const string step = "aspect-code-quality";
        const string reviewer = "ledger-review";
        const string instance = "review:instance";
        const string host = "review-host";
        const string principalId = "runner:ledger-review";
        var aspect = new ReviewCommandDto(step, "code-quality", "codex", [], ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Review the delivery.", CliType: "codex", Model: "gpt-6.2-sol", ThinkingLevel: "high");
        await SeedReviewSubjectAsync(store, plan: new([aspect], ["code-quality"], IntegrationRef: "refs/heads/develop"));
        await RegisterReviewerAsync(store, reviewer, instance, host);
        await AdvertiseCheckoutAsync(store, reviewer, instance, "ready");
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime, reviewer, instance);
        var first = await store.ClaimReviewAsync(new(reviewer, instance), reviewer, default, principalId);
        var firstId = first.Attempt!.AttemptId;
        var failed = await store.ReportReviewAsync(firstId, PassingReport(first) with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "SnapshotUnavailable",
        }, reviewer, default);
        Assert.True(failed.RetryScheduled);

        var second = await store.ClaimReviewAsync(new(reviewer, instance), reviewer, default, principalId);
        var lease = second.Lease!;
        var manifest = new CodexCallLaunch(new string('f', 64), second.Subject!.ModelCallProjectId!, lease.AttemptId,
            lease.LeaseId, instance, host, lease.Fence, new DateTimeOffset(lease.AcquiredAt).ToUnixTimeMilliseconds(),
            null, null, ReviewStepId: step);
        var principal = new TaskServerPrincipal(principalId, TaskServerPrincipalKinds.Runner,
            new HashSet<string> { TaskServerScopes.ReviewsWrite }, reviewer);
        var authority = await store.AuthorizeReviewCodexCaptureAsync(principal, manifest, default);
        var provenance = Assert.IsType<ModelCallProvenance>(authority.Provenance);
        Assert.Equal(ModelCallCause.TechnicalRetry, provenance.Trigger.Cause);
        Assert.Equal(firstId, provenance.RetryOf);
        Assert.Equal("SnapshotUnavailable", provenance.RetryReason);
        Assert.Equal(ModelCallCause.Initial, provenance.ParentTrigger?.Cause);
        Assert.Equal(2, provenance.ReviewAttemptNumber);
    }
}
