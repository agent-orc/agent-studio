using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.TestSupport;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The write half of the Workbench Decision gate (AGT-2375). The decision must land in
/// the Workbench's own <c>workbench.json</c> - that file, not a
/// <c>.meta.json</c> sidecar, is what the catalogue and the Wiki read.
/// </summary>
public sealed class WorkbenchDecisionServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "workbench-decision-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));

    public WorkbenchDecisionServiceTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Theory]
    [InlineData("old-head", "same-fingerprint", "new-head", "same-fingerprint", null)]
    [InlineData("same-head", "old-fingerprint", "same-head", "new-fingerprint", "content changed")]
    [InlineData("old-head", null, "new-head", "same-fingerprint", "revision changed")]
    [InlineData(null, null, "new-head", "same-fingerprint", "must name")]
    public void StalenessPolicy_IsFileScopedWhenFingerprintIsAvailable(
        string? expectedRevision,
        string? expectedFingerprint,
        string? currentRevision,
        string? currentFingerprint,
        string? errorFragment)
    {
        var error = WorkbenchDecisionContracts.StalenessError(
            expectedRevision, expectedFingerprint, currentRevision, currentFingerprint);

        if (errorFragment == null) Assert.Null(error);
        else Assert.Contains(errorFragment, error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prepare_RejectsAnIncompleteFeatureDraftWithoutTouchingTheDescriptor()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var before = File.ReadAllText(Descriptor("routing-policy"));

        var result = decisions.Prepare("Project", "routing-policy", new PrepareWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-prepare-1",
            Outcome = "feature-spawn",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
            Task = new WorkbenchTaskDraft { Title = "Implement it", Goal = "" },
        });

        Assert.False(result.Success);
        Assert.Equal("validation", result.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Descriptor("routing-policy")));
    }

    [Fact]
    public void Prepare_ValidatesAgainstTheCurrentFingerprintWithoutWriting()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = decisions.Prepare("Project", "routing-policy", FeaturePrepare(fingerprint));

        Assert.True(result.Success);
        Assert.Equal("prepared", result.DecisionStage);
        Assert.Equal(fingerprint, result.Fingerprint);
        Assert.Equal("Implement the routing policy", result.TaskDraft!.Title);
        Assert.Null(catalogue.List("Project", includeHistory: true)!.Items.Single().Decision);
    }

    [Fact]
    public void RecordOneChoice_LeavesTheOtherOpenAndLaterFeatureDecisionCreatesOneCard()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var first = catalogue.Read("Project", "routing-policy")!;
        var responses = new List<WorkbenchDecisionResponse>
        {
            new() { DecisionId = "route", Kind = "single", SelectedOptionIds = ["direct"] },
            new() { DecisionId = "proof", Kind = "single", SelectedOptionIds = [] },
        };
        var recorded = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "record-one-choice", Outcome = "record-only", Actor = "Robert",
            ExpectedFingerprint = first.Fingerprint, Responses = responses, Confirmed = true,
        });
        Assert.True(recorded.Success, recorded.Error);
        var open = catalogue.Read("Project", "routing-policy")!;
        Assert.Equal("active", open.Workbench.Status);
        Assert.Equal("review-requested", open.Workbench.LifecycleState);
        Assert.Null(open.Workbench.Decision);
        Assert.Equal(2, open.Workbench.RecordedResponses.Count);
        Assert.Empty(open.Workbench.RecordedResponses[1].SelectedOptionIds);

        responses[1] = responses[1] with { SelectedOptionIds = ["receipt"] };
        var feature = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "feature-after-record", Outcome = "feature-spawn", Actor = "Robert",
            ExpectedFingerprint = open.Fingerprint, Responses = responses,
            Task = FeaturePrepare(open.Fingerprint).Task,
            SpawnedTaskKeys = ["AGT-42"], Confirmed = true,
        });
        Assert.True(feature.Success, feature.Error);
        var settled = catalogue.Read("Project", "routing-policy")!;
        Assert.Equal("decided", settled.Workbench.Status);
        Assert.Equal(["AGT-42"], settled.Workbench.Decision!.SpawnedTaskKeys);
        Assert.Equal(2, settled.Workbench.Decision.Responses.Count);
        Assert.Equal(["AGT-42"], settled.Workbench.SourceTaskKeys.Where(key => key == "AGT-42"));
    }

    [Fact]
    public void SaveAnswers_RecordsCompleteAnswersWithNotesWithoutSettlingTheDossier()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var first = catalogue.Read("Project", "routing-policy")!;
        var responses = new List<WorkbenchDecisionResponse>
        {
            new() { DecisionId = "route", Kind = "single", SelectedOptionIds = ["direct"] },
            new() { DecisionId = "proof", Kind = "single", SelectedOptionIds = ["receipt"],
                Comment = "Unsure here; I want a Dossier that explains this first." },
        };

        // A fully answered Dossier is saved without starting a card (AGT-3875).
        var saved = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "save-all-answers", Outcome = "record-only", Actor = "Robert",
            ExpectedFingerprint = first.Fingerprint, Responses = responses, Confirmed = true,
        });

        Assert.True(saved.Success, saved.Error);
        var open = catalogue.Read("Project", "routing-policy")!;
        Assert.Null(open.Workbench.Decision);
        Assert.Equal("review-requested", open.Workbench.LifecycleState);
        Assert.Equal(["direct"], open.Workbench.RecordedResponses[0].SelectedOptionIds);
        Assert.Equal("Unsure here; I want a Dossier that explains this first.",
            open.Workbench.RecordedResponses[1].Comment);

        // A note alone is worth saving, and a later save replaces the earlier one.
        var noteOnly = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "save-note-only", Outcome = "record-only", Actor = "Robert",
            ExpectedFingerprint = open.Fingerprint, Confirmed = true,
            Responses =
            [
                new() { DecisionId = "route", Kind = "single", SelectedOptionIds = [], Comment = "Ask the team." },
                new() { DecisionId = "proof", Kind = "single", SelectedOptionIds = [] },
            ],
        });

        Assert.True(noteOnly.Success, noteOnly.Error);
        var replaced = catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses;
        Assert.Equal("Ask the team.", replaced[0].Comment);
        Assert.Empty(replaced[1].SelectedOptionIds);
    }

    [Fact]
    public void SaveAnswers_KeepsAnOwnAnswer_AlsoWhenAnOlderClientSendsItBack()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        WorkbenchDecisionResult Save(string operation, params WorkbenchDecisionResponse[] responses) =>
            decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
            {
                OperationId = operation, Outcome = "record-only", Actor = "Robert", Confirmed = true,
                ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint, Responses = [.. responses],
            });
        List<WorkbenchDecisionResponse> Saved() => catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses;
        var own = new WorkbenchDecisionResponse { DecisionId = "route", Kind = "single", Comment = "Ask the vendor first.", OwnAnswer = true };

        var saved = Save("save-own-answer", own);

        Assert.True(saved.Success, saved.Error);
        Assert.Equal((true, "Ask the vendor first."), (Saved()[0].OwnAnswer, Saved()[0].Comment));
        Assert.Empty(Saved()[0].SelectedOptionIds);
        Assert.Equal(["route"], saved.Recorded!.Changed);

        // An older client sends every saved answer again and does not know the mark.
        var proof = new WorkbenchDecisionResponse { DecisionId = "proof", Kind = "single", SelectedOptionIds = ["receipt"] };
        var older = Save("save-other-answer", own with { OwnAnswer = false }, proof);
        Assert.True(older.Success, older.Error);
        Assert.Equal(["proof"], older.Recorded!.Changed);
        Assert.True(Saved()[0].OwnAnswer);

        // Another text is a plain note again.
        Assert.True(Save("save-note", own with { OwnAnswer = false, Comment = "Not sure." }, proof).Success);
        Assert.False(Saved()[0].OwnAnswer);
    }

    [Theory]
    [InlineData("confirm", null, "Not like this.", "takes no own answer")]
    [InlineData("single", "direct", "Not like this.", "not both")]
    [InlineData("single", null, " ", "needs the text")]
    public void AnOwnAnswer_IsRefused_WhereTheDecisionTakesNone(string kind, string? option, string text, string error)
    {
        var refused = WorkbenchDecisionContracts.ValidateResponses(
            [new() { DecisionId = "route", Kind = kind, SelectedOptionIds = option is null ? [] : [option], Comment = text, OwnAnswer = true }],
            allowPartial: true);

        Assert.Contains(error, refused);
    }

    [Fact]
    public void SaveAnswers_RefusesAnEmptyAnswerSet()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var first = catalogue.Read("Project", "routing-policy")!;

        var refused = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "save-nothing", Outcome = "record-only", Actor = "Robert",
            ExpectedFingerprint = first.Fingerprint, Confirmed = true,
            Responses = [new() { DecisionId = "route", Kind = "single", SelectedOptionIds = [], Comment = " " }],
        });

        Assert.False(refused.Success);
        Assert.Contains("write a note", refused.Error);
    }

    [Fact]
    public void Comment_AddedParagraphIsStoredWithNameAndTimeBelowTheEarlierText()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);

        _clock.Advance(TimeSpan.FromHours(3));
        var added = Record(catalogue, decisions, "second-save", "Ada", Answer("route", "direct",
            "It is the shortest way.\n\nThe price changed, still direct.") with
            { CommentEntries = [new("Invented by the caller", "Mallory", "2020-01-01T00:00:00Z")] });

        Assert.True(added.Success, added.Error);
        var stored = Assert.Single(catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses);
        Assert.Equal("It is the shortest way.\n\nThe price changed, still direct.", stored.Comment);
        Assert.Equal<WorkbenchDecisionComment>(
            [new("It is the shortest way.", "Robert", "2026-11-02T09:00:00Z"), new("The price changed, still direct.", "Ada", "2026-11-02T12:00:00Z")],
            stored.CommentEntries!);
    }

    [Theory]
    [InlineData("It is the longest way.")]
    [InlineData("It is the shortest")]
    [InlineData("It is the shortest way.No.")]
    public void Comment_RequestThatChangesTheEarlierTextIsRefused(string changed)
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);

        var refused = Record(catalogue, decisions, "second-save", "Robert", Answer("route", "queue", changed));

        Assert.False(refused.Success);
        Assert.Equal("validation", refused.ErrorCode);
        Assert.Contains("cannot be changed", refused.Error);
        var stored = Assert.Single(catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses);
        Assert.Equal(["direct"], stored.SelectedOptionIds);
        Assert.Equal("It is the shortest way.", stored.Comment);
    }

    [Fact]
    public void Comment_StaysWhenALaterRequestLeavesItOutOrDoesNotNameTheQuestion()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);

        Assert.True(Record(catalogue, decisions, "second-save", "Ada", Answer("route", "queue", null)).Success);
        Assert.True(Record(catalogue, decisions, "third-save", "Ada", Answer("proof", "receipt", null)).Success);

        var stored = catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses;
        var route = Assert.Single(stored, response => response.DecisionId == "route");
        Assert.Equal(["queue"], route.SelectedOptionIds);
        Assert.Equal("Robert", Assert.Single(route.CommentEntries!).By);
        Assert.Contains(stored, response => response.DecisionId == "proof");
    }

    [Fact]
    public void Comment_OfAnOlderReceiptIsReadWithThePersonAndTimeOfThatReceipt()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);
        var path = Path.Combine(_root, "docs", "workbenches", "routing-policy", "workbench.json");
        var descriptor = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var response in descriptor["decision"]!["responses"]!.AsArray())
            Assert.True(response!.AsObject().Remove("commentEntries"));
        File.WriteAllText(path, descriptor.ToJsonString());

        var stored = Assert.Single(catalogue.Read("Project", "routing-policy")!.Workbench.RecordedResponses);

        var entry = Assert.Single(stored.CommentEntries!);
        Assert.Equal(("It is the shortest way.", "Robert"), (entry.Text, entry.By));
        Assert.Equal((string?)descriptor["decision"]!["confirmedAt"], entry.At);
    }

    [Theory]
    [InlineData("\n\n")]
    [InlineData("\n")]
    public void Comment_RetryOfAnAddedParagraphDoesNotStoreItTwice(string separator)
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);
        var request = new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "second-save", Outcome = "record-only", Actor = "Ada", Confirmed = true,
            Responses = [Answer("route", "direct", $"It is the shortest way.{separator}Still direct.")],
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
        };
        Assert.True(decisions.Confirm("Project", "routing-policy", request).Success);

        // The answer to the first request was lost; the client starts again after a restart of the server.
        var (restarted, retrying) = Services();
        var retry = retrying.Confirm("Project", "routing-policy", request);

        Assert.True(retry.Success, retry.Error);
        Assert.True(retry.Idempotent);
        var stored = Assert.Single(restarted.Read("Project", "routing-policy")!.Workbench.RecordedResponses);
        Assert.Equal(["Robert", "Ada"], stored.CommentEntries!.Select(entry => entry.By));
    }

    [Fact]
    public void Comment_LeftOutOfASaveChangesNoAnswerAndTheRepeatIsTheSameSave()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", "It is the shortest way.")).Success);
        var request = new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "second-save", Outcome = "record-only", Actor = "Ada", Confirmed = true,
            Responses = [Answer("route", "direct", null), Answer("proof", "receipt", null)],
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
        };

        var saved = decisions.Confirm("Project", "routing-policy", request);
        var repeat = decisions.Confirm("Project", "routing-policy", request);

        Assert.True(saved.Success, saved.Error);
        Assert.Equal(["proof"], saved.Recorded!.Changed);
        Assert.Contains(saved.Recorded.Responses, response => response.Comment == "It is the shortest way.");
        Assert.True(repeat.Success, repeat.Error);
        Assert.True(repeat.Idempotent);
    }

    [Fact]
    public void Comment_ThatIsTooLongTogetherWithTheEarlierTextIsRefusedBeforeTheWrite()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var earlier = new string('a', 19_990);
        Assert.True(Record(catalogue, decisions, "first-save", "Robert", Answer("route", "direct", earlier)).Success);
        var before = File.ReadAllText(Descriptor("routing-policy"));

        // One line break is within the limit; the stored empty line between the paragraphs is not.
        var refused = Record(catalogue, decisions, "second-save", "Ada", Answer("route", "direct", $"{earlier}\n123456789"));

        Assert.Equal("validation", refused.ErrorCode);
        Assert.Contains("too long", refused.Error);
        Assert.Equal(before, File.ReadAllText(Descriptor("routing-policy")));
    }

    [Fact]
    public async Task Comment_RouteReturnsTheEntriesAndAnswersAChangeWithBadRequest()
    {
        WriteSchemaTwo("routing-policy");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        Task<HttpResponseMessage> Send(string operation, string comment) => http.PostAsJsonAsync(
            "/api/projects/Project/workbenches/routing-policy/decisions/confirm", new ConfirmWorkbenchDecisionRequest
            {
                OperationId = operation, Outcome = "record-only", Actor = "Robert", Confirmed = true,
                Responses = [Answer("route", "direct", comment)],
                ExpectedFingerprint = factory.Services.GetRequiredService<WorkbenchCatalogueService>()
                    .Read("Project", "routing-policy")!.Fingerprint,
            });

        using var saved = await Send("first-save", "It is the shortest way.");
        using var refused = await Send("second-save", "It is the longest way.");

        saved.EnsureSuccessStatusCode();
        var entry = JsonNode.Parse(await saved.Content.ReadAsStringAsync())!["responses"]![0]!["commentEntries"]![0]!;
        Assert.Equal(("It is the shortest way.", "Robert"), ((string?)entry["text"], (string?)entry["by"]));
        Assert.EndsWith("Z", (string?)entry["at"]);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("validation", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errorCode"]);
    }

    private static WorkbenchDecisionResponse Answer(string question, string option, string? comment) =>
        new() { DecisionId = question, Kind = "single", SelectedOptionIds = [option], Comment = comment };

    private static WorkbenchDecisionResult Record(WorkbenchCatalogueService catalogue, WorkbenchDecisionService decisions,
        string operation, string actor, params WorkbenchDecisionResponse[] responses) =>
        decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = operation, Outcome = "record-only", Actor = actor, Confirmed = true, Responses = [.. responses],
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
        });

    [Fact]
    public void Confirm_WritesTheDecisionIntoWorkbenchJsonWithLifecycleHistory()
    {
        WriteSchemaTwo("routing-policy");
        var notifier = new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance);
        WorkbenchDecisionRecordedEvent? recorded = null;
        notifier.DecisionRecorded += evt => recorded = evt;
        var (catalogue, decisions) = Services(notifier, out var records);
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-confirm-1",
            Outcome = "feature-spawn",
            Actor = "Robert",
            ExpectedFingerprint = fingerprint,
            Task = FeaturePrepare(fingerprint).Task,
            Responses =
            [
                new WorkbenchDecisionResponse
                {
                    DecisionId = "route",
                    Kind = "single",
                    SelectedOptionIds = ["direct"],
                    Comment = "Keep the boundary explicit.",
                },
            ],
            SpawnedTaskKeys = ["AGT-2527"],
            CliType = "codex",
            Model = "gpt-5.6-sol",
            ThinkingLevel = "high",
            Confirmed = true,
        });

        Assert.True(result.Success);
        Assert.Equal("succeeded", result.DecisionStage);

        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var descriptor = written.RootElement;
        Assert.Equal("decided", descriptor.GetProperty("lifecycleState").GetString());
        Assert.Equal("Robert", descriptor.GetProperty("editedBy").GetString());
        var history = descriptor.GetProperty("lifecycleHistory").EnumerateArray().ToList();
        Assert.Equal(2, history.Count);
        Assert.Equal("decided", history[^1].GetProperty("state").GetString());
        Assert.Contains("Implement the routing policy", history[^1].GetProperty("note").GetString());
        Assert.Equal("succeeded", descriptor.GetProperty("decision").GetProperty("state").GetString());
        Assert.Equal("route", descriptor.GetProperty("decision").GetProperty("responses")[0]
            .GetProperty("decisionId").GetString());
        Assert.Equal("AGT-2527", descriptor.GetProperty("relatedTaskKeys")[0].GetString());
        Assert.Equal("created-card", descriptor.GetProperty("decision").GetProperty("action").GetString());
        Assert.Equal("codex", descriptor.GetProperty("decision").GetProperty("cliType").GetString());
        Assert.Equal("gpt-5.6-sol", descriptor.GetProperty("decision").GetProperty("model").GetString());
        Assert.Equal("high", descriptor.GetProperty("decision").GetProperty("thinkingLevel").GetString());

        // The descriptor still validates, so the catalogue projects the decision.
        var item = catalogue.List("Project", includeHistory: true)!.Items.Single();
        Assert.Equal("decided", item.Status);
        Assert.Equal("succeeded", item.DecisionStage);
        Assert.Equal("direct", Assert.Single(item.Decision!.Responses).SelectedOptionIds.Single());
        Assert.Contains("AGT-2527", item.SourceTaskKeys);
        Assert.False(File.Exists(Descriptor("routing-policy") + ".meta.json"));
        var gate = Assert.Single(records.List("dossier", item.EntryPath, item.Decision.OperationId));
        Assert.Equal("feature-spawn", gate.Choice);
        Assert.Equal("gate", Assert.Single(gate.Places.DossierEntries).Kind);
        Assert.False(descriptor.GetProperty("decision").TryGetProperty("decisionId", out _));
        Assert.True(recorded.HasValue);
        Assert.Equal(new WorkbenchDecisionRecordedEvent(
            "Project", "routing-policy", "active", "decided"), recorded.Value);
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SavedDecisionUsesTheIntegrationLaneAndTheCheckoutFollowsDevelop(bool refuseFirstPush, bool localOnlyParent)
    {
        using var remote = new TempWorkspace("dossier-develop");
        SeedPublicationRepository(remote.Path);
        var (config, git, settings, log, follower, scanner, registry, leases) = PublicationServices(remote.Path);
        settings.SetAutoPushStrategy("Project", AutoPushStrategies.Never);
        var remoteBefore = Git("rev-parse", "HEAD").Trim();
        if (localOnlyParent)
        {
            File.WriteAllText(Path.Combine(_root, "local.txt"), "keep this in the checkout");
            Git("add", "local.txt");
            Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "Unpublished edit");
        }
        var queue = new WorkspaceArtifactPushQueue(config);
        var catalogue = new WorkbenchCatalogueService(scanner, registry, git);
        var decisions = new WorkbenchDecisionService(catalogue, git,
            repositoryMutations: new ManagedRepositoryMutationService(git, settings, queue, refLeases: leases,
                configuration: config));
        var before = Git("rev-parse", "HEAD").Trim();
        var result = decisions.Confirm("Project", "routing-policy",
            FeatureConfirm(catalogue.Read("Project", "routing-policy")!.Fingerprint, "AGT-42", null));
        Assert.True(result.Success, result.Error);
        var saved = Git("rev-parse", "HEAD").Trim();
        Assert.NotEqual(before, saved);
        Assert.Equal(remoteBefore, Git("--git-dir", remote.Path, "rev-parse", "develop").Trim());
        Assert.Equal(saved, Assert.Single(queue.PendingRequests()).Sha);

        // A restart uses the receipt, even when the channel notification is gone.
        var restarted = new WorkspaceArtifactPushQueue(config);
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings, refMutationLeases: leases);
        string? publishedDelivery = null;
        runner.Published += _ => publishedDelivery = Git("--git-dir", remote.Path, "rev-parse",
            $"refs/heads/{GitService.DossierDeliveryBranch(saved)}").Trim();
        using var worker = new WorkspaceArtifactPushWorker(restarted, NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config, git: git, refLeases: leases, integration: runner, settings: settings, checkoutFollower: follower);
        var recovered = Assert.Single(restarted.PendingRequests());
        if (refuseFirstPush)
        {
            var lockFile = Path.Combine(remote.Path, "refs", "heads", "develop.lock");
            File.WriteAllText(lockFile, "");
            try
            {
                Assert.False(await worker.ProcessAsync(recovered, CancellationToken.None));
                Assert.Equal(recovered, Assert.Single(restarted.PendingRequests()));
                Assert.Equal(remoteBefore, Git("--git-dir", remote.Path, "rev-parse", "develop").Trim());
                Assert.Equal(saved, Git("rev-parse", "HEAD").Trim());
                Assert.Equal(saved, Git("--git-dir", remote.Path, "rev-parse",
                    $"refs/heads/{GitService.DossierDeliveryBranch(saved)}").Trim());
            }
            finally { File.Delete(lockFile); }
            // AGT-5338: a failed publication waits for origin to advance.
            Assert.False(await worker.ProcessAsync(recovered, CancellationToken.None));
            Assert.Equal(recovered, Assert.Single(restarted.PendingRequests()));
            var advanced = Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit-tree", remoteBefore + "^{tree}", "-p", remoteBefore, "-m", "Advance origin").Trim();
            Git("push", "origin", $"{advanced}:develop");
        }
        var pushed = await worker.ProcessAsync(recovered, CancellationToken.None);
        Assert.True(pushed, log.Read(restarted.IntegrationFolder(recovered))?.Steps
            .FirstOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId)?.Reason);
        Assert.Empty(restarted.PendingRequests());
        var published = Git("--git-dir", remote.Path, "rev-parse", "develop").Trim();
        Assert.NotEqual(remoteBefore, published);
        Assert.NotNull(publishedDelivery);
        if (localOnlyParent)
        {
            Assert.NotEqual(saved, publishedDelivery);
            Assert.Equal(saved, Git("rev-parse", "HEAD").Trim());
            Assert.Equal("", Git("--git-dir", remote.Path, "ls-tree", "develop", "--", "local.txt").Trim());
        }
        else
        {
            Assert.Equal(saved, publishedDelivery);
            Assert.Equal(published, Git("rev-parse", "HEAD").Trim());
        }
        Assert.Equal(published, Git("rev-parse", GitService.IntegrationLaneRef("develop")).Trim());
        var remoteContent = Git("--git-dir", remote.Path, "show", "develop:docs/workbenches/routing-policy/workbench.json");
        using var publishedDecision = JsonDocument.Parse(remoteContent);
        Assert.Equal("workbench-ui-confirm-card",
            publishedDecision.RootElement.GetProperty("decision").GetProperty("operationId").GetString());
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task CheckoutSweepReportsDivergenceAndMovesOnceTheLocalPatchIsPublished()
    {
        using var remote = new TempWorkspace("dossier-checkout");
        SeedPublicationRepository(remote.Path);
        var (_, git, _, _, follower, _, _, _) = PublicationServices(remote.Path);
        var baseline = Git("rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(_root, "local.txt"), "local-only");
        Git("add", "local.txt");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "Local edit");
        var local = Git("rev-parse", "HEAD").Trim();
        var committedAt = new DateTimeOffset(git.GetTipCommitDateUtc(_root, local)!.Value);
        Assert.Null(git.FollowObservedServerCheckout("Project", _root, "develop", null, true, committedAt.AddHours(1)));
        Assert.Equal(1, git.FollowObservedServerCheckout("Project", _root, "develop", null, true,
            committedAt.AddHours(1).AddSeconds(1))?.LocalCommits);
        Git("switch", "-qc", "publisher", baseline);
        File.WriteAllText(Path.Combine(_root, "remote.txt"), "published");
        Git("add", "remote.txt");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "Remote edit");
        Git("push", "origin", "publisher:develop");
        Git("switch", "-q", "develop");

        var ct = CancellationToken.None;
        await follower.SweepAsync(ct);

        var warning = Assert.Single(follower.Warnings());
        Assert.Equal(_root, warning.Repository);
        Assert.Equal(1, warning.LocalCommits);
        Assert.NotNull(warning.OldestLocalCommit);
        var fact = Assert.Single(new OperatorServerCheckoutFactSource(follower).Collect(warning.ObservedAt.UtcDateTime));
        Assert.Equal(OperatorDecisionTypes.ServerCheckoutBehind, fact.Type);
        Assert.False(Assert.Single(OperatorAttention.Project([fact], OperatorDecisionReader.Everything).Items).IsDecision);
        Assert.Contains("Local commits: 1.", fact.Reason);
        Assert.Contains("minutes", fact.Reason);
        Assert.Equal(local, Git("rev-parse", "HEAD").Trim());

        // Another publisher applies the same patch under a different SHA.
        Git("switch", "-q", "publisher");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "cherry-pick", local);
        Git("push", "origin", "publisher:develop");
        Git("switch", "-q", "develop");
        await follower.SweepAsync(ct);

        Assert.Empty(follower.Warnings());
        Assert.Equal(Git("--git-dir", remote.Path, "rev-parse", "develop").Trim(), Git("rev-parse", "HEAD").Trim());
        Assert.Equal("local-only", File.ReadAllText(Path.Combine(_root, "local.txt")));
        Assert.Equal("published", File.ReadAllText(Path.Combine(_root, "remote.txt")));
    }

    private void SeedPublicationRepository(string remote)
    {
        WriteSchemaTwo("routing-policy");
        InitRepositoryWithoutIdentity();
        Git("branch", "-M", "develop");
        Git("init", "--bare", "--initial-branch=develop", remote);
        Git("remote", "add", "origin", remote);
        Git("push", "-u", "origin", "develop");
    }

    private (IConfiguration Config, GitService Git, ProjectSettingsService Settings, PipelineExecutionLog Log,
        ServerCheckoutFollower Follower, TaskScannerService Scanner, ProjectRegistry Registry, RefMutationLeaseService Leases)
        PublicationServices(string stateDirectory)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:Profile"] = "networked",
            ["TaskRepository"] = Path.Combine(stateDirectory, "workspace"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RepositoryPath"] = _root,
            ["WatchPaths:0:Path"] = Path.Combine(stateDirectory, "tasks"),
            ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(stateDirectory, "outbox"),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var leases = new RefMutationLeaseService(Path.Combine(stateDirectory, "leases"));
        var follower = new ServerCheckoutFollower(git, scanner, settings, leases, config,
            NullLogger<ServerCheckoutFollower>.Instance);
        return (config, git, settings, log, follower, scanner, registry, leases);
    }

    [Fact]
    public void Confirm_CommitsWithStudioIdentityWhenRepositoryHasNoUserIdentity()
    {
        WriteSchemaTwo("routing-policy");
        InitRepositoryWithoutIdentity();
        var (catalogue, decisions) = Services();
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-no-identity",
            Outcome = "feature-spawn",
            Actor = "Robert",
            ExpectedFingerprint = fingerprint,
            Task = FeaturePrepare(fingerprint).Task,
            SpawnedTaskKeys = ["AGT-42"],
            Confirmed = true,
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal("Agent Studio <studio@agent-studio.invalid>", Git("show", "-s", "--format=%an <%ae>", "HEAD").Trim());
        Assert.Equal("Agent Studio <studio@agent-studio.invalid>", Git("show", "-s", "--format=%cn <%ce>", "HEAD").Trim());
        Assert.Equal("decided", catalogue.Read("Project", "routing-policy")!.Workbench.Status);
    }

    [Fact]
    public void Confirm_CommitsWithTheConfiguredStudioIdentity()
    {
        WriteSchemaTwo("routing-policy");
        InitRepositoryWithoutIdentity();
        var stack = Stack(new Dictionary<string, string?>
        {
            ["Git:StudioCommitIdentity:Name"] = "Studio Bot",
            ["Git:StudioCommitIdentity:Email"] = "bot@studio.invalid",
        });
        var fingerprint = stack.Catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = stack.Decisions.Confirm("Project", "routing-policy", FeatureConfirm(fingerprint, "AGT-42", null));

        Assert.True(result.Success, result.Error);
        Assert.Equal("Studio Bot <bot@studio.invalid>", Git("show", "-s", "--format=%an <%ae>", "HEAD").Trim());
        Assert.Equal("Studio Bot <bot@studio.invalid>", Git("show", "-s", "--format=%cn <%ce>", "HEAD").Trim());
    }

    [Fact]
    public void Confirm_FailureAfterTheCardWasCreatedRemovesTheCardAndReportsIt()
    {
        WriteSchemaTwo("routing-policy");
        InitRepositoryWithoutIdentity();
        RejectCommits();
        var stack = Stack();
        var card = CreateCard(stack, TaskStates.Ready);
        var cardKey = stack.Scanner.FindJob(card, stack.WatchPath)!.Key ?? card;
        var before = File.ReadAllText(Descriptor("routing-policy"));
        var fingerprint = stack.Catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = stack.Decisions.Confirm("Project", "routing-policy",
            FeatureConfirm(fingerprint, cardKey, card));

        Assert.False(result.Success);
        Assert.Equal("write-failed", result.ErrorCode);
        Assert.Equal([card], result.RemovedTaskIds);
        Assert.Empty(result.RetainedTaskIds);
        Assert.Contains("No decision was recorded", result.Error);
        Assert.Contains($"task {cardKey} was removed again", result.Error);
        Assert.DoesNotContain("git config", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(stack.Scanner.FindJob(card, stack.WatchPath));
        Assert.Equal(before, File.ReadAllText(Descriptor("routing-policy")));
        Assert.Null(stack.Catalogue.List("Project", includeHistory: true)!.Items.Single().Decision);
    }

    [Fact]
    public void Confirm_FailureKeepsAStartedCardAndNamesIt()
    {
        WriteSchemaTwo("routing-policy");
        InitRepositoryWithoutIdentity();
        RejectCommits();
        var stack = Stack();
        var card = CreateCard(stack, TaskStates.Progress);
        var fingerprint = stack.Catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = stack.Decisions.Confirm("Project", "routing-policy",
            FeatureConfirm(fingerprint, "AGT-77", card));

        Assert.False(result.Success);
        Assert.Equal([card], result.RetainedTaskIds);
        Assert.Empty(result.RemovedTaskIds);
        Assert.Contains("Task AGT-77 stays on the board without a Dossier link", result.Error);
        Assert.NotNull(stack.Scanner.FindJob(card, stack.WatchPath));
    }

    [Fact]
    public void Confirm_ReworkKeepsDecisionOpenAndAppendsRevisionRequestedTimelineEntry()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-rework-1",
            Outcome = "rework",
            Actor = "Robert",
            ExpectedFingerprint = fingerprint,
            Responses =
            [
                new WorkbenchDecisionResponse
                {
                    DecisionId = "route",
                    Kind = "single",
                    SelectedOptionIds = [],
                    Comment = "Move the total higher.",
                },
            ],
            CliType = "codex",
            Model = "gpt-5.6-sol",
            ThinkingLevel = "high",
            Confirmed = true,
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal("pending", result.DecisionStage);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var descriptor = written.RootElement;
        Assert.Equal("review-requested", descriptor.GetProperty("lifecycleState").GetString());
        Assert.Equal("Revision requested", descriptor.GetProperty("lifecycleHistory")
            .EnumerateArray().Last().GetProperty("note").GetString());
        var receipt = descriptor.GetProperty("decision");
        Assert.Equal("rework-requested", receipt.GetProperty("action").GetString());
        Assert.Equal("pending", receipt.GetProperty("state").GetString());
        Assert.Equal("codex", receipt.GetProperty("cliType").GetString());
        Assert.Equal("gpt-5.6-sol", receipt.GetProperty("model").GetString());
        Assert.Equal("high", receipt.GetProperty("thinkingLevel").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("decidedAt").ValueKind);
        Assert.False(descriptor.TryGetProperty("relatedTaskKeys", out _));

        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.True(item.Valid, item.Error);
        Assert.Equal("decision-pending", item.Status);
        Assert.Equal("rework", item.Decision!.Outcome);
        Assert.Equal("Move the total higher.", Assert.Single(item.Decision.Responses).Comment);
    }

    [Fact]
    public void Confirm_ReworkAppendsRevisionTimelineForSchemaOneDossiers()
    {
        WriteSchemaOne("legacy-experiment");
        var (catalogue, decisions) = Services();

        var result = decisions.Confirm("Project", "legacy-experiment", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-rework-legacy",
            Outcome = "rework",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "legacy-experiment")!.Fingerprint,
            Responses =
            [
                new WorkbenchDecisionResponse
                {
                    DecisionId = "route",
                    Kind = "single",
                    SelectedOptionIds = [],
                    Comment = "Revise the legacy Dossier.",
                },
            ],
            CliType = "codex",
            Model = "gpt-5.6-sol",
            ThinkingLevel = "high",
            Confirmed = true,
        });

        Assert.True(result.Success, result.Error);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("legacy-experiment")));
        var descriptor = written.RootElement;
        Assert.Equal("decision-pending", descriptor.GetProperty("status").GetString());
        var timeline = Assert.Single(descriptor.GetProperty("lifecycleHistory").EnumerateArray());
        Assert.Equal("Revision requested", timeline.GetProperty("note").GetString());
        Assert.Equal("Robert", timeline.GetProperty("editedBy").GetString());
    }

    [Fact]
    public void Confirm_ReworkWithOnlyARequestRecordsTheRequestAndTheRevisionCard()
    {
        // AGT-3703: the owner asks for more in the rework form itself, not in a
        // decision's comment, and the receipt names the card that owes the revision.
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-rework-request",
            Outcome = "rework",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
            Request = "Add a privacy section.",
            Responses =
            [
                new WorkbenchDecisionResponse { DecisionId = "route", Kind = "single", SelectedOptionIds = ["b"] },
            ],
            Confirmed = true,
        }, revisionTaskKey: "PRJ-12");

        Assert.True(result.Success, result.Error);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var descriptor = written.RootElement;
        var receipt = descriptor.GetProperty("decision");
        Assert.Equal("Add a privacy section.", receipt.GetProperty("request").GetString());
        Assert.Equal("PRJ-12", receipt.GetProperty("revisionTaskKey").GetString());
        Assert.Equal("Revision requested from PRJ-12", descriptor.GetProperty("lifecycleHistory")
            .EnumerateArray().Last().GetProperty("note").GetString());

        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.True(item.Valid, item.Error);
        Assert.Equal("Add a privacy section.", item.Decision!.Request);
        Assert.Equal("PRJ-12", item.Decision.RevisionTaskKey);
        Assert.Equal(["b"], Assert.Single(item.Decision.Responses).SelectedOptionIds);
    }

    [Fact]
    public void Confirm_ReworkOnAnotherRouteRecordsTheCardsPreviousRoute()
    {
        // AGT-3838: confirming a Claude route for a Codex concept card is a
        // visible change; the receipt keeps where the card came from.
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();

        var result = decisions.Confirm("Project", "routing-policy", ReworkConfirm(
            catalogue.Read("Project", "routing-policy")!.Fingerprint, "claude", "claude-opus-5", "high"),
            revisionTaskKey: "PRJ-12",
            revisionRoute: new WorkbenchAgentRoute("codex", "gpt-5-codex", null));

        Assert.True(result.Success, result.Error);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var receipt = written.RootElement.GetProperty("decision");
        Assert.Equal("claude", receipt.GetProperty("cliType").GetString());
        Assert.Equal("claude-opus-5", receipt.GetProperty("model").GetString());
        Assert.False(receipt.TryGetProperty("routeChangedFrom", out _));
        Assert.True(decisions.RecordAppliedReworkRoute("Project", "routing-policy",
            "workbench-ui-rework-route", new WorkbenchAgentRoute("codex", "gpt-5-codex", null),
            new WorkbenchAgentRoute("claude", "claude-opus-5", "high")));
        using var applied = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var from = applied.RootElement.GetProperty("decision").GetProperty("routeChangedFrom");
        Assert.Equal("codex", from.GetProperty("cliType").GetString());
        Assert.Equal("gpt-5-codex", from.GetProperty("model").GetString());
        Assert.False(from.TryGetProperty("thinkingLevel", out _));

        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.True(item.Valid, item.Error);
        Assert.Equal(new WorkbenchAgentRoute("codex", "gpt-5-codex", null), item.Decision!.RouteChangedFrom);
    }

    [Fact]
    public void Confirm_ReworkOnTheCardsOwnRouteRecordsNoRouteChange()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();

        var result = decisions.Confirm("Project", "routing-policy", ReworkConfirm(
            catalogue.Read("Project", "routing-policy")!.Fingerprint, "codex", "gpt-5-codex", null),
            revisionTaskKey: "PRJ-12",
            revisionRoute: new WorkbenchAgentRoute("codex", "gpt-5-codex", "medium"));

        Assert.True(result.Success, result.Error);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        Assert.False(written.RootElement.GetProperty("decision").TryGetProperty("routeChangedFrom", out _));
        Assert.Null(Assert.Single(catalogue.List("Project", includeHistory: true)!.Items).Decision!.RouteChangedFrom);
    }

    [Fact]
    public async Task Confirm_endpoint_refused_continue_keeps_card_route_and_requested_receipt()
    {
        WriteSchemaTwo("routing-policy");
        var descriptor = JsonNode.Parse(File.ReadAllText(Descriptor("routing-policy")))!.AsObject();
        descriptor["sourceTaskKeys"] = new JsonArray(JsonValue.Create("PRJ-12"));
        File.WriteAllText(Descriptor("routing-policy"), descriptor.ToJsonString());
        var watchPath = Path.Combine(_root, ".orchestrator", "jobs");
        var cardPath = Path.Combine(watchPath, TaskStates.HumanReview, "source");
        Directory.CreateDirectory(cardPath);
        File.WriteAllText(Path.Combine(cardPath, "task.json"), JsonSerializer.Serialize(new
        {
            id = "source", key = "PRJ-12", title = "Source concept", state = TaskStates.HumanReview,
            mode = TaskModes.Concept, cliType = "codex", model = "gpt-5-codex",
        }));
        File.WriteAllText(Path.Combine(cardPath, "prompt.md"), "# Source concept");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
                    ["WatchPaths:0:Name"] = "Project",
                    ["WatchPaths:0:RootPath"] = _root,
                    ["WatchPaths:0:Path"] = watchPath,
                }));
            builder.ConfigureTestServices(services =>
            {
                // The source card exists, but no runner has initialized for a continue.
                services.RemoveAll<IHostedService>();
            });
        });
        var fingerprint = factory.Services.GetRequiredService<WorkbenchCatalogueService>()
            .Read("Project", "routing-policy")!.Fingerprint;
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var response = await http.PostAsJsonAsync(
            "/api/projects/Project/workbenches/routing-policy/decisions/confirm",
            ReworkConfirm(fingerprint, "claude", "claude-opus-5", "high"));
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("failed", result.RootElement.GetProperty("revisionRound").GetProperty("status").GetString());
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("routing-policy")));
        var receipt = written.RootElement.GetProperty("decision");
        Assert.Equal("claude", receipt.GetProperty("cliType").GetString());
        Assert.False(receipt.TryGetProperty("routeChangedFrom", out _));
        using var card = JsonDocument.Parse(File.ReadAllText(Path.Combine(cardPath, "task.json")));
        Assert.Equal("codex", card.RootElement.GetProperty("cliType").GetString());
    }

    private static ConfirmWorkbenchDecisionRequest ReworkConfirm(
        string? fingerprint, string? cliType, string? model, string? thinkingLevel) => new()
    {
        OperationId = "workbench-ui-rework-route",
        Outcome = "rework",
        Actor = "Robert",
        ExpectedFingerprint = fingerprint,
        Request = "Add a privacy section.",
        Responses = [],
        CliType = cliType,
        Model = model,
        ThinkingLevel = thinkingLevel,
        Confirmed = true,
    };

    [Fact]
    public void Prepare_RefusesAReworkWithNeitherRequestNorComment()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();

        var result = decisions.Prepare("Project", "routing-policy", new PrepareWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-rework-empty",
            Outcome = "rework",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
            Request = "  ",
        });

        Assert.False(result.Success);
        Assert.Equal("validation", result.ErrorCode);
        Assert.Contains("request or a comment", result.Error);
    }

    [Fact]
    public void Prepare_UsesTheFileFingerprintWhenRepositoryRevisionMovedElsewhere()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;
        var request = FeaturePrepare(fingerprint) with
        {
            // The checkout used by this unit fixture has no HEAD. Supplying a
            // different informational revision therefore exercises the same
            // matrix branch as an unrelated commit moving a real repository.
            ExpectedRevision = new string('f', 40),
        };

        var result = decisions.Prepare("Project", "routing-policy", request);

        Assert.True(result.Success);
        Assert.Equal(fingerprint, result.Fingerprint);
    }

    [Fact]
    public void Confirm_ArchivesALegacyDescriptorInPlaceInsteadOfASidecar()
    {
        WriteSchemaOne("legacy-experiment");
        var (catalogue, decisions) = Services();

        var result = decisions.Confirm("Project", "legacy-experiment", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-archive-1",
            Outcome = "archive",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "legacy-experiment")!.Fingerprint,
            ArchiveReason = "The experiment disproved the direction.",
            Confirmed = true,
        });

        Assert.True(result.Success);
        Assert.Equal("archived", result.DecisionStage);
        using var written = JsonDocument.Parse(File.ReadAllText(Descriptor("legacy-experiment")));
        Assert.Equal("archived", written.RootElement.GetProperty("status").GetString());
        Assert.Equal("archived", catalogue.List("Project", includeHistory: true)!.Items.Single().Status);
        Assert.Empty(catalogue.List("Project")!.Items);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Descriptor("legacy-experiment"))!, "*.meta.json"));
    }

    [Fact]
    public void Confirm_RefusesAFingerprintThatNoLongerMatchesTheFile()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var stale = catalogue.Read("Project", "routing-policy")!.Fingerprint;
        File.AppendAllText(Path.Combine(_root, "docs", "workbenches", "routing-policy", "index.html"),
            "<p>Someone edited the artifact.</p>");

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-confirm-2",
            Outcome = "feature-spawn",
            Actor = "Robert",
            ExpectedFingerprint = stale,
            Task = FeaturePrepare(stale).Task,
            Confirmed = true,
        });

        Assert.False(result.Success);
        Assert.Equal("stale-revision", result.ErrorCode);
        Assert.DoesNotContain("\"decision\"", File.ReadAllText(Descriptor("routing-policy")));
    }

    [Fact]
    public void Confirm_RefusesAnArchiveDecisionThatCarriesSpawnedTaskKeys()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var before = File.ReadAllText(Descriptor("routing-policy"));

        var result = decisions.Confirm("Project", "routing-policy", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = "workbench-ui-archive-keys",
            Outcome = "archive",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint,
            ArchiveReason = "The experiment disproved the direction.",
            SpawnedTaskKeys = ["AGT-2400"],
            Confirmed = true,
        });

        // The read side refuses a settled archive receipt with spawned keys, so
        // writing one would leave the Workbench permanently unreadable.
        Assert.False(result.Success);
        Assert.Equal("validation", result.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Descriptor("routing-policy")));
        Assert.True(catalogue.List("Project", includeHistory: true)!.Items.Single().Valid);
    }

    [Fact]
    public void Confirm_AnswersARetryOfALegacyDescriptorFromTheStoredReceipt()
    {
        WriteSchemaOne("legacy-experiment");
        var (catalogue, decisions) = Services();
        ConfirmWorkbenchDecisionRequest Request(string operationId) => new()
        {
            OperationId = operationId,
            Outcome = "archive",
            Actor = "Robert",
            ExpectedFingerprint = catalogue.Read("Project", "legacy-experiment")!.Fingerprint,
            ArchiveReason = "The experiment disproved the direction.",
            Confirmed = true,
        };

        Assert.True(decisions.Confirm("Project", "legacy-experiment", Request("workbench-ui-archive-1")).Success);

        // The same idempotency key must replay the settled result, not 409.
        var retry = decisions.Confirm("Project", "legacy-experiment", Request("workbench-ui-archive-1"));
        Assert.True(retry.Success);
        Assert.True(retry.Idempotent);
        Assert.Equal("archive", retry.Outcome);
        Assert.Equal("archived", retry.DecisionStage);

        // A different key on a settled Workbench is still a conflict.
        var other = decisions.Confirm("Project", "legacy-experiment", Request("workbench-ui-archive-2"));
        Assert.False(other.Success);
        Assert.Equal("already-settled", other.ErrorCode);
    }

    [Fact]
    public void Confirm_SerializesTwoConcurrentConfirmationsOfTheSameWorkbench()
    {
        WriteSchemaTwo("routing-policy");
        var (catalogue, decisions) = Services();
        var fingerprint = catalogue.Read("Project", "routing-policy")!.Fingerprint;
        ConfirmWorkbenchDecisionRequest Request(string operationId) => new()
        {
            OperationId = operationId,
            Outcome = "archive",
            Actor = "Robert",
            ExpectedFingerprint = fingerprint,
            ArchiveReason = "The experiment disproved the direction.",
            Confirmed = true,
        };

        var results = new WorkbenchDecisionResult[2];
        using var start = new Barrier(2);
        var threads = new[] { "workbench-ui-race-a", "workbench-ui-race-b" }
            .Select((operationId, index) => new Thread(() =>
            {
                start.SignalAndWait();
                results[index] = decisions.Confirm("Project", "routing-policy", Request(operationId));
            }))
            .ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads)
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "a confirmation never finished");

        // Both were taken on the same fingerprint: unserialized, both would pass
        // the check and the second would overwrite the first decision.
        var winner = Assert.Single(results, result => result.Success);
        var refused = Assert.Single(results, result => !result.Success);
        Assert.Equal("already-settled", refused.ErrorCode);

        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.True(item.Valid, item.Error);
        Assert.Equal("archived", item.Status);
        Assert.Equal(winner.OperationId, item.Decision!.OperationId);
    }

    private static ConfirmWorkbenchDecisionRequest FeatureConfirm(
        string? fingerprint, string cardKey, string? cardId) => new()
    {
        OperationId = "workbench-ui-confirm-card",
        Outcome = "feature-spawn",
        Actor = "Robert",
        ExpectedFingerprint = fingerprint,
        Task = FeaturePrepare(fingerprint).Task,
        SpawnedTaskKeys = [cardKey],
        SpawnedTaskIds = cardId == null ? null : [cardId],
        Confirmed = true,
    };

    /// <summary>
    /// A repository whose only identity is blank, as on a native service user
    /// without a global git config.
    /// </summary>
    private void InitRepositoryWithoutIdentity()
    {
        Git("init", "-q");
        Git("add", "--", "docs");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "-qm", "initial");
        Git("config", "--local", "user.name", "");
        Git("config", "--local", "user.email", "");
    }

    /// <summary>
    /// A held branch ref lock makes the decision commit fail after the card
    /// exists, the way any git refusal would.
    /// </summary>
    private void RejectCommits()
    {
        var branch = Git("symbolic-ref", "--short", "HEAD").Trim();
        File.WriteAllText(Path.Combine(_root, ".git", "refs", "heads", branch + ".lock"), "");
    }

    private static string CreateCard(DecisionStack stack, string lane)
    {
        stack.States.EnsureStateFoldersAndMigrate();
        var id = stack.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Implement the routing policy",
            WatchPath = stack.WatchPath,
            Agent = "claude",
            TargetState = TaskStates.Ready,
        })!;
        if (lane != TaskStates.Ready)
            Assert.Equal(MoveJobStatus.Success, stack.States.MoveJob(id, lane, stack.WatchPath).Status);
        return id;
    }

    private static PrepareWorkbenchDecisionRequest FeaturePrepare(string? fingerprint) => new()
    {
        OperationId = "workbench-ui-prepare-2",
        Outcome = "feature-spawn",
        Actor = "Robert",
        ExpectedFingerprint = fingerprint,
        Task = new WorkbenchTaskDraft
        {
            Title = "Implement the routing policy",
            Goal = "Ship the confirmed direction.",
            AcceptanceCriteria = ["The direction is implemented and verified."],
            TargetProject = "Project",
        },
    };

    private string Descriptor(string id) =>
        Path.Combine(_root, "docs", "workbenches", id, "workbench.json");

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }

    private void WriteSchemaTwo(string id)
    {
        var dir = Path.Combine(_root, "docs", "workbenches", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{id}</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), $$"""
          {
            "schemaVersion": 2,
            "id": "{{id}}",
            "title": "Routing policy",
            "summary": "Choose the durable routing direction.",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "review-requested",
            "phase": "decision-ready",
            "editedBy": "Robert",
            "editedAt": "2026-07-26T10:00:00Z",
            "lifecycleHistory": [
              { "state": "review-requested", "editedBy": "Robert", "editedAt": "2026-07-26T10:00:00Z" }
            ]
          }
          """);
    }

    private void WriteSchemaOne(string id)
    {
        var dir = Path.Combine(_root, "docs", "workbenches", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{id}</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), $$"""
          {"schemaVersion":1,"id":"{{id}}","title":"Legacy experiment","summary":"Question",
           "entrypoint":"index.html","status":"active","phase":"decision-ready","updatedAt":"2026-07-26T10:00:00Z"}
          """);
    }

    private sealed record DecisionStack(
        WorkbenchCatalogueService Catalogue,
        WorkbenchDecisionService Decisions,
        TaskScannerService Scanner,
        TaskStateMachine States,
        TaskMutationService Mutations,
        string WatchPath);

    private DecisionStack Stack(IDictionary<string, string?>? settings = null)
    {
        var watchPath = Path.Combine(_root, ".orchestrator", "jobs");
        var values = new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = watchPath,
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) values[key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var catalogue = new WorkbenchCatalogueService(scanner, registry, git);
        var decisions = new WorkbenchDecisionService(catalogue, git,
            spawnedCards: new WorkbenchSpawnedCardCleanup(scanner, states, registry));
        return new DecisionStack(catalogue, decisions, scanner, states, mutations, watchPath);
    }

    private (WorkbenchCatalogueService Catalogue, WorkbenchDecisionService Decisions) Services(
        WorkbenchChangeNotifier? notifier = null) => Services(notifier, out _);

    private (WorkbenchCatalogueService Catalogue, WorkbenchDecisionService Decisions) Services(
        WorkbenchChangeNotifier? notifier, out StudioDecisionStore records)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var catalogue = new WorkbenchCatalogueService(scanner, registry, git);
        records = new StudioDecisionStore(config, registry);
        return (catalogue, new WorkbenchDecisionService(catalogue, git, notifier: notifier,
            decisions: notifier is null ? null : records, time: _clock));
    }
}
