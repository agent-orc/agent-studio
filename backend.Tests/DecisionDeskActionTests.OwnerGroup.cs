using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5490: the group "Finished, only you can accept" and the hint behind it.</summary>
// clock-independent: the review and check times are fixture data and are only compared with each other.
public sealed partial class DecisionDeskActionTests
{
    private const string Finding = "The retry loop never ends. It needs a limit.";

    [Fact]
    public async Task Owner_group_names_the_reason_and_the_later_check_in_the_list_the_brief_and_the_hint()
    {
        string[] keys = [Key, "ALPHA-2", "ALPHA-3", "ALPHA-4"];
        foreach (var key in keys) WriteCard(content: "concerns", key: key);
        using var host = Build();
        PublishFacts(host, new()
        {
            [Key] = (Blocked(), IntegrationStatuses.Integrated),
            ["ALPHA-2"] = (Review("IntegrationBranchDefect", "integration-red"), IntegrationStatuses.Integrated),
            ["ALPHA-3"] = (Review("Pass", "passed"), IntegrationStatuses.Integrated),
            ["ALPHA-4"] = (Blocked(), IntegrationStatuses.Pending),
        });
        using var client = Client(host);

        var rows = await Rows(client, "/api/operator/attention");
        var problem = rows[Key]["ownerAcceptance"]!;
        Assert.Equal("The last review found a problem: The retry loop never ends.", (string?)problem["sentence"]);
        Assert.Equal("evidence-red", (string?)problem["codes"]![0]);
        Assert.True((bool)problem["selectable"]!);
        Assert.Equal("A later full check with this change was green.", (string?)problem["laterCheck"]!["sentence"]);
        Assert.EndsWith("/deploy?view=operations&afterMergeRun=full-1", (string?)problem["laterCheck"]!["href"]);
        Assert.Equal("The review failed because develop was red at that time, not because of this card.",
            (string?)rows["ALPHA-2"]["ownerAcceptance"]!["sentence"]);
        // Nothing keeps an acceptable card, or one that is not integrated, for the Owner here.
        Assert.Null(rows["ALPHA-3"]["ownerAcceptance"]);
        Assert.Null(rows["ALPHA-4"]["ownerAcceptance"]);

        var brief = await Rows(client, "/api/operator/attention/brief");
        Assert.Equal((string?)problem["sentence"], (string?)brief[Key]["ownerReason"]!["sentence"]);
        Assert.Equal((string?)problem["laterCheck"]!["href"], (string?)brief[Key]["ownerReason"]!["checkHref"]);
        Assert.Null(brief["ALPHA-3"]["ownerReason"]);

        // The hint route reads the card's own files, which hold no review report here.
        var hint = (await client.GetFromJsonAsync<JsonNode>($"/api/tasks/{Key}/review-projection?project={Project}"))!["acceptanceHint"]!;
        Assert.False((bool)hint["acceptable"]!);
        Assert.Equal(AcceptanceHintCodes.EvidenceMissing, (string?)hint["reasons"]![0]!["code"]);
        Assert.Equal((string?)hint["reasons"]![0]!["detail"], (string?)hint["reasons"]![0]!["facts"]![0]!["detail"]);
    }

    [Fact]
    public async Task Owner_group_names_the_gap_once_and_other_finished_cards_keep_the_plain_sentence()
    {
        string[] keys = [Key, "ALPHA-4"];
        foreach (var key in keys) WriteCard(content: "concerns", key: key);
        using var host = Build();
        PublishFacts(host, new()
        {
            [Key] = (Blocked(), IntegrationStatuses.Integrated),
            ["ALPHA-4"] = (Blocked(), IntegrationStatuses.Pending),
        });
        var project = host.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!.Id;
        host.Services.GetRequiredService<OperatorDecisionLog>().Append(keys.Select(key => new OperatorDecisionFact(
            OperatorDecisionTypes.AcceptanceCandidateChanged, $"acceptance-rail.candidate-changed|{key}|waiting", project, key, "",
            _clock.GetUtcNow().UtcDateTime, [])
        {
            AcceptanceCandidate = new(key, key, Project, TaskStates.HumanReview, key, "waiting",
                AcceptanceReadinessClasses.NotIntegrated, "", "human-operator", null, null, null, null, null, null, null, null,
                _clock.GetUtcNow().UtcDateTime, null, null),
        }).ToArray());
        using var client = Client(host);

        const string gap = "The work is not merged yet.";
        foreach (var (route, field) in new[] { ("/api/operator/attention", "plainReason"), ("/api/operator/attention/brief", "shortText") })
        {
            var rows = await Rows(client, route);
            Assert.DoesNotContain(gap, (string?)rows[Key][field]);
            Assert.EndsWith(gap, (string?)rows["ALPHA-4"][field]);
        }
    }

    [Fact]
    public async Task Operator_token_cannot_accept_a_card_of_the_owner_group()
    {
        WriteCard(content: "concerns");
        using var host = Build(networked: true);
        PublishFacts(host, new() { [Key] = (Blocked(), IntegrationStatuses.Integrated) });
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
        var token = security.CreateApiToken(new CreateApiTokenRequest("desk operator", StudioRoles.Operator, [Project],
            _clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.User.Id).Secret;
        var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("desk agent", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), owner.User.Id);
        var session = security.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), owner.User.Id).Secret;

        // Neither sees the group. An attempt waits for the Owner's own approval, as before, and moves nothing.
        foreach (var (name, secret) in new[] { ("token", token), ("session", session) })
        {
            using var client = Client(host, secret);
            Assert.Null((await Rows(client, "/api/operator/attention"))[Key]["ownerAcceptance"]);
            Assert.Null((await Rows(client, "/api/operator/attention/brief"))[Key]["ownerReason"]);
            var detail = await Detail(client);
            using var lease = await client.PostAsync($"/api/tasks/{Key}/attention?project={Project}", null);
            var waiting = await Receipt(Command(client, "accept-with-reason", detail, requestKey: name), HttpStatusCode.Accepted);
            Assert.Equal("pending-approval", waiting.Status);
            Assert.Null(waiting.ApprovedBy);
            Assert.Null(waiting.Effect);
            Assert.Equal(TaskStates.HumanReview, Find(host).State);
        }
    }

    [Fact]
    public async Task One_refused_card_does_not_stop_the_other_acceptances()
    {
        string[] keys = [Key, "ALPHA-2", "ALPHA-3"];
        foreach (var key in keys) WriteCard(content: "concerns", report: key != "ALPHA-2", key: key);
        using var host = Build();
        PublishFacts(host, keys.ToDictionary(key => key, _ => (Blocked(), IntegrationStatuses.Integrated)));
        using var client = Client(host);
        var rows = await Rows(client, "/api/operator/attention");
        Assert.All(keys, key => Assert.True((bool)rows[key]["ownerAcceptance"]!["selectable"]!));

        var receipts = new Dictionary<string, DecisionDeskReceipt>();
        foreach (var key in keys)
            receipts[key] = await Receipt(Command(client, "accept-with-reason", await Detail(client, key),
                requestKey: "group-" + key, card: key), key == "ALPHA-2" ? HttpStatusCode.Conflict : HttpStatusCode.OK);

        Assert.Equal(["applied", "refused", "applied"], keys.Select(key => receipts[key].Status));
        Assert.Contains("results/report.html", receipts["ALPHA-2"].Failure?.GetProperty("error").GetString());
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        Assert.Equal([TaskStates.Completed, TaskStates.HumanReview, TaskStates.Completed],
            keys.Select(key => scanner.FindJob(key, Store)!.State));
    }

    private static ReviewProjectionView Review(string outcome, string buildTests) => new()
    {
        Attempts = [new ReviewAttempt
        {
            Plane = ReviewPlane.Remote, AttemptId = "review-1", Outcome = outcome, BuildTestsResult = buildTests,
            ReportRef = "remote-review-grade-review-1.md",
        }],
        Rounds = 1, LatestOutcome = outcome, LatestReceivedAt = new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc),
    };

    private static ReviewProjectionView Blocked() => Review("ProductFailure", "passed") with
    {
        BlockingAspects = [new ReviewProjectionBlockingAspect { Aspect = "code-quality", Reason = Finding }],
    };

    /// <summary>Publishes the facts an index run would, without Git.</summary>
    private void PublishFacts(WebApplicationFactory<Program> host, Dictionary<string, (ReviewProjectionView Review, string Status)> facts)
    {
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        var cards = facts.ToDictionary(row => scanner.FindJob(row.Key, Store)!, row => row.Value);
        host.Services.GetRequiredService<TaskListGitProjectionCache>().SetSnapshot(cards.Keys.First().WatchPath,
            TaskListGitProjection.Empty with
            {
                ReviewProjection = cards.ToDictionary(row => row.Key.TaskKey, row => row.Value.Review),
                Integration = cards.ToDictionary(row => row.Key.TaskKey, row => new TaskIntegrationStatus
                {
                    Status = row.Value.Status,
                    FullCheck = new TaskFullCheck("full-1", new string('b', 40), _clock.GetUtcNow().AddHours(-1)),
                }),
            }, _clock.GetUtcNow());
    }

    private static async Task<Dictionary<string, JsonNode>> Rows(HttpClient client, string route)
        => (await client.GetFromJsonAsync<JsonNode>(route))!["items"]!.AsArray()
            .Where(item => item!["cardKey"] is not null).ToDictionary(item => (string)item!["cardKey"]!, item => item!);
}
