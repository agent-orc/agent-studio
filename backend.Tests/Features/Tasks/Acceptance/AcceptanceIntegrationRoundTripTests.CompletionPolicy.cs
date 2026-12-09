extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    public async Task OperatorOverride_CompletesWithoutStartingIntegration_AndRecordsAuditReason()
    {
        var deliverySha = PublishDelivery("override.txt", "operator accepted\n");
        var deps = Build(deliverySha, backgroundIntegration: true, seedContent: false);

        var result = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            reason: "Concept outcome has no branch to merge.",
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, result.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.Completed, completed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        var mergeStep = deps.Pipeline.Read(completed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal("operator-override", mergeStep!.Verdict);
        Assert.Contains(
            deps.Timeline.ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationOverridden
                     && entry.Details?.GetValueOrDefault("outcome") == "OperatorOverride");
        var status = File.ReadAllText(Path.Combine(completed.FolderPath, "status.md"));
        Assert.Contains("- Outcome: `OperatorOverride`", status);
        Assert.Contains("Concept outcome has no branch to merge.", status);
        Assert.Equal(CompletionClaimBases.OperatorOverride, completed.CompletionClaim?.Basis);
        Assert.Equal("Concept outcome has no branch to merge.", completed.CompletionClaim?.Reason);
        Assert.NotNull(completed.CompletionClaim?.CurrentBriefVersion);
        Assert.Contains(deps.Timeline.ReadAll(completed.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.CompletionContentOverridden
            && entry.Details?.GetValueOrDefault("reason") == "Concept outcome has no branch to merge."
            && entry.Details?.ContainsKey("currentBriefVersion") == true
            && entry.Details?.ContainsKey("deliveryBriefVersion") == true);
    }

    /// <summary>
    /// AGT-2817 - the completion contract runs at the lane change, including
    /// the ones the acceptance rail never sees. AGT-2795 was dragged into the
    /// delivered lane while its attributed delivery had failed review and was
    /// never integrated; the rail's own guard
    /// (<c>ValidateIntegratedAcceptance</c>) only covers
    /// <c>5-human-review -> 6-completed</c>, so a drag from any other lane used
    /// to need no proof at all. Now the contract refuses it: the card stays
    /// where it was and records no claim.
    /// </summary>
    [Fact]
    public async Task OperatorMoveToCompleted_FromAnotherLane_IsRefusedByTheContract()
    {
        var deliverySha = PublishDelivery("never-integrated.txt", "abandoned\n");
        var deps = Build(deliverySha, backgroundIntegration: true, initialState: TaskStates.AutoReview);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "origin/develop").Code);

        var refused = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Human("operator"));

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("not contained in develop", refused.Message ?? "", StringComparison.Ordinal);
        Assert.Contains("written reason", refused.Message ?? "", StringComparison.Ordinal);
        var stillInReview = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillInReview);
        Assert.Equal(TaskStates.AutoReview, stillInReview!.State);
        Assert.Null(stillInReview.CompletionClaim);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ConceptWithoutContentVerdict_CannotComplete()
    {
        var deliverySha = PublishDelivery("concept-review.txt", "dossier\n");
        var deps = Build(deliverySha, backgroundIntegration: true, mode: TaskModes.Concept, seedContent: false);
        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Contains("no content verdict", outcome.Message);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task DeliveryForOlderBrief_CannotComplete()
    {
        var deliverySha = PublishDelivery("older-brief.txt", "old result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1", seedContent: false);
        BriefVersionStore.Record(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath, "brief v2");
        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Contains("delivered against brief", outcome.Message);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Contains(deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath),
            entry => entry.Kind == TimelineEventKinds.CompletionContentRefused
                && entry.Details?.GetValueOrDefault("code") == "completion-content-gap"
                && entry.Details?.GetValueOrDefault("text") == outcome.Message);
    }

    [Fact]
    public async Task ChangedBrief_RequestsOnlyContentReviewForTheSameDeliveryRun()
    {
        var deliverySha = PublishDelivery("content-review.txt", "delivered result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1");
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        BriefVersionStore.Record(card.FolderPath, "brief v2");
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;

        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _tempDir,
                    ["WatchPaths:0:Name"] = Project,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _repo,
                    ["WatchPaths:0:RepositoryPath"] = _repo,
                    ["DeliveryChain:Guarded"] = "false",
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ProjectSettingsService>();
                services.AddSingleton(deps.Settings);
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(deps.Authority);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var response = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/content-review?watchPath={Uri.EscapeDataString(_watchPath)}", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(review);
        Assert.Equal(run.AttemptId, review.SourceRunAttemptId);
        Assert.Equal(new[] { "requirement-fit" }, review.Subject.Plan!.RequiredAspects);
        Assert.All(review.Subject.Plan.Commands, command => Assert.Equal("requirement-fit", command.Aspect));
        Assert.Equal(TaskStates.AutoReview, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)!.State);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(
                factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!.FolderPath),
            row => row.Kind == TimelineEventKinds.ContentReviewRequested);
    }

    [Fact]
    public async Task FullScopeReview_RequestsEveryAspectAgainForTheSameDeliveryRun()
    {
        // AGT-3845: a card a non-Stable review host graded offers a fresh
        // review on the current build, not only the brief-fit aspect.
        var deliverySha = PublishDelivery("release-review.txt", "delivered result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1");
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;

        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _tempDir,
                    ["WatchPaths:0:Name"] = Project,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _repo,
                    ["WatchPaths:0:RepositoryPath"] = _repo,
                    ["DeliveryChain:Guarded"] = "false",
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ProjectSettingsService>();
                services.AddSingleton(deps.Settings);
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(deps.Authority);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var response = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/content-review?scope=full&watchPath={Uri.EscapeDataString(_watchPath)}", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(review);
        Assert.Equal(run.AttemptId, review.SourceRunAttemptId);
        Assert.Contains(review.Subject.Plan!.Commands, command => command.Aspect != "requirement-fit");
        Assert.Null(review.Subject.Plan.VerifyReuseFromAttemptIds);
        Assert.Equal(TaskStates.AutoReview, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)!.State);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(
                factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!.FolderPath),
            row => row.Kind == TimelineEventKinds.ContentReviewRequested
                && row.Details?.GetValueOrDefault("scope") == "full");
    }

    /// <summary>
    /// Automated moves use the same completion contract and cannot land
    /// without a claim, even when the legacy delivery guard is disabled.
    /// </summary>
    [Fact]
    public async Task AutomatedMoveToCompleted_WithUnintegratedDelivery_IsRefusedWithoutClaim()
    {
        var deliverySha = PublishDelivery("automated.txt", "runner path\n");
        var deps = Build(deliverySha, backgroundIntegration: true, initialState: TaskStates.AutoReview);

        var outcome = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Orchestrator);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        var stillInReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, stillInReview.State);
        Assert.Null(stillInReview.CompletionClaim);
    }

    /// <summary>
    /// AGT-2817 - an override is a claim the card carries and shows, so the
    /// boundary refuses it without a written reason before the transition runs.
    /// The identical request with a reason is accepted, which is what makes the
    /// missing reason - and not the lane or the delivery - the cause of the 400.
    /// </summary>
    [Fact]
    public async Task OperatorOverrideWithoutWrittenReason_IsRefusedAtTheHttpBoundary()
    {
        var deliverySha = PublishDelivery("override-boundary.txt", "abandoned\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1", seedContent: false);
        BriefVersionStore.Record(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath, "brief v2");

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                        ["DeliveryChain:Guarded"] = "false",
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<ProjectSettingsService>();
                    services.AddSingleton(deps.Settings);
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(deps.Authority);
                });
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var route = $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}";

        // Both HTTP move verbs must reach the shared content gate.
        foreach (var (verb, url) in new[]
        {
            (HttpMethod.Post, route),
            (HttpMethod.Put, $"/api/tasks/{Slug}/state?watchPath={Uri.EscapeDataString(_watchPath)}"),
        })
        {
            using var request = new HttpRequestMessage(verb, url)
            {
                Content = JsonContent.Create(new { targetState = TaskStates.Completed }),
            };
            using var refusedContent = await client.SendAsync(request).WaitAsync(AsyncTestDeadline);
            Assert.Equal(HttpStatusCode.Conflict, refusedContent.StatusCode);
            var body = await refusedContent.Content.ReadAsStringAsync();
            Assert.Contains("no content verdict", body);
            Assert.Contains("delivered against brief", body);
        }

        foreach (var unusable in new object[]
        {
            new { targetState = TaskStates.Completed, operatorOverride = true },
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "   " },
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "no" },
        })
        {
            using var refused = await client.PostAsJsonAsync(route, unusable).WaitAsync(AsyncTestDeadline);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Contains(
                "needs a written reason",
                body.RootElement.GetProperty("error").GetString() ?? "",
                StringComparison.Ordinal);
        }

        var untouched = factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath);
        Assert.NotNull(untouched);
        Assert.Equal(TaskStates.HumanReview, untouched!.State);
        Assert.Null(untouched.CompletionClaim);

        using var accepted = await client.PostAsJsonAsync(
            route,
            new
            {
                targetState = TaskStates.Completed,
                operatorOverride = true,
                reason = "Delivery failed review and was abandoned; closing the card.",
            }).WaitAsync(AsyncTestDeadline);

        Assert.NotEqual(HttpStatusCode.BadRequest, accepted.StatusCode);
        var claim = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)?.CompletionClaim;
        Assert.NotNull(claim);
        Assert.Equal(CompletionClaimBases.OperatorOverride, claim!.Basis);
        Assert.Equal("Delivery failed review and was abandoned; closing the card.", claim.Reason);

        using var report = await client.GetAsync(
            "/api/projects/Fixture/completed-lane/content-review-gaps").WaitAsync(AsyncTestDeadline);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using var inventory = JsonDocument.Parse(await report.Content.ReadAsStringAsync());
        Assert.Equal(1, inventory.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(TaskKey, inventory.RootElement.GetProperty("rows")[0]
            .GetProperty("taskKey").GetString());
        Assert.Equal(TaskStates.Completed,
            factory.Services.GetRequiredService<TaskScannerService>()
                .FindJob(Slug, _watchPath)!.State);
    }
}
