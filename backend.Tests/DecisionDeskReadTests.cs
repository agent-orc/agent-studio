using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests : IDisposable
{
    private const string Project = "alpha";
    private const string Route = "/api/operator/attention/detail";
    private const string Prompt = """
        ## Why
        Measure a clean-host restore.

        ## Wanted
        Deliver a report with a captured timeline.

        ## Acceptance
        1. Record archive loss and time to sign-in.
        """;
    private static readonly DateTime At = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-desk-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_root, "tasks");
    private string Repository => Path.Combine(_root, "repository");

    [Fact]
    public async Task Research_delivery_joins_authored_ask_current_review_and_actual_transfer_without_writes()
    {
        var card = WriteCard("ALPHA-1", TaskStates.HumanReview, TaskModes.Research);
        WriteCard("ALPHA-2", TaskStates.Preparation, TaskModes.Coding, "restore-followup");
        File.WriteAllText(Path.Combine(card, "prompt.md"), Prompt
            + "\n\n---\n\n## Continuous Session Note - later\n\n## Wanted\nDeliver a replacement.");
        BriefVersionStore.Record(card, Prompt);
        WriteResult(card, "report.html", "<html><body>Restore measurements</body></html>");
        CompletionContentEvidence.WriteLocalContext(card, RunDispositionPolicy.BriefVersion(Prompt), "restore-run", At);
        File.WriteAllText(Path.Combine(card, "aspect-requirement-fit.json"),
            """{"aspect":"requirement-fit","status":"concerns","summary":"An unread rename binding still breaks."}""");
        ReviewEvidenceLog.Append(card, new ReviewEvidenceEntry
        {
            Id = "rename-gap", Title = "Unread legacy binding", FollowupJobId = "restore-followup", CreatedAt = At,
        });

        using var factory = Build();
        using var http = LocalClient(factory);
        var before = Snapshot(card);
        var occurrence = await Occurrence(http, "ALPHA-1");
        using var response = await Read(http, occurrence, "ALPHA-1");
        var detail = await Body(response);
        var delivery = detail["delivery"]!;
        Assert.Equal("Measure a clean-host restore.", Value(delivery["brief"]!["original"]!["goal"]!, "sentence"));
        Assert.Equal("Deliver a report with a captured timeline.", Value(delivery["brief"]!["original"]!["expectedOutput"]!, "sentence"));
        Assert.Equal("Record archive loss and time to sign-in.", Value(delivery["brief"]!["original"]!["acceptance"]!, "sentence"));
        Assert.Equal("completion-content-gap", Value(delivery["stop"]!, "code"));
        Assert.Equal("restore-run", Value(delivery["stop"]!, "runAttemptId"));
        Assert.Equal("requirement-fit", Value(delivery["stop"]!, "aspect"));
        Assert.Equal("inapplicable", Value(delivery["commits"]!, "state"));
        Assert.Equal("ALPHA-2", Value(Assert.Single(delivery["followUps"]!["value"]!.AsArray())!, "key"));
        Assert.Contains(detail["permittedActions"]!.AsArray(), action => Value(action!, "id") == "accept-with-reason");
        Assert.Equal("unavailable", Value(detail["safeChoice"]!, "state"));
        var report = delivery["results"]!["value"]!.AsArray().Single(file => Value(file!, "path") == "report.html")!;
        using var linked = await http.GetAsync(Value(report["link"]!, "href"));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal(before, Snapshot(card));
    }

    [Fact]
    public async Task Missing_required_report_is_a_hard_stop_even_with_a_passing_content_verdict()
    {
        var card = WriteCard("ALPHA-3", TaskStates.HumanReview, TaskModes.Research);
        CompletionContentEvidence.WriteLocalContext(card, RunDispositionPolicy.BriefVersion(Prompt), "report-run", At);
        File.WriteAllText(Path.Combine(card, "aspect-requirement-fit.json"),
            """{"aspect":"requirement-fit","status":"pass","summary":"Review passed."}""");

        using var factory = Build();
        using var http = LocalClient(factory);
        using var response = await Read(http, await Occurrence(http, "ALPHA-3"), "ALPHA-3");
        var detail = await Body(response);

        Assert.Contains("results/report.html", Value(detail["delivery"]!["stop"]!, "missingReport"));
        Assert.Empty(detail["delivery"]!["results"]!["value"]!.AsArray());
        Assert.DoesNotContain(detail["permittedActions"]!.AsArray(), action => Value(action!, "id").StartsWith("accept"));
    }

    [Fact]
    public async Task Passing_aggregate_survives_blocking_aspect_and_missing_run_is_its_own_refusal()
    {
        const string key = "ALPHA-4";
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Coding);
        var sha = new string('a', 40);
        ReviewSubjectStore.Write(card, new ReviewSubjectRecord
        {
            TaskKey = key, RunAttemptId = "lost-run", AttemptChainId = "chain", ResultSha = sha,
        });
        File.WriteAllText(Path.Combine(card, "remote-review-grade-review-7.md"), $"""
            ---
            type: remote-review-grade
            attemptId: review-7
            receivedAt: 2026-11-28T10:00:00Z
            outcome: Pass
            expectedResultSha: {sha}
            ---

            ## Aspect verdicts

            | Aspect | Status | Classification | Summary |
            | --- | --- | --- | --- |
            | requirement-fit | block | Scope | The rename is incomplete. |
            """);
        using var factory = Build();
        using var http = LocalClient(factory);
        using var response = await Read(http, await Occurrence(http, key), key);
        var detail = await Body(response);
        var delivery = detail["delivery"]!;
        Assert.Equal("run-attempt-missing", Value(delivery["stop"]!, "code"));
        Assert.Equal("lost-run", Value(delivery["stop"]!, "runAttemptId"));
        Assert.Equal("review-7", Value(delivery["stop"]!, "reviewAttemptId"));
        var review = delivery["currentReview"]!["value"]!;
        Assert.Equal("Pass", Value(review, "outcome"));
        Assert.Equal("block", Value(Assert.Single(review["aspects"]!.AsArray())!, "status"));
        Assert.DoesNotContain(detail["permittedActions"]!.AsArray(), action => Value(action!, "id") == "accept-with-reason");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Remote_grade_on_the_same_sha_stays_in_history_when_local_content_owns_the_verdict(bool hasLocalGrade)
    {
        const string key = "ALPHA-10";
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Coding);
        var sha = new string('c', 40);
        CompletionContentEvidence.WriteLocalContext(card, RunDispositionPolicy.BriefVersion(Prompt), "local-run", At);
        File.WriteAllText(Path.Combine(card, "aspect-requirement-fit.json"),
            """{"aspect":"requirement-fit","status":"concerns","summary":"The local review found a missing result."}""");
        if (hasLocalGrade)
            File.WriteAllText(Path.Combine(card, "code-review-grade-current.md"), $"""
                ---
                type: code-review-grade
                runAt: 2026-11-28T10:00:00Z
                commit: {sha}
                grade: B
                verdict: pass
                ---

                Local grade.
                """);
        File.WriteAllText(Path.Combine(card, "remote-review-grade-review-8.md"), $"""
            ---
            type: remote-review-grade
            attemptId: review-8
            receivedAt: 2026-11-28T10:01:00Z
            outcome: Pass
            expectedResultSha: {sha}
            ---

            ## Aspect verdicts

            | Aspect | Status | Classification | Summary |
            | --- | --- | --- | --- |
            | requirement-fit | pass | Scope | The remote review found all results. |
            """);

        using var factory = Build();
        factory.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = task => task.Key == key
            ? new TaskIntegrationStatus { Status = IntegrationStatuses.Integrated, Sha = sha } : null;
        using var http = LocalClient(factory);
        using var response = await Read(http, await Occurrence(http, key), key);
        var delivery = (await Body(response))["delivery"]!;
        var review = delivery["currentReview"]!["value"]!;
        var selectedId = hasLocalGrade ? "code-review-grade-current" : "local-run";
        Assert.Equal(selectedId, Value(review, "attemptId"));
        Assert.Equal(selectedId, Value(delivery["stop"]!, "reviewAttemptId"));
        Assert.Equal(hasLocalGrade ? "pass" : null, review["outcome"]?.GetValue<string>());
        var aspect = Assert.Single(review["aspects"]!.AsArray())!;
        Assert.Equal("concerns", Value(aspect, "status"));
        Assert.Equal("The local review found a missing result.", Value(aspect, "summary"));
        Assert.Contains(delivery["review"]!["attempts"]!.AsArray(), attempt => Value(attempt!, "attemptId") == "review-8");
    }

    [Fact]
    public async Task Covering_proof_refusal_keeps_the_uncovered_publication_and_cannot_be_answered_with_a_reason()
    {
        const string key = "ALPHA-9";
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Coding);
        CompletionContentEvidence.WriteLocalContext(card, RunDispositionPolicy.BriefVersion(Prompt), "delivery-run", At);
        File.WriteAllText(Path.Combine(card, "aspect-requirement-fit.json"),
            """{"aspect":"requirement-fit","status":"pass","summary":"The delivery fits the brief."}""");
        var uncovered = new string('b', 40);
        var explanation = "No covering gate has passed on the later publication.";
        using var factory = Build();
        factory.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = task => task.Key == key
            ? new TaskIntegrationStatus
            {
                Status = IntegrationStatuses.Integrated, IntegrationBranch = "develop", Sha = new string('a', 40),
                Verification = new TaskIntegrationVerification
                {
                    State = IntegrationVerificationStates.Unverified, Sha = uncovered,
                    Reason = explanation,
                },
            } : null;
        using var http = LocalClient(factory);
        var occurrence = await Occurrence(http, key);
        using var response = await Read(http, occurrence, key);
        var detail = await Body(response);
        var delivery = detail["delivery"]!;
        var proof = delivery["coveringProof"]!["value"]!;
        Assert.Equal("integration-dead-end", Value(delivery["stop"]!, "code"));
        Assert.Equal(uncovered, Value(delivery["stop"]!, "uncoveredPublication"));
        Assert.Equal(uncovered, Value(proof, "uncoveredPublication"));
        Assert.Equal(Value(proof, "reason"), Value(delivery["stop"]!, "reason"));
        Assert.Contains("No covering gate", Value(proof, "reason"));
        var step = detail["personStep"]!;
        Assert.Equal("publication-proof", Value(step, "kind"));
        Assert.Equal(uncovered, Value(step, "subject"));
        Assert.Equal($"POST /api/projects/{Value(detail, "project")}/operator-candidate-verifications", Value(step, "request"));
        Assert.Equal(key, StepEvidence(step, "Affected cards"));
        Assert.False(step["canAct"]!.GetValue<bool>());
        Assert.DoesNotContain(detail["permittedActions"]!.AsArray(), action => Value(action!, "id").StartsWith("accept"));

        explanation = "The covering gate reported a failure on the later publication.";
        using var stale = await Read(http, occurrence, key, Value(detail, "revision"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Empty(await stale.Content.ReadAsStringAsync());
        using var updated = await Read(http, occurrence, key);
        var updatedDelivery = (await Body(updated))["delivery"]!;
        Assert.Contains(explanation, Value(updatedDelivery["coveringProof"]!["value"]!, "reason"));
        Assert.Contains(explanation, Value(updatedDelivery["stop"]!, "reason"));
    }

    [Fact]
    public async Task Matching_authored_prompt_survives_a_continuation_without_a_brief_version_record()
    {
        const string key = "ALPHA-11";
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Research);
        var deliveredVersion = RunDispositionPolicy.BriefVersion(Prompt);
        WriteResult(card, "report.html", "<html>Research</html>");
        CompletionContentEvidence.WriteLocalContext(card, deliveredVersion, "report-run", At);
        File.WriteAllText(Path.Combine(card, "aspect-requirement-fit.json"),
            """{"aspect":"requirement-fit","status":"pass","summary":"Research reviewed."}""");
        using var factory = Build();
        Assert.True(factory.Services.GetRequiredService<TaskMutationService>().AppendContinuationNote(key,
            "## Wanted\nDeliver a replacement.", Store));
        Assert.False(File.Exists(Path.Combine(card, ".metadata", "brief-version")));
        using var http = LocalClient(factory);
        var before = Snapshot(card);
        using var response = await Read(http, await Occurrence(http, key), key);
        var brief = (await Body(response))["delivery"]!["brief"]!;
        Assert.Equal(deliveredVersion, Value(brief, "deliveryVersion"));
        var original = brief["original"]!;
        Assert.Equal("complete", Value(original, "state"));
        Assert.Equal("Measure a clean-host restore.", Value(original["goal"]!, "sentence"));
        Assert.Equal("Deliver a report with a captured timeline.", Value(original["expectedOutput"]!, "sentence"));
        Assert.Equal("Record archive loss and time to sign-in.", Value(original["acceptance"]!, "sentence"));
        using var linked = await http.GetAsync(Value(original["goal"]!["source"]!, "href"));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal(before, Snapshot(card));
    }

    [Fact]
    public async Task Changed_brief_and_unreadable_review_are_distinct_and_old_revision_is_fenced()
    {
        const string key = "ALPHA-5";
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Research);
        WriteResult(card, "report.html", "<html>Research</html>");
        File.WriteAllText(Path.Combine(card, "remote-review-grade-broken.md"), "truncated");
        using var factory = Build();
        using var http = LocalClient(factory);
        var occurrence = await Occurrence(http, key);
        using var beforeResponse = await Read(http, occurrence, key);
        var before = await Body(beforeResponse);
        var changed = Prompt.Replace("clean-host restore", "cold-host restore")
            .Replace("## Acceptance", "## Notes");
        File.WriteAllText(Path.Combine(card, "prompt.md"), changed);
        BriefVersionStore.Record(card, changed, Prompt);
        using var stale = await Read(http, occurrence, key, Value(before, "revision"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Empty(await stale.Content.ReadAsStringAsync());
        using var response = await Read(http, occurrence, key);
        var delivery = (await Body(response))["delivery"]!;
        Assert.Equal("unavailable", Value(delivery["currentReview"]!, "state"));
        Assert.Equal("incomplete", Value(delivery["brief"]!["current"]!, "state"));
        Assert.Equal("Measure a cold-host restore.", Value(delivery["brief"]!["current"]!["goal"]!, "sentence"));
        Assert.Equal("Measure a clean-host restore.", Value(delivery["brief"]!["original"]!["goal"]!, "sentence"));
    }

    [Fact]
    public async Task Native_decision_has_blocked_dependants_and_explicitly_missing_recorded_reason()
    {
        const string key = "ALPHA-6";
        WriteCard("ALPHA-7", TaskStates.Preparation, TaskModes.Coding);
        WriteCard(key, TaskStates.Preparation, TaskModes.Coding, decision: new DecisionContent
        {
            Question = "Which restore path should run?",
            Options = [new() { Id = "cold", Label = "Cold host" }, new() { Id = "warm", Label = "Warm host" }],
            RecommendedOptionId = "cold", RecommendationReason = "It exercises key recovery.",
            Dependants = ["ALPHA-7"], DueDate = DateTime.UnixEpoch,
            History = [new(DecisionStatuses.Decided, "warm", null, "operator", At, null)],
        });
        using var factory = Build();
        using var http = LocalClient(factory);
        using var response = await Read(http, await Occurrence(http, key), key);
        var detail = await Body(response);
        Assert.Equal("Which restore path should run?", Value(detail, "question"));
        Assert.Equal("overdue", Value(detail, "dueState"));
        Assert.Equal("ALPHA-7", Value(Assert.Single(detail["whatWaits"]!["value"]!.AsArray())!, "key"));
        Assert.Equal("It exercises key recovery.", Value(detail["recommendation"]!["value"]!["reason"]!, "value"));
        Assert.Equal("unavailable", Value(detail["recordedChoice"]!["value"]!["reason"]!, "state"));
        Assert.Contains(detail["permittedActions"]!.AsArray(), action => Value(action!, "id") == "decide");

        var watch = await factory.Services.GetRequiredService<DecisionDeskReadModel>()
            .ReadInstallationAsync(At, null, new HashSet<string>(), CancellationToken.None);
        var decision = Assert.Single(watch.Open, row => row.Card == key);
        Assert.Equal(Value(detail, "occurrenceId"), decision.Id);
        Assert.Equal("cold", decision.Recommendation);
        Assert.Equal(DateTime.UnixEpoch, decision.DueAtUtc);
        Assert.Contains(decision.Id, watch.Reminders);
        Assert.DoesNotContain(watch.Open, row => row.Id == FixtureNotice.Id);
    }

    [Fact]
    public async Task Dossier_uses_all_five_authored_choices_and_workbench_fingerprint()
    {
        using var factory = Build();
        var dossier = Path.Combine(Repository, "docs", "restore-plan");
        Directory.CreateDirectory(dossier);
        File.WriteAllText(Path.Combine(dossier, "workbench.json"),
            """{"schemaVersion":1,"id":"restore-plan","title":"Restore plan","summary":"Compare restore paths.","status":"decision-pending","entrypoint":"index.html","updatedAt":"2026-11-28T10:00:00Z"}""");
        File.WriteAllText(Path.Combine(dossier, "index.html"), """
            <html><body><section data-decision-id="restore" data-decision-kind="single" data-recommended-option-id="cold">
              <h2>Which restore path?</h2>
              <div data-option-id="cold">Cold</div><div data-option-id="warm">Warm</div>
              <div data-option-id="copy">Copy</div><div data-option-id="replay">Replay</div>
              <div data-option-id="defer">Defer</div>
              <p data-recommendation-reason>Exercise recovery from a lost host.</p>
            </section></body></html>
            """);
        var before = Snapshot(dossier);
        using var http = LocalClient(factory);
        using var response = await http.PostAsJsonAsync(Route, new DecisionDeskQuery(
            "dossier|restore-plan|restore", "dossier", "restore-plan", Project, DecisionId: "restore"));
        var detail = await Body(response);
        Assert.Equal("Which restore path?", Value(detail, "question"));
        Assert.Equal(5, detail["options"]!.AsArray().Count);
        Assert.Equal("Exercise recovery from a lost host.", Value(detail["recommendation"]!["value"]!["reason"]!, "value"));
        Assert.Equal(factory.Services.GetRequiredService<ProjectDocsService>().ReadDecisionWorkbench(
                factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!, "restore-plan")!.Fingerprint,
            Value(detail, "revision"));
        var watch = await factory.Services.GetRequiredService<DecisionDeskReadModel>()
            .ReadInstallationAsync(At, null, new HashSet<string>(), CancellationToken.None);
        var point = Assert.Single(watch.Open, row => row.Type == AgentStudio.TeamMembers.InstallationDecision.DossierType);
        Assert.Equal(Value(detail, "occurrenceId"), point.Id);
        Assert.Equal("cold", point.Recommendation);
        Assert.Equal(before, Snapshot(dossier));
    }

    [Fact]
    public async Task Scoped_reader_cannot_read_or_probe_the_revision_of_a_card_in_another_project()
    {
        const string key = "ALPHA-8";
        WriteCard(key, TaskStates.HumanReview, TaskModes.Research);
        using var factory = Build(networked: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        var invite = security.InviteUser(new InviteUserRequest("scoped.viewer", "Scoped Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), owner.User.Id);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));
        using var ownerClient = SessionClient(factory, owner.SessionToken, owner.CsrfToken);
        var occurrence = await Occurrence(ownerClient, key);
        using var http = SessionClient(factory, viewer.SessionToken, viewer.CsrfToken);
        using var response = await Read(http, occurrence, key, "pretend-revision");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cardless_attention_preserves_its_owner_and_does_not_invent_quota_or_a_deadline()
    {
        using var factory = Build();
        using var http = LocalClient(factory);
        using var response = await http.PostAsJsonAsync(Route, new DecisionDeskQuery(
            FixtureNotice.Id, "attention", FixtureNotice.Id, Project: null));
        var detail = await Body(response);
        Assert.Equal("Capacity needs an operator", Value(detail, "title"));
        Assert.Equal("/api/operator/capacity", Value(detail["owner"]!, "href"));
        Assert.Equal("unavailable", Value(detail["noAnswerAt"]!, "state"));
        Assert.Equal("unavailable", Value(detail["safeChoice"]!, "state"));
        Assert.Null(detail["delivery"]);
    }

    private sealed class FixtureNotice : IOperatorDecisionFactSource
    {
        public const string Id = "quota.exhausted|desk-fixture";
        public IReadOnlyList<string> Types => [OperatorDecisionTypes.QuotaExhausted];

        public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc) =>
        [
            new(OperatorDecisionTypes.QuotaExhausted, Id, null, null,
                "The next reset is unavailable.", nowUtc, [new("Capacity", "/api/operator/capacity")],
                Title: "Capacity needs an operator"),
        ];
    }

    private WebApplicationFactory<Program> Build(bool networked = false,
        Action<IConfigurationBuilder>? configure = null, Action<IServiceCollection>? servicesForTest = null)
    {
        Directory.CreateDirectory(Repository);
        var factory = new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = _root + ".kek",
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = Store,
                ["WatchPaths:0:RootPath"] = Repository,
                ["WatchPaths:0:RepositoryPath"] = Repository,
            }));
            if (configure is not null) builder.ConfigureAppConfiguration((_, config) => configure(config));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(At))));
                services.AddSingleton<IOperatorDecisionFactSource>(new FixtureNotice());
                servicesForTest?.Invoke(services);
            });
        });
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        projects.EnsureProjectForStorage(Store, Project, DefaultWorkspace.Id);
        if (networked) projects.EnsureProjectForStorage(Path.Combine(_root, "beta-tasks"), "beta", "default");
        factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        return factory;
    }

    private string WriteCard(string key, string state, string mode, string? id = null, DecisionContent? decision = null)
    {
        id ??= key;
        var folder = Path.Combine(Store, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = key, state, mode, kind = decision is null ? "task" : "decision",
            createdBy = "requester", enteredLaneAt = At, createdAt = At, decision,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), Prompt);
        return folder;
    }

    private static void WriteResult(string folder, string path, string text)
    {
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        File.WriteAllText(Path.Combine(folder, "results", path), text);
    }

    private static async Task<string> Occurrence(HttpClient http, string key)
    {
        using var response = await http.GetAsync("/api/operator/attention");
        var data = await Body(response);
        return Value(Assert.Single(data["items"]!.AsArray(), entry => (string?)entry?["cardKey"] == key)!, "id");
    }

    private static Task<HttpResponseMessage> Read(HttpClient http, string occurrence, string key, string? revision = null)
        => http.PostAsJsonAsync(Route, new DecisionDeskQuery(occurrence, "card", key, Project, revision));

    private static async Task<JsonNode> Body(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {content}");
        return JsonNode.Parse(content)!;
    }

    private static string Value(JsonNode node, string field) => node[field]!.GetValue<string>();

    private static string[] Snapshot(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .OrderBy(path => path, StringComparer.Ordinal).Select(path => path + "=" + Convert.ToBase64String(File.ReadAllBytes(path))).ToArray();

    private static HttpClient LocalClient(WebApplicationFactory<Program> factory) => factory.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

    private static HttpClient SessionClient(WebApplicationFactory<Program> factory, string session, string csrf)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        http.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        http.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        http.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return http;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        File.Delete(_root + ".kek");
    }
}
