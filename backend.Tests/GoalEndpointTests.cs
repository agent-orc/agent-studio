using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Security;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The goal routes through the real host (AGT-4768): services resolve, a goal
/// is created, listed, read and moved over HTTP, refusals map to their status
/// codes, and the governance route keeps its Owner requirement.
/// </summary>
public sealed class GoalEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-endpoints-" + Guid.NewGuid().ToString("N"));

    public GoalEndpointTests() => Directory.CreateDirectory(Path.Combine(_root, "docs"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task A_goal_is_created_listed_read_and_moved_over_http()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);

        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "guardrail", title = "The software is secure", owner = "security-officer",
            contributors = new[] { "quality-lead" }, checkWhat = "Open High findings", checkFrequency = "daily",
            threshold = "No open High finding older than 7 days", consequence = "Feature work pauses.", rank = 1, hardLimit = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        Assert.Equal("proposed", goal.GetProperty("threshold").GetProperty("status").GetString());

        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var first = store.Create("goal-first", "Project", "First decision", [],
            new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        store.Create("unlinked", "Project", "Unlinked decision", [], new(),
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        store.Create("foreign", "Other", "Foreign decision", [], new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        using var rejected = await client.PostAsJsonAsync("/api/operator/log",
            new OperatorLogRequest("Project", "decided", "Invalid goal", [], [], ["invalid"]));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var recorded = await client.PostAsJsonAsync("/api/operator/log",
            new OperatorLogRequest("Project", "decided", "Second decision", [], [], [key]));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var second = (await recorded.Content.ReadFromJsonAsync<OperatorLogEntry>())!.DecisionId;
        Assert.Equal([key], store.Read(second!)!.Places.GoalKeys);
        var decisions = await client.GetFromJsonAsync<AgentStudio.Goals.GoalDecisionResponse[]>(
            $"/api/projects/Project/goals/{key}/decisions");
        Assert.Equal([second, first], decisions!.Select(row => row.Id));
        Assert.Equal("recorded", decisions![0].Choice);
        Assert.Equal("operator", decisions[0].DecidedByKind);

        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        var cardId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "goal-decision", Title = "Choose the goal action",
            WatchPath = Path.Combine(_root, ".orchestrator", "jobs"),
            Kind = TaskKinds.Decision,
            Decision = new DecisionContent
            {
                Question = "Choose the goal action",
                Options = [new DecisionOption { Id = "a", Label = "Proceed" },
                    new DecisionOption { Id = "b", Label = "Wait" }],
                Decider = DecisionDeciders.Operator,
            },
        })!;
        Assert.NotNull(cardId);
        var cards = factory.Services.GetRequiredService<DecisionCardService>();
        var invalid = await cards.DecideAsync(cardId, Path.Combine(_root, ".orchestrator", "jobs"),
            new DecideCardRequest { OptionId = "a", Rationale = "Proceed", GoalKeys = ["invalid"] }, "operator");
        Assert.Equal(DecisionCardStatus.InvalidRequest, invalid.Status);
        var outcome = await cards.DecideAsync(cardId, Path.Combine(_root, ".orchestrator", "jobs"),
            new DecideCardRequest { OptionId = "a", Rationale = "Proceed", GoalKeys = [key] }, "human:owner", actorRole: "owner");
        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(cardId, Path.Combine(_root, ".orchestrator", "jobs"))!;
        var cardRecord = store.Read(card.Decision!.DecisionId!)!;
        Assert.Equal([key], cardRecord.Places.GoalKeys);
        Assert.Equal("owner", cardRecord.Deciders.Last().Kind);

        using var listed = await client.GetAsync("/api/projects/Project/goals");
        Assert.True(listed.IsSuccessStatusCode, await listed.Content.ReadAsStringAsync());
        var list = await listed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(key, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal("docs/goals", list.GetProperty("folder").GetString());

        using var refused = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new { to = "breached", reason = "Too early." });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("invalid-transition", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        using var pauseGuardrail = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "paused", reason = "Pause checks." });
        Assert.Equal(HttpStatusCode.BadRequest, pauseGuardrail.StatusCode);
        var guardrailError = (await pauseGuardrail.Content.ReadFromJsonAsync<GoalWriteResult>())!;
        Assert.Equal(("validation", "'paused' is not a guardrail state."), (guardrailError.ErrorCode, guardrailError.Error));

        using var noReason = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new { to = "healthy" });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using var moved = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new
            { to = "healthy", reason = "First check is green.", expectedRevision = goal.GetProperty("revision").GetString() });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);

        var read = await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{key}");
        Assert.Equal("healthy", read.GetProperty("state").GetString());
        Assert.Equal("First check is green.", read.GetProperty("lastStateChange").GetProperty("reason").GetString());
        foreach (var missing in new[] { "/api/projects/Project/goals/AGT-G404", "/api/projects/unknown-project/goals" })
        {
            using var notFound = await client.GetAsync(missing);
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            Assert.Equal("not-found", (await notFound.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task Goal_move_distinguishes_unknown_destination_from_disallowed_known_state()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);

        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Goals are visible in the Studio", owner = "product-manager",
            contributors = new[] { "design-lead" }, measure = "Goals page shows every goal",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        Assert.Equal("proposed", goal.GetProperty("state").GetString());

        using var unknown = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "healthy", reason = "Check destination state." });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("validation", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        using var disallowed = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "closed", reason = "Check destination state." });
        Assert.Equal(HttpStatusCode.Conflict, disallowed.StatusCode);
        Assert.Equal("invalid-transition", (await disallowed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_status_route_computes_the_state_and_names_the_first_blocker()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Stage serves MemoWikis", owner = "product-manager",
        });
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal").GetProperty("key").GetString()!;
        using var proposed = await client.GetAsync($"/api/projects/Project/goals/{key}/status");
        Assert.Equal(HttpStatusCode.OK, proposed.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await proposed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").ValueKind);
        using var activated = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "active", reason = "Work starts." });
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);

        var stalled = await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{key}/status");
        Assert.Equal(("stalled", "Q3"), (stalled.GetProperty("state").GetString(), stalled.GetProperty("rule").GetString()));
        Assert.Equal(JsonValueKind.Null, stalled.GetProperty("spendShare").ValueKind);
        Assert.Empty(stalled.GetProperty("problems").EnumerateArray());

        var decision = factory.Services.GetRequiredService<StudioDecisionStore>().Create("goal-status", "Project",
            "Which host serves Stage?", [], new StudioDecisionPlaces { GoalKeys = [key] },
            new StudioDecisionStep("model-requested", DateTime.UnixEpoch, StudioDecisionStatuses.Open, null, null, []))!;
        var waiting = await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{key}/status");
        Assert.Equal(("waiting-for-owner", "Q2"), (waiting.GetProperty("state").GetString(), waiting.GetProperty("rule").GetString()));
        Assert.Equal($"continues when the owner decides {decision}", waiting.GetProperty("continuesWhen").GetString());
        Assert.Equal(["Q2", "Q3"], waiting.GetProperty("reasons").EnumerateArray().Select(reason => reason.GetProperty("rule").GetString()));
        var list = await client.GetFromJsonAsync<JsonElement>("/api/projects/Project/goals");
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("waiting-for-owner", item.GetProperty("computedState").GetString());
        Assert.Equal(0, item.GetProperty("problemCount").GetInt32());

        // AGT-5397: the team view names the question only for a person who may read the decision.
        var goals = factory.Services.GetRequiredService<GoalService>().List("Project")!.Items;
        foreach (var (mayRead, question) in new[] { (true, "Which host serves Stage?"), (false, null) })
        {
            var standing = factory.Services.GetRequiredService<GoalStateService>().Standings("Project", goals, _ => mayRead)[key];
            Assert.Equal(("waiting-for-owner", DateTime.UnixEpoch), (standing.State, standing.SinceUtc));
            var wait = Assert.Single(standing.Waits);
            Assert.Equal(question, wait.Title);
            Assert.Equal(mayRead ? [decision] : [], wait.Keys);
        }

        using var health = await client.PutAsJsonAsync($"/api/projects/Project/goals/{key}", new { health = "at-risk" });
        Assert.Equal(HttpStatusCode.BadRequest, health.StatusCode);
        var refusal = (await health.Content.ReadFromJsonAsync<GoalWriteResult>())!;
        Assert.Equal(("validation", "health is computed"), (refusal.ErrorCode, refusal.Error));
        using var unknown = await client.GetAsync("/api/projects/Project/goals/AGT-G404/status");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task An_open_wait_is_named_by_its_decision_record_and_cards_or_by_its_card_in_review()
    {
        string key;
        using (var first = Factory())
        {
            var goals = first.Services.GetRequiredService<GoalService>();
            var created = goals.Create("Project", new CreateGoalRequest { Type = "outcome", Title = "Costs fall", Owner = "product-manager" });
            Assert.True(created.Success, created.Error);
            key = created.Goal!.Key;
            var moved = goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Start." });
            Assert.True(moved.Success, moved.Error);
        }
        var folder = Path.Combine(_root, ".orchestrator", "jobs", TaskStates.HumanReview, "review-card");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "review-card", key = "AGT-31", title = "Check the bill", state = TaskStates.HumanReview, order = 1, goal = new { key },
        }));

        using var factory = Factory();
        var decision = factory.Services.GetRequiredService<StudioDecisionStore>().Create("goal-wait", "Project", "Which plan is cheaper?", [],
            new StudioDecisionPlaces { GoalKeys = [key], CardKeys = ["AGT-12", "AGT-13"] },
            new StudioDecisionStep("model-requested", DateTime.UnixEpoch, StudioDecisionStatuses.Open, null, null, []))!;
        var items = factory.Services.GetRequiredService<GoalService>().List("Project")!.Items;
        var states = factory.Services.GetRequiredService<GoalStateService>();

        var waits = states.Standings("Project", items, _ => true)[key].Waits;
        Assert.Equal(["Which plan is cheaper?", "Check the bill"], waits.Select(wait => wait.Title));
        Assert.Equal([decision, "AGT-12", "AGT-13"], waits[0].Keys);
        Assert.Equal(["AGT-31"], waits[1].Keys);

        // A decision the person may not read gives away neither its id nor its cards.
        var hidden = states.Standings("Project", items, _ => false)[key].Waits;
        Assert.Equal([null, "Check the bill"], hidden.Select(wait => wait.Title));
        Assert.Empty(hidden[0].Keys);
    }

    [Fact]
    public async Task The_status_route_lists_a_breached_guardrail_as_a_problem_and_the_goal_list_counts_it()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var outcome = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Stage serves MemoWikis", owner = "product-manager",
        });
        var key = (await outcome.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal").GetProperty("key").GetString()!;
        using var guardrail = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "guardrail", title = "The software is secure", owner = "security-officer",
            checkWhat = "Open High findings", checkFrequency = "daily",
            threshold = "No open High finding older than 7 days", consequence = "Feature work pauses.", rank = 1,
        });
        var guardrailKey = (await guardrail.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal").GetProperty("key").GetString()!;
        foreach (var state in new[] { "healthy", "at-risk", "breached" })
        {
            using var moved = await client.PostAsJsonAsync($"/api/projects/Project/goals/{guardrailKey}/move",
                new { to = state, reason = "Check result." });
            Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        }
        var breachedAt = (await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{guardrailKey}"))
            .GetProperty("lastStateChange").GetProperty("at").GetString()!;

        var status = await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{key}/status");
        var problem = Assert.Single(status.GetProperty("problems").EnumerateArray());
        Assert.Equal(("guardrail-breached", guardrailKey, "The software is secure", "security-officer"),
            (problem.GetProperty("kind").GetString(), problem.GetProperty("ref").GetString(),
                problem.GetProperty("title").GetString(), problem.GetProperty("onIt").GetString()));
        Assert.Equal(DateTimeOffset.Parse(breachedAt, CultureInfo.InvariantCulture), problem.GetProperty("since").GetDateTimeOffset());
        var list = await client.GetFromJsonAsync<JsonElement>("/api/projects/Project/goals");
        Assert.All(list.GetProperty("items").EnumerateArray(), item => Assert.Equal(1, item.GetProperty("problemCount").GetInt32()));
    }

    [Fact]
    public async Task A_start_without_a_responsible_member_is_refused_with_409_until_the_Owner_chooses_one()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Costs fall", owner = "cost-controller",
        });
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var url = $"/api/projects/Project/goals/{goal.GetProperty("key").GetString()}";
        var responsible = goal.GetProperty("responsible");
        Assert.Equal((false, "cost-controller"), (responsible.GetProperty("filled").GetBoolean(), responsible.GetProperty("role").GetString()));

        using var refused = await client.PostAsJsonAsync(url + "/move", new { to = "active", reason = "Start." });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("responsible-missing", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        using var chosen = await client.PutAsJsonAsync(url, new { owner = "@pat", expectedRevision = goal.GetProperty("revision").GetString() });
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        var read = (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("responsible");
        Assert.Equal((true, "@pat", "Pat", "product-manager"), (read.GetProperty("filled").GetBoolean(), read.GetProperty("handle").GetString(),
            read.GetProperty("name").GetString(), read.GetProperty("role").GetString()));
        using var started = await client.PostAsJsonAsync(url + "/move", new { to = "active", reason = "Start." });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("dropped", false)]
    public async Task Only_owner_can_pause_or_leave_paused_and_the_date_is_persisted(string destination, bool withDate)
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        const string password = "correct horse battery staple!";
        var owner = security.Bootstrap(new BootstrapRequest("local.owner", password, "Owner"));
        var invitation = security.InviteUser(new InviteUserRequest("local.operator", "Operator",
            StudioRoles.Operator, [ProjectAccessAuthorization.AllProjectsGrant]));
        var op = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, password));
        using var ownerClient = SessionClient(owner.SessionToken, owner.CsrfToken);
        using var operatorClient = SessionClient(op.SessionToken, op.CsrfToken);
        using var tokenClient = NewClient();
        tokenClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            security.CreateApiToken(new CreateApiTokenRequest("Goal operator", StudioRoles.Operator, ["*"]), owner.User.Id).Secret);

        using var created = await ownerClient.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Deliver a result", owner = "product-manager", measure = "Result delivered",
        });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var proposed = (await created.Content.ReadFromJsonAsync<GoalWriteResult>())!.Goal!;
        var url = $"/api/projects/Project/goals/{proposed.Key}";
        var move = url + "/move";
        using var premature = await ownerClient.PostAsJsonAsync(move, new { to = "paused", reason = "Too early." });
        Assert.Equal(HttpStatusCode.Conflict, premature.StatusCode);
        using var activated = await operatorClient.PostAsJsonAsync(move, new { to = "active", reason = "Start work." });
        Assert.True(activated.IsSuccessStatusCode, await activated.Content.ReadAsStringAsync());
        var active = (await activated.Content.ReadFromJsonAsync<GoalWriteResult>())!.Goal!;
        var today = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var futureDate = today.AddDays(10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var pause = new MoveGoalRequest { To = "paused", Reason = "Waiting for funding.",
            PausedUntil = withDate ? futureDate : null, ExpectedRevision = active.Revision };

        await Refused(operatorClient, pause);
        await Refused(tokenClient, pause);
        foreach (var date in new[] { "", "tomorrow", "2027-02-30", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                     today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) })
        {
            using var invalid = await ownerClient.PostAsJsonAsync(move, pause with { PausedUntil = date });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("validation", (await invalid.Content.ReadFromJsonAsync<GoalWriteResult>())!.ErrorCode);
        }

        using var missingReason = await ownerClient.PostAsJsonAsync(move, pause with { Reason = null });
        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        using var pausedResponse = await ownerClient.PostAsJsonAsync(move, pause);
        Assert.True(pausedResponse.IsSuccessStatusCode, await pausedResponse.Content.ReadAsStringAsync());
        var paused = (await pausedResponse.Content.ReadFromJsonAsync<GoalWriteResult>())!.Goal!;
        var stored = (await ownerClient.GetFromJsonAsync<GoalView>(url))!;
        Assert.Equal(("paused", pause.PausedUntil, null, pause.Reason), (stored.State, stored.PausedUntil, stored.Health, stored.LastStateChange!.Reason));
        Assert.Equal(paused.Revision, stored.Revision);

        foreach (var to in new[] { "active", "dropped" })
        {
            var leave = new MoveGoalRequest { To = to, Reason = "End pause.", ExpectedRevision = paused.Revision };
            await Refused(operatorClient, leave);
            await Refused(tokenClient, leave);
        }
        using var skip = await ownerClient.PostAsJsonAsync(move, new { to = "achieved", reason = "Skip resume." });
        Assert.Equal(HttpStatusCode.Conflict, skip.StatusCode);
        using var resumed = await ownerClient.PostAsJsonAsync(move, new MoveGoalRequest
            { To = destination, Reason = "End pause.", ExpectedRevision = paused.Revision });
        Assert.True(resumed.IsSuccessStatusCode, await resumed.Content.ReadAsStringAsync());
        var final = (await ownerClient.GetFromJsonAsync<GoalView>(url))!;
        Assert.Equal((destination, null, "End pause."), (final.State, final.PausedUntil, final.LastStateChange!.Reason));
        Assert.Equal(destination == "active" ? "on-track" : null, final.Health);

        // AGT-5558: only the Owner brings an archived Outcome back; a dropped one stays.
        var back = new MoveGoalRequest { To = "active", Reason = "More to do." };
        if (destination == "active")
        {
            using var achieved = await operatorClient.PostAsJsonAsync(move, new { to = "achieved", reason = "Done." });
            Assert.True(achieved.IsSuccessStatusCode, await achieved.Content.ReadAsStringAsync());
            await Refused(operatorClient, back);
            await Refused(tokenClient, back);
        }
        using var returned = await ownerClient.PostAsJsonAsync(move, back);
        Assert.Equal(destination == "active" ? HttpStatusCode.OK : HttpStatusCode.Conflict, returned.StatusCode);

        HttpClient NewClient() => factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        HttpClient SessionClient(string session, string csrf)
        {
            var client = NewClient();
            client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
            client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
            client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
            return client;
        }

        async Task Refused(HttpClient client, MoveGoalRequest request)
        {
            using var response = await client.PostAsJsonAsync(move, request);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync());
            Assert.Equal("owner-required", (await response.Content.ReadFromJsonAsync<GoalWriteResult>())!.ErrorCode);
        }
    }

    [Fact]
    public void Goal_setting_and_draft_review_are_owner_only_and_operational_writes_keep_operator_permissions()
    {
        using var factory = Factory();
        var routes = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(route => route.RoutePattern.RawText?.Contains("/goals", StringComparison.Ordinal) == true)
            .ToList();

        Assert.Equal(IamPermissions.ProjectRead, Assert.Single(routes, route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/goals/{key}/decisions")
            .Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
        Assert.Equal(IamPermissions.ProjectRead, Assert.Single(routes, route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/goals/{key}/journal"
            && RoutePermissionCatalog.Methods(route).Contains("GET"))
            .Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
        Assert.Equal(IamPermissions.ProjectRead, Assert.Single(routes, route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/goals/{key}/status")
            .Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
        var ownerRoutes = routes.Where(route => route.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole == StudioRoles.Owner)
            .Select(route => route.RoutePattern.RawText).ToArray();
        Assert.Equal(5, ownerRoutes.Length);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/draft-decision", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/governance", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/continue-as-guardrail", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals", ownerRoutes);
        var writes = routes.Where(route => !ownerRoutes.Contains(route.RoutePattern.RawText)
            && !RoutePermissionCatalog.Methods(route).Contains("GET")).ToList();
        // Move, six milestone writes, the Dossier goal links and the journal write (AGT-5285).
        Assert.Equal(9, writes.Count);
        Assert.All(writes, route =>
        {
            Assert.Equal(StudioRoles.Operator, route.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole);
            Assert.Equal(IamPermissions.ProjectCardsWrite,
                RoutePermissionCatalog.Resolve(route, RoutePermissionCatalog.Methods(route)[0])?.Permission);
        });
    }

    [Fact]
    // clock-independent: calendar dates are stored and moved, with no assertion on today or display state.
    public async Task Milestone_routes_record_history_and_refuse_invalid_changes()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Restore", owner = "product-manager",
        });
        created.EnsureSuccessStatusCode();
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        var route = $"/api/projects/Project/goals/{key}/milestones";
        var firstRevision = goal.GetProperty("revision").GetString();
        using var anonymous = factory.CreateClient();
        using var forbidden = await anonymous.PostAsJsonAsync(route, new { title = "No", due = "2027-01-01", criteria = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);

        async Task Write(string suffix, object fields, bool edit = false, int entries = 1)
        {
            var body = JsonSerializer.SerializeToNode(fields)!.AsObject();
            body["expectedRevision"] = goal.GetProperty("revision").GetString();
            var length = goal.GetProperty("history").GetArrayLength();
            using var response = edit
                ? await client.PutAsJsonAsync(route + suffix, body)
                : await client.PostAsJsonAsync(route + suffix, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var updated = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
            Assert.NotEqual(goal.GetProperty("revision").GetString(), updated.GetProperty("revision").GetString());
            Assert.Equal(length + entries, updated.GetProperty("history").GetArrayLength());
            for (var index = length; index < length + entries; index++)
                Assert.Equal("milestone", updated.GetProperty("history")[index].GetProperty("field").GetString());
            goal = updated;
        }

        await Write("", new { title = "Review", due = "2027-01-01", criteria = new[] { "Proof" } });
        var service = factory.Services.GetRequiredService<AgentStudio.Goals.GoalService>();
        Assert.True(service.HoldsMilestone("Project", key, "M1"));
        Assert.False(service.HoldsMilestone("Project", key, "M9"));
        using var stale = await client.PostAsJsonAsync(route + "/M1/reach", new { expectedRevision = firstRevision });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("stale-revision", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        using var open = await client.PostAsJsonAsync(route + "/M1/reach", new { });
        Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        Assert.Equal("criteria-open", (await open.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        await Write("/M1", new { title = "Review complete" }, edit: true);
        await Write("/M1/criteria/C1", new { done = true, evidenceRef = "review:1" });
        await Write("/M1/move", new { toDue = "2027-01-02", reason = "More time" });
        // AGT-5279: the fixture project has no repository, so the chronicle proposal fails and
        // the reach keeps the milestone reached with a second history entry for the failure.
        await Write("/M1/reach", new { }, entries: 2);
        var reachedMilestone = goal.GetProperty("milestones")[0];
        Assert.Equal("reached", reachedMilestone.GetProperty("state").GetString());
        Assert.False(reachedMilestone.TryGetProperty("chronicleMilestoneId", out var link) && link.ValueKind != JsonValueKind.Null);
        Assert.StartsWith("M1: Chronicle milestone not proposed (",
            goal.GetProperty("history")[goal.GetProperty("history").GetArrayLength() - 1].GetProperty("reason").GetString());
        await Write("", new { title = "Second", due = "2027-01-03", criteria = Array.Empty<string>() });
        await Write("/M2/miss", new { reason = "Missed target" });
        foreach (var id in new[] { "M1", "M2" })
        {
            using var terminal = await client.PostAsJsonAsync(route + $"/{id}/move", new { toDue = "2027-01-04", reason = "Late" });
            Assert.Equal(HttpStatusCode.Conflict, terminal.StatusCode);
            Assert.Equal("invalid-transition", (await terminal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task Milestone_routes_admit_project_operator_tokens_and_refuse_other_tokens()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("goal.owner", "fixture password for goals!", null));
        var goals = factory.Services.GetRequiredService<GoalService>();
        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Restore", Owner = "product-manager",
        }, owner.User);
        Assert.True(created.Success, created.Error);
        var goal = created.Goal!;
        var route = $"/api/projects/Project/goals/{goal.Key}/milestones";
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });
        var body = new { title = "Review", due = "2027-01-01", criteria = Array.Empty<string>(), expectedRevision = goal.Revision };

        async Task WriteAs(string role, string project, HttpStatusCode expected)
        {
            var token = security.CreateApiToken(new CreateApiTokenRequest("milestone " + project, role, [project]), owner.User.Id);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);
            using var response = await client.PostAsJsonAsync(route, body);
            Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        }

        await WriteAs(StudioRoles.Viewer, "Project", HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "other", HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "Project", HttpStatusCode.OK);
        var updated = goals.Get("Project", goal.Key)!;
        Assert.Single(updated.Milestones);
        Assert.Equal(goal.History.Length + 1, updated.History.Length);
    }

    [Fact]
    public async Task Journal_route_merges_goal_records_and_stored_entries_and_pages_with_before()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Restore", owner = "product-manager",
        });
        created.EnsureSuccessStatusCode();
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal").GetProperty("key").GetString()!;
        using var moved = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new { to = "active", reason = "Start." });
        moved.EnsureSuccessStatusCode();
        using var milestone = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/milestones",
            new { title = "Review", due = "2027-01-01", criteria = Array.Empty<string>() });
        milestone.EnsureSuccessStatusCode();
        using var shifted = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/milestones/M1/move",
            new { toDue = "2027-01-02", reason = "More time" });
        shifted.EnsureSuccessStatusCode();
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        var decisions = factory.Services.GetRequiredService<StudioDecisionStore>();
        var decision = decisions.Create("goal-journal", "Project", "Keep the old host", [],
            new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("choice", clock.GetUtcNow().UtcDateTime, "keep", null, "operator"))!;
        var projectId = factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!.Id;
        factory.Services.GetRequiredService<GoalJournalStore>().Append(projectId, key, clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            "@lead-agt", "team-member", GoalJournalKinds.TeamLeadReport, "Would request a decision on M1.");

        var journal = $"/api/projects/Project/goals/{key}/journal";
        var full = await client.GetFromJsonAsync<GoalJournalPage>(journal);
        Assert.Null(full!.NextBefore);
        Assert.Equal(full.Entries.OrderByDescending(entry => entry.At).Select(entry => entry.Id), full.Entries.Select(entry => entry.Id));
        Assert.Equal(GoalJournalKinds.TeamLeadReport, full.Entries[0].Kind);
        Assert.Equal(["milestone", "milestone", "state", "state"],
            full.Entries.Where(entry => entry.Id.StartsWith("history:", StringComparison.Ordinal)).Select(entry => entry.Kind));
        Assert.Equal([decision], Assert.Single(full.Entries, entry => entry.Kind == GoalJournalKinds.Decision).Refs);
        Assert.Equal(["M1"], full.Entries.First(entry => entry.Kind == GoalJournalKinds.Milestone).Refs);

        var paged = new List<string>();
        string? before = null;
        do
        {
            var page = await client.GetFromJsonAsync<GoalJournalPage>(
                journal + "?limit=2" + (before is null ? "" : "&before=" + Uri.EscapeDataString(before)));
            Assert.InRange(page!.Entries.Count, 1, 2);
            paged.AddRange(page.Entries.Select(entry => entry.Id));
            before = page.NextBefore;
        }
        while (before is not null && paged.Count <= full.Entries.Count);
        Assert.Equal(full.Entries.Select(entry => entry.Id), paged);

        foreach (var (url, status) in new[]
        {
            (journal + "?limit=0", HttpStatusCode.BadRequest),
            (journal + "?before=yesterday", HttpStatusCode.BadRequest),
            ("/api/projects/Project/goals/AGT-G404/journal", HttpStatusCode.NotFound),
        })
        {
            using var refused = await client.GetAsync(url);
            Assert.Equal(status, refused.StatusCode);
        }
    }

    [Fact]
    public async Task Journal_write_stores_an_operator_entry_with_studio_time_and_author_and_copies_it_to_the_operator_log()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Restore", owner = "product-manager",
        });
        created.EnsureSuccessStatusCode();
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal").GetProperty("key").GetString()!;
        var journal = $"/api/projects/Project/goals/{key}/journal";
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        var before = clock.GetUtcNow().UtcDateTime;

        // at and author in the body are not part of the contract; Studio sets both.
        using var written = await client.PostAsJsonAsync(journal, new
        {
            kind = "operator", text = " Paused the deploy cards. ", refs = new[] { "AGT-12", "M1", "DEC-AGT-5", "MS-31", "AGT-12" },
            at = "2020-01-01T00:00:00Z", author = "someone-else",
        });
        Assert.True(written.IsSuccessStatusCode, await written.Content.ReadAsStringAsync());
        var answer = (await written.Content.ReadFromJsonAsync<GoalJournalWriteResponse>())!;
        var entry = answer.Entry;
        Assert.True(answer.ActivityLogged);
        Assert.Equal((GoalJournalKinds.Operator, "operator", "Paused the deploy cards."), (entry.Kind, entry.AuthorKind, entry.Text));
        // The local profile names the caller by its client id, as the operator log does.
        Assert.Equal("client:local-default", entry.Author);
        Assert.InRange(entry.At, before, clock.GetUtcNow().UtcDateTime);
        Assert.Equal(DateTimeKind.Utc, entry.At.Kind);
        Assert.Equal(["AGT-12", "M1", "DEC-AGT-5", "MS-31"], entry.Refs);
        var read = await client.GetFromJsonAsync<GoalJournalPage>(journal);
        Assert.Equal(entry.Id, Assert.Single(read!.Entries, item => item.Kind == GoalJournalKinds.Operator).Id);
        var logged = Assert.Single(factory.Services.GetRequiredService<OperatorCoordinationStore>().Read("Project", 0));
        Assert.Equal(("observed", entry.Author, $"Paused the deploy cards. (goal {key})"), (logged.Kind, logged.Actor, logged.Text));
        Assert.Equal(["AGT-12"], logged.CardKeys);

        foreach (var (body, status, code) in new (object Body, HttpStatusCode Status, string Code)[]
        {
            (new { kind = "operator", text = new string('x', 4_001) }, HttpStatusCode.BadRequest, "validation"),
            (new { kind = "operator", text = "  " }, HttpStatusCode.BadRequest, "validation"),
            (new { kind = "operator", text = "Note", refs = Enumerable.Range(1, 21).Select(n => $"AGT-{n}").ToArray() }, HttpStatusCode.BadRequest, "validation"),
            (new { kind = "operator", text = "Note", refs = new[] { "../escape" } }, HttpStatusCode.BadRequest, "validation"),
            (new { kind = "state", text = "Derived kinds are not written." }, HttpStatusCode.BadRequest, "validation"),
            (new { kind = "team-lead-report", text = "Only the publication path writes reports." }, HttpStatusCode.Forbidden, "team-lead-report-platform-only"),
        })
        {
            using var refused = await client.PostAsJsonAsync(journal, body);
            Assert.True(refused.StatusCode == status, await refused.Content.ReadAsStringAsync());
            Assert.Equal(code, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
        Assert.Equal(4_000, GoalJournalEntryPolicy.MaxText);
        using var longest = await client.PostAsJsonAsync(journal, new { kind = "operator", text = new string('x', 4_000) });
        Assert.True(longest.IsSuccessStatusCode, await longest.Content.ReadAsStringAsync());
        using var unknown = await client.PostAsJsonAsync("/api/projects/Project/goals/AGT-G404/journal", new { kind = "operator", text = "Note" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var stored = factory.Services.GetRequiredService<GoalJournalStore>().List(
            factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!.Id, key);
        Assert.Equal([GoalJournalKinds.Operator, GoalJournalKinds.Operator], stored.Select(item => item.Kind));
    }

    [Fact]
    public async Task Journal_write_refuses_an_operator_entry_without_the_operator_role_or_cards_write()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("goal.owner", "fixture password for goals!", null));
        var goals = factory.Services.GetRequiredService<GoalService>();
        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Restore", Owner = "product-manager",
        }, owner.User);
        Assert.True(created.Success, created.Error);
        var route = $"/api/projects/Project/goals/{created.Goal!.Key}/journal";
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });

        async Task WriteAs(string role, string project, string kind, HttpStatusCode expected)
        {
            var token = security.CreateApiToken(new CreateApiTokenRequest("journal " + role + " " + project, role, [project]), owner.User.Id);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);
            using var response = await client.PostAsJsonAsync(route, new { kind, text = "Note." });
            Assert.True(response.StatusCode == expected, $"{role} {project} {kind}: {await response.Content.ReadAsStringAsync()}");
        }

        await WriteAs(StudioRoles.Viewer, "Project", GoalJournalKinds.Operator, HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "other", GoalJournalKinds.Operator, HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "Project", GoalJournalKinds.TeamLeadReport, HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "Project", GoalJournalKinds.Operator, HttpStatusCode.OK);
        var stored = factory.Services.GetRequiredService<GoalJournalStore>().List(
            factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!.Id, created.Goal.Key);
        Assert.Equal(GoalJournalKinds.Operator, Assert.Single(stored).Kind);
    }

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var password = string.Join(' ', "goal", "owner", "battery", "staple!");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "local.owner", password, displayName = "Local Owner" }))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "local.owner", password })).EnsureSuccessStatusCode();
        return client;
    }

    private WebApplicationFactory<Program> Factory(string profile = SecurityProfiles.Local)
    {
        // The Outcomes these tests start belong to the role product-manager; this member fills it.
        GoalServiceTests.WriteMembers(Path.Combine(_root, ".metadata", "team-members"), DefaultWorkspace.Id,
            GoalServiceTests.Activation("product-manager") with
            {
                InstanceId = "product-instance", Name = "Pat", DisplayName = "Pat", Handle = "@pat",
                Place = new TeamMemberPlace(TeamMemberPlaces.Workspace, DefaultWorkspace.Id),
            });
        var factory = new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = profile,
                ["AllowedHosts"] = profile == SecurityProfiles.Networked ? "studio.test" : "*",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
            }));
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_root, ".orchestrator", "jobs"), "Project", DefaultWorkspace.Id);
        return factory;
    }
}
