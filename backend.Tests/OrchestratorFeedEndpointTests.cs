using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5413: the workspace feed keeps its finished parts until a source
/// changed, answers an unchanged request with 304, shortens long texts, and
/// composes every row and count from the projects of the caller only.
/// </summary>
public sealed class OrchestratorFeedEndpointTests(OrchestratorFeedEndpointTests.Fixture fixture)
    : IClassFixture<OrchestratorFeedEndpointTests.Fixture>
{
    private const string Feed = "/api/runner/orchestrator-feed";
    private const string SecretTitle = "Confidential merger plan";
    private MagazineEndpointTests.Host Host => fixture.Host;
    private OrchestratorFeedReader Reader => Host.Services.GetRequiredService<OrchestratorFeedReader>();
    private SteeringFeedbackProjection Feedback => Host.Services.GetRequiredService<SteeringFeedbackProjection>();
    private AttemptAuthorityService Attempts => Host.Services.GetRequiredService<AttemptAuthorityService>();

    [Fact]
    public async Task Unchanged_requests_scan_the_index_once_build_no_feedback_and_answer_304()
    {
        Host.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        var scans = Reader.IndexScans;
        var first = await Get(Host.OwnerSession);
        var builds = Feedback.HistoryBuilds;
        var second = await Get(Host.OwnerSession);
        var conditional = await Get(Host.OwnerSession, first.Etag);

        Assert.Equal(scans + 1, Reader.IndexScans);
        Assert.Equal(builds, Feedback.HistoryBuilds);
        Assert.NotNull(first.Etag);
        Assert.Equal(first.Etag, second.Etag);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(HttpStatusCode.NotModified, conditional.Status);
        Assert.Equal("", conditional.Body);
        Assert.Equal(first.Etag, conditional.Etag);
    }

    [Fact]
    public async Task New_attempt_builds_the_feedback_of_its_card_only_and_a_heartbeat_builds_none()
    {
        var before = await Get(Host.OwnerSession);
        var builds = Feedback.HistoryBuilds;
        var run = Attempts.AcquireRun("ALPHA-1499", Host.AlphaId, null, "runner", "host", 600, "new-attempt").RunAttempt!;

        var after = await Get(Host.OwnerSession, before.Etag);
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.Equal(builds + 1, Feedback.HistoryBuilds);
        Assert.Contains(Rows(after, "entries"), row => (string?)row["attemptId"] == run.AttemptId
            && (string?)row["project"] == "Alpha" && (string?)row["summary"] == "run: running");

        Attempts.RenewRun(new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "heartbeat"),
            "runner", 600);
        Assert.Equal(HttpStatusCode.NotModified, (await Get(Host.OwnerSession, after.Etag)).Status);
        Assert.Equal(builds + 1, Feedback.HistoryBuilds);
    }

    [Fact]
    public async Task Reader_without_a_project_gets_no_entry_title_or_count_of_it_after_an_owner_filled_the_cache()
    {
        // One route outage joins a card of each project into one incident.
        foreach (var key in new[] { "ALPHA-1498", "BETA-1498" })
        {
            var run = Attempts.AcquireRun(key, "repo", null, "runner", "shared-host", 600, "outage-" + key).RunAttempt!;
            Assert.True(Attempts.RevokeRunForOperatorMove(key, run.AttemptId, "route lost"));
        }
        Host.Services.GetRequiredService<TimelineLog>().Append(fixture.CardFolder("beta", 1498),
            TimelineEventKinds.PromptCreated, "human:owner", "Created");
        Host.Services.GetRequiredService<OrchestratorLog>().Append(fixture.ProjectFolder("beta"),
            new OrchestratorLogEntry { Topic = "beta-only", Summary = SecretTitle });

        var owner = await Get(Host.OwnerSession);
        var viewer = await Get(Host.AlphaViewerSession, owner.Etag);

        Assert.Contains("Route incident: 2 affected attempt(s)", owner.Body, StringComparison.Ordinal);
        Assert.Contains(SecretTitle, owner.Body, StringComparison.Ordinal);
        Assert.Contains(Rows(owner, "ownerEntries"), row => (string?)row["project"] == "Beta");

        Assert.Equal(HttpStatusCode.OK, viewer.Status);
        Assert.NotEqual(owner.Etag, viewer.Etag);
        Assert.Contains("Route incident: 1 affected attempt(s)", viewer.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Route incident: 2", viewer.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("beta", viewer.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SecretTitle, viewer.Body, StringComparison.Ordinal);

        var beta = Rows(owner, "entries").First(row => (string?)row["topic"] == "beta-only");
        Assert.Equal(HttpStatusCode.OK, (await Entry(Host.OwnerSession, beta)).Status);
        // The access check refuses the project before the handler runs, with the answer of an unknown project.
        var refused = await Entry(Host.AlphaViewerSession, beta);
        beta["project"] = "No such project";
        var unknown = await Entry(Host.AlphaViewerSession, beta);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(unknown.Status, refused.Status);
        Assert.Equal(unknown.Body.Replace("No such project", "Beta", StringComparison.Ordinal), refused.Body);
    }

    [Fact]
    public async Task Timeline_rows_follow_an_owner_action_and_a_system_event_keeps_the_tag()
    {
        var timeline = Host.Services.GetRequiredService<TimelineLog>();
        var before = await Get(Host.OwnerSession);
        timeline.Append(fixture.CardFolder("alpha", 3), TimelineEventKinds.LaneChanged, TimelineActors.System, "automatic");
        Assert.Equal(HttpStatusCode.NotModified, (await Get(Host.OwnerSession, before.Etag)).Status);

        timeline.Append(fixture.CardFolder("alpha", 3), TimelineEventKinds.LaneChanged, "human:owner", "moved by the owner");
        var after = await Get(Host.OwnerSession, before.Etag);
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.Contains(Rows(after, "ownerEntries"), row => (string?)row["summary"] == "ALPHA-3: moved by the owner");
    }

    [Fact]
    public async Task Long_texts_are_shortened_in_the_list_and_complete_in_the_entry_route()
    {
        using var host = new MagazineEndpointTests.Host(TestHostFactory.RemoveBackgroundHostedServices);
        var log = host.Services.GetRequiredService<OrchestratorLog>();
        var project = Path.Combine(host.Workspace, "projects", "alpha");
        var at = host.Clock.GetUtcNow().UtcDateTime;
        // Every pair of rows shares project, time and topic; only the text tells them apart.
        for (var i = 0; i < 200; i++)
            Assert.True(log.Append(project, new OrchestratorLogEntry
            {
                Ts = at.AddSeconds(-(i / 2)), Topic = "long", Summary = Text('s', i), Reasoning = Text('r', i),
            }));

        var reply = await host.Send("GET", Feed, null, host.OwnerSession);
        Assert.InRange(Encoding.UTF8.GetByteCount(reply.Body), 1, 200 * 1024 - 1);
        var rows = Rows(reply, "entries");
        Assert.Equal(200, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(200, ((string)row["summary"]!).Length);
            Assert.Equal(240, ((string)row["reasoning"]!).Length);
            Assert.True((bool)row["truncated"]!);
        });

        foreach (var row in rows.Take(2))
        {
            var entry = JsonNode.Parse((await Entry(host, host.OwnerSession, row)).Body)!;
            Assert.Equal(2000, ((string)entry["summary"]!).Length);
            Assert.Equal(2000, ((string)entry["reasoning"]!).Length);
            Assert.StartsWith(((string)row["summary"]!)[..199], (string)entry["summary"]!, StringComparison.Ordinal);
        }
        // Two rows share this address, so an unknown text id must not answer with either of them.
        var ambiguous = rows[0].DeepClone();
        ambiguous["textId"] = "0000000000000000";
        Assert.Equal(HttpStatusCode.NotFound, (await Entry(host, host.OwnerSession, ambiguous)).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Send("GET", Feed + "/entry?project=Alpha&ts=never&topic=long", null, host.OwnerSession)).Status);

        static string Text(char fill, int index) => $"{index:D4} ".PadRight(2000, fill);
    }

    [Fact]
    public void Short_texts_stay_as_they_are_and_a_cut_never_splits_a_character()
    {
        var row = new OrchestratorFeedRow(null, null, default, "action", "t", new string('a', 200), new string('b', 240), null);
        Assert.Same(row, FeedText.Shorten(row));

        var cut = FeedText.Shorten(row with { Summary = new string('a', 198) + "\U0001F600 tail" });
        Assert.Equal(new string('a', 198) + "…", cut.Summary);
        Assert.Equal(row.Reasoning, cut.Reasoning);
        Assert.True(cut.Truncated);
    }

    private Task<MagazineEndpointTests.Reply> Get(MagazineEndpointTests.Session session, string? etag = null)
        => Host.Send("GET", Feed, null, session, ifNoneMatch: etag);

    private Task<MagazineEndpointTests.Reply> Entry(MagazineEndpointTests.Session session, JsonNode row)
        => Entry(Host, session, row);

    private static Task<MagazineEndpointTests.Reply> Entry(
        MagazineEndpointTests.Host host, MagazineEndpointTests.Session session, JsonNode row)
        => host.Send("GET", $"{Feed}/entry?project={row["project"]}&ts={Uri.EscapeDataString((string)row["ts"]!)}"
            + $"&topic={row["topic"]}&textId={row["textId"]}", null, session);

    private static List<JsonNode> Rows(MagazineEndpointTests.Reply reply, string group)
        => JsonNode.Parse(reply.Body)![group]!.AsArray().Select(row => row!).ToList();

    /// <summary>3,000 cards in two projects; the highest numbers are the most recently written.</summary>
    public sealed class Fixture : IDisposable
    {
        private const int CardsPerProject = 1500;

        public Fixture()
        {
            Host = new MagazineEndpointTests.Host(TestHostFactory.RemoveBackgroundHostedServices, Seed);
            // The host registers its projects after the index was first published.
            Host.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        }

        internal MagazineEndpointTests.Host Host { get; }

        internal string ProjectFolder(string project) => Path.Combine(Host.Workspace, "projects", project);

        internal string CardFolder(string project, int number)
            => Path.Combine(ProjectFolder(project), TaskStates.Ready, $"{project}-{number}");

        private static void Seed(string workspace)
        {
            for (var number = 0; number < CardsPerProject; number++)
                foreach (var project in new[] { "alpha", "beta" })
                {
                    var id = $"{project}-{number}";
                    var folder = Path.Combine(workspace, "projects", project, TaskStates.Ready, id);
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
                    {
                        id, key = id.ToUpperInvariant(), title = $"Card {id}", state = TaskStates.Ready, order = number,
                        agent = "claude", cliType = "claude", ownerClientId = DefaultClientIdentity.Id, createdAt = "2026-11-10T08:00:00Z", // clock-independent: the feed orders cards by file activity
                    }));
                }
        }

        public void Dispose() => Host.Dispose();
    }
}
