using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static AgentStudio.Tests.DecisionDeskActionTests;

namespace AgentStudio.Tests;

public sealed class DecisionDeskGapTransferTests : IDisposable
{
    private const string Work = "Measure warm-cache restores and publish the raw samples.";
    private const string Criterion = "Publish 30 samples and report the median and p95 in milliseconds.";
    private const string Summary = "The report omits warm-cache restore timings.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };
    private readonly DecisionDeskActionTests _fixture = new();

    [Fact]
    public async Task Concurrent_confirmations_create_one_card_with_reciprocal_evidence_and_an_applied_receipt()
    {
        WriteConcern();
        string childKey;
        string receiptId;
        using (var host = _fixture.Build())
        using (var client = Client(host))
        {
            var detail = await Detail(client);
            var first = Send(client, detail, "gap-first");
            var second = Send(client, detail, "gap-second");
            var responses = await Task.WhenAll(first, second);
            var applied = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            var receipt = await Receipt(Task.FromResult(applied), HttpStatusCode.OK);
            foreach (var response in responses) response.Dispose();
            Assert.Equal("applied", receipt.Status);
            Assert.Equal(Reason, receipt.Intent.Reason);
            Assert.NotNull(receipt.Gap);
            Assert.Contains(receipt.Gap.TargetKey, receipt.Gap.Link.Href);
            Assert.Equal(TaskStates.Completed, Find(host, Key).State);
            var child = Assert.Single(Scanner(host).ScanWatchPathRaw(_fixture.Store), task => task.Id != Key);
            Assert.Equal(receipt.Gap.TargetKey, child.Key);
            Assert.Contains(Criterion, File.ReadAllText(Path.Combine(child.FolderPath, "prompt.md")));
            CardBriefAssert.HasSummaryAndSections(child);
            childKey = receipt.Gap.TargetKey;
            receiptId = receipt.Id;
        }

        using var restarted = _fixture.Build();
        using var reader = Client(restarted);
        await AssertLinks(reader, Key, childKey);
        var persisted = await reader.GetFromJsonAsync<DecisionDeskReceipt>(
            $"/api/operator/attention/{Project}/receipts/{receiptId}");
        Assert.Equal("applied", persisted?.Status);
        Assert.Equal(childKey, persisted?.Gap?.TargetKey);
        Assert.NotNull(persisted?.DecisionId);
        var cost = await reader.GetFromJsonAsync<StudioDecisionCost>($"/api/decision-records/{persisted.DecisionId}/cost");
        var consequence = Assert.Single(cost!.Consequences.Items);
        Assert.Equal(("card", childKey), (consequence.Kind, consequence.Id));
    }

    [Fact]
    public async Task Two_source_cards_can_move_their_findings_to_one_existing_follow_up()
    {
        const string second = "ALPHA-2";
        WriteConcern();
        WriteConcern(second);
        using var host = _fixture.Build();
        using var client = Client(host);
        var target = CreateTarget(host);
        foreach (var key in new[] { Key, second })
        {
            var detail = await Detail(client, key);
            Assert.Contains(detail.Delivery!.GapTransfer!.Targets, candidate => candidate.Key == target.Key);
            var receipt = await Receipt(Send(client, detail, key, target: target), HttpStatusCode.OK);
            Assert.Equal(target.Key, receipt.Gap!.TargetKey);
        }

        using var reader = Client(host);
        await AssertLinks(reader, Key, target.Key!);
        await AssertLinks(reader, second, target.Key!);
        Assert.Equal(2, ReviewEvidenceLog.ReadLatestPerId(target.FolderPath).Count(row => row.SourceTaskKey is not null));
    }

    [Fact]
    public async Task Same_attempt_settlement_with_the_exact_finding_reuses_its_follow_up()
    {
        WriteConcern();
        using var host = _fixture.Build();
        using var client = Client(host);
        var target = CreateTarget(host, $"## tests: {Summary}\n");
        var detail = await Detail(client);
        var finding = Assert.Single(detail.Delivery!.GapTransfer!.Findings);
        ReviewRoundBudgetStore.Record(_fixture.Card, new([]), new(finding.ReviewAttemptId, [], []));
        ReviewRoundBudgetStore.MarkFollowUp(_fixture.Card, finding.ReviewAttemptId, target.Key!);

        detail = await Detail(client);
        Assert.Equal(target.Key, Assert.Single(detail.Delivery!.GapTransfer!.Findings).Target?.Key);
        var held = await Receipt(Send(client, detail, "replace-settlement"), HttpStatusCode.Conflict);
        Assert.Null(held.Gap);
        var applied = await Receipt(Send(client, detail, "reuse-settlement", target: target), HttpStatusCode.OK);
        Assert.Equal(target.Key, applied.Gap?.TargetKey);
        Assert.False(applied.Gap?.Created);
        Assert.Equal(2, Scanner(host).ScanWatchPathRaw(_fixture.Store).Count);
    }

    [Fact]
    public async Task Existing_child_is_recovered_after_interruption_before_reciprocal_links()
    {
        WriteConcern();
        using var host = _fixture.Build();
        using var client = Client(host);
        var detail = await Detail(client);
        var finding = Assert.Single(detail.Delivery!.GapTransfer!.Findings);
        var createdId = "review-gap-" + finding.Id["desk-gap:".Length..];
        var obligation = new ReviewGapObligation(createdId, "Warm-cache timings", Work, Criterion, Reason);
        ReviewEvidenceLog.Append(_fixture.Card, new ReviewEvidenceEntry
        {
            Id = finding.Id, Title = "Open review gap", Body = Summary + "\n" + Work + "\n" + Criterion,
            GapObligation = obligation,
        });
        var id = host.Services.GetRequiredService<TaskMutationService>().CreateReviewGapFollowUp(
            TaskReviewEvidenceEndpoints.FollowupRequest(Find(host, Key), obligation.TargetTitle,
                Summary + "\n" + Criterion, TaskStates.Preparation) with { Id = createdId, CreationSource = "decision-desk-gap" });
        Assert.Equal(createdId, id);
        var child = Find(host, id!);

        detail = await Detail(client);
        var receipt = await Receipt(Send(client, detail, "recovered", target: child), HttpStatusCode.OK);
        Assert.Equal(child.Key, receipt.Gap!.TargetKey);
        Assert.Equal(2, Scanner(host).ScanWatchPathRaw(_fixture.Store).Count);
        await AssertLinks(client, Key, child.Key!);
    }

    [Fact]
    public async Task Link_failure_holds_the_parent_and_retry_reuses_the_reserved_card()
    {
        WriteConcern();
        using var host = _fixture.Build();
        using var client = Client(host);
        var target = CreateTarget(host);
        var targetLog = Path.Combine(target.FolderPath, "results", "review-evidence.jsonl");
        Directory.CreateDirectory(targetLog);
        var detail = await Detail(client);
        var failed = await Receipt(Send(client, detail, "broken", target: target), HttpStatusCode.InternalServerError);
        Assert.Null(failed.Effect);
        Assert.Equal(TaskStates.HumanReview, Find(host, Key).State);

        Directory.Delete(targetLog);
        detail = await Detail(client);
        var applied = await Receipt(Send(client, detail, "fixed", target: target), HttpStatusCode.OK);
        Assert.Equal(target.Key, applied.Gap?.TargetKey);
        await AssertLinks(client, Key, target.Key!);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Missing_publication_proof_keeps_the_linked_child_and_retry_uses_the_same_key()
    {
        var sha = _fixture.Publish();
        WriteConcern(sha: sha);
        using var host = _fixture.Build(guarded: true);
        SetVerification(host, sha, covered: false);
        using var client = Client(host);
        var detail = await Detail(client);
        var held = await Receipt(Send(client, detail, "held", approval: true), HttpStatusCode.Conflict);
        Assert.Equal("refused", held.Status);
        Assert.Equal("publication-verification-required", held.Failure?.GetProperty("error").GetString());
        Assert.Null(held.Effect);
        Assert.NotNull(held.Gap);
        await AssertLinks(client, Key, held.Gap.TargetKey);
        Assert.Equal(TaskStates.HumanReview, Find(host, Key).State);

        SetVerification(host, sha, covered: true);
        detail = await Detail(client);
        var applied = await Receipt(Send(client, detail, "retry", target: Find(host, held.Gap.TargetKey),
            approval: true), HttpStatusCode.OK);
        Assert.Equal(held.Gap.TargetKey, applied.Gap?.TargetKey);
    }

    [Fact]
    public async Task A_different_finding_stale_result_and_inaccessible_target_cannot_close_the_parent()
    {
        WriteConcern();
        using var host = _fixture.Build();
        using var client = Client(host);
        var detail = await Detail(client);
        var wrong = await Receipt(Send(client, detail, "wrong", finding: "desk-gap:different"),
            HttpStatusCode.PreconditionFailed);
        Assert.Null(wrong.Gap);
        var inaccessible = await Receipt(Send(client, detail, "inaccessible", target: new TaskInfo
        {
            Key = "BETA-1", Title = "Foreign follow-up", State = TaskStates.Preparation,
        }), HttpStatusCode.Conflict);
        Assert.Null(inaccessible.Gap);

        var result = ReportDeliverable.ResearchReportFile(_fixture.Card);
        File.WriteAllText(result, File.ReadAllText(result).Replace("Restore measurements", "Changed measurements"));
        // Size and task metadata stay constant. The finding is tied to the reviewed bytes.
        var stale = await Receipt(Send(client, detail, "stale"), HttpStatusCode.PreconditionFailed);
        Assert.Null(stale.Gap);
        Assert.Equal(TaskStates.HumanReview, Find(host, Key).State);
        Assert.Single(Scanner(host).ScanWatchPathRaw(_fixture.Store));
    }

    [Fact]
    public async Task Requirement_fit_requires_the_explicit_override_command()
    {
        WriteConcern(requirementFit: true);
        using var host = _fixture.Build();
        using var client = Client(host);
        var detail = await Detail(client);
        Assert.True(Assert.Single(detail.Delivery!.GapTransfer!.Findings).RequiresOverride);
        var refused = await Receipt(Send(client, detail, "ordinary"), HttpStatusCode.PreconditionFailed);
        Assert.Null(refused.Gap);
        Assert.Equal(TaskStates.HumanReview, Find(host, Key).State);
        var applied = await Receipt(Send(client, detail, "explicit", approval: true), HttpStatusCode.OK);
        Assert.Equal("applied", applied.Status);
    }

    private void WriteConcern(string key = Key, bool requirementFit = false, string? sha = null)
    {
        _fixture.WriteCard(mode: sha is null ? TaskModes.Research : TaskModes.Coding,
            content: requirementFit || sha is not null ? "concerns" : "pass", sha: sha, key: key);
        TaskStorageLayout.TryParseKeyNumber(key, out var number);
        var folder = TaskStorageLayout.JobDir(_fixture.Store, number, key);
        if (!requirementFit && sha is null)
            File.WriteAllText(Path.Combine(folder, "aspect-tests.json"), JsonSerializer.Serialize(new
            {
                aspect = "tests", status = "concerns", summary = Summary,
                createdAt = _fixture.FixtureTime,
            }, Json));
    }

    private TaskInfo CreateTarget(WebApplicationFactory<Program> host, string? prompt = null)
    {
        var id = host.Services.GetRequiredService<TaskMutationService>().CreateJob(new CreateTaskRequest
        {
            WatchPath = _fixture.Store, Title = "Measure cache restores", TargetState = TaskStates.Preparation, PromptMarkdown = prompt,
        });
        return Find(host, id!);
    }

    private static TaskScannerService Scanner(WebApplicationFactory<Program> host)
        => host.Services.GetRequiredService<TaskScannerService>();

    private TaskInfo Find(WebApplicationFactory<Program> host, string key) => Scanner(host).FindJob(key, _fixture.Store)!;

    private static async Task<DecisionDeskDetail> Detail(HttpClient client, string key = Key)
    {
        var attention = await client.GetFromJsonAsync<OperatorAttentionResponse>("/api/operator/attention");
        var occurrence = Assert.Single(attention!.Items, item => item.CardKey == key).Id;
        using var response = await client.PostAsJsonAsync("/api/operator/attention/detail",
            new DecisionDeskQuery(occurrence, "card", key, Project));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var detail = (await response.Content.ReadFromJsonAsync<DecisionDeskDetail>(Json))!;
        Assert.NotNull(detail.Delivery?.GapTransfer);
        return detail;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, DecisionDeskDetail detail, string requestKey,
        string? finding = null, TaskInfo? target = null, bool approval = false)
    {
        var action = approval ? DecisionDeskActionEndpoints.OverrideGap : DecisionDeskActionEndpoints.MoveGap;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/operator/attention/{Project}/cards/{detail.SubjectKey}/{action}")
        {
            Content = JsonContent.Create(new DecisionDeskActionRequest(detail.OccurrenceId, detail.Revision, Reason, requestKey,
                Gap: new(finding ?? Assert.Single(detail.Delivery!.GapTransfer!.Findings).Id, target?.Key,
                    target?.State ?? TaskStates.Preparation, target?.Title ?? "Warm-cache timings", Work, Criterion))),
        };
        request.Headers.TryAddWithoutValidation("If-Match", detail.Delivery!.CardRevision);
        return await client.SendAsync(request);
    }

    private static async Task AssertLinks(HttpClient client, string source, string target)
    {
        var parent = await client.GetFromJsonAsync<TaskDetail>($"/api/tasks/{source}?project={Project}", Json);
        var child = await client.GetFromJsonAsync<TaskDetail>($"/api/tasks/{target}?project={Project}", Json);
        var outgoing = Assert.Single(parent!.ReviewEvidence, row => row.FollowupJobId == target);
        var incoming = Assert.Single(child!.ReviewEvidence, row => row.SourceTaskKey == source);
        Assert.Equal(outgoing.Id, incoming.Id);
        Assert.Equal(outgoing.Body, incoming.Body);
        Assert.Equal(Criterion, outgoing.GapObligation?.Criterion);
        Assert.Equal(Reason, outgoing.GapObligation?.Reason);
    }

    public void Dispose() => _fixture.Dispose();
}
