// clock-independent: the dated slug is an article name; the host's FakeTimeProvider sets every timestamp.
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// ED-11 (AGT-4322): an article revision that asks the owner to act becomes
/// one typed owner-attention event and one row in the workspace Feed. The
/// event is derived at the revision boundary, so replay, polling and restart
/// add nothing; a changed or reopened ask adds exactly one event; and the
/// Feed checks every Magazine scope before it reads a title or a count.
/// </summary>
public sealed class MagazineOwnerFeedTests(MagazineEndpointTests.Host host) : IClassFixture<MagazineEndpointTests.Host>
{
    private const string FeedPath = "/api/runner/orchestrator-feed";

    [Fact]
    public async Task Accepted_research_with_two_owner_items_projects_one_row_and_replay_adds_none()
    {
        const string slug = "owner-research";
        var items = new[]
        {
            Ask("rotate-keys", "Rotate the deploy keys before Friday.", 96),
            Ask("approve-budget", "Approve the scanner budget.", 88),
            Routine("routine-1", 70),
        };
        var card = await AcceptedResearchArticleTests.Create(host,
            AcceptedResearchArticleTests.Destination(host, slug), items: items);
        card = await AcceptedResearchArticleTests.EnterReview(host, card);
        var decisions = await Task.WhenAll(
            AcceptedResearchArticleTests.Decide(host, card),
            AcceptedResearchArticleTests.Decide(host, card));
        Assert.Contains(decisions, reply => reply.Status == HttpStatusCode.OK);

        // Replay the acceptance after a restart: the publisher finds its receipt.
        var store = Store();
        var restarted = ActivatorUtilities.CreateInstance<AcceptedResearchArticlePublisher>(host.Services,
            new MagazineStore(store.Root, host.Clock));
        restarted.Reconcile(CancellationToken.None);
        restarted.Reconcile(CancellationToken.None);

        var row = Assert.Single(await Rows(host.OwnerSession, slug));
        Assert.Equal("alert", row["kind"]!.GetValue<string>());
        Assert.Equal(MagazineOwnerAttentionFeed.Topic, row["topic"]!.GetValue<string>());
        Assert.Equal("Alpha", row["project"]!.GetValue<string>());
        var magazine = row["magazine"]!;
        Assert.Equal(host.AlphaScope, magazine["scope"]!.GetValue<string>());
        Assert.Equal(1, magazine["revision"]!.GetValue<int>());
        Assert.Equal(2, magazine["ownerItems"]!.GetValue<int>());
        Assert.Equal(96, magazine["score"]!.GetValue<int>());
        Assert.Equal("open", magazine["status"]!.GetValue<string>());
        Assert.Equal("first", magazine["reason"]!.GetValue<string>());
        Assert.Equal($"{host.AlphaScope}/{slug}@1", magazine["eventId"]!.GetValue<string>());

        // The cited revision opens through the Magazine reader route.
        var opened = await host.Send("GET",
            $"/api/magazine/{magazine["scope"]}/{magazine["slug"]}?revision={magazine["revision"]}", null, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, opened.Status);
    }

    [Fact]
    public async Task Manual_put_and_dated_decision_brief_use_the_same_producer_and_a_quiet_score_adds_nothing()
    {
        var scope = "workspace:" + host.AlphaWorkspaceId;
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", $"/api/magazine/{scope}/owner-manual",
            Put("Manual report", "report", [Ask("sign-contract", "Sign the hosting contract.", 91)]), host.OwnerSession)).Status);
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", "/api/magazine/installation/owner-daily-2026-11-28",
            Put("Daily lead 28 November", "decision-brief",
                [Ask("enroll-device", "Enroll the new signing device.", 80), Routine("follow-up", 60)]), host.OwnerSession)).Status);
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", $"/api/magazine/{scope}/owner-quiet",
            Put("Quiet report", "report", [Routine("critical-but-routine", 100)]), host.OwnerSession)).Status);

        var manual = Assert.Single(await Rows(host.OwnerSession, "owner-manual"));
        Assert.Equal(scope, manual["magazine"]!["scope"]!.GetValue<string>());
        Assert.Equal(1, manual["magazine"]!["ownerItems"]!.GetValue<int>());
        var brief = Assert.Single(await Rows(host.OwnerSession, "owner-daily-2026-11-28"));
        Assert.Equal("installation", brief["magazine"]!["scope"]!.GetValue<string>());
        Assert.Equal(80, brief["magazine"]!["score"]!.GetValue<int>());
        Assert.Empty(await Rows(host.OwnerSession, "owner-quiet"));
        Assert.Empty(Store().OwnerAttention(MagazineScope.Installation).Where(article => article.Slug == "owner-quiet"));
    }

    [Fact]
    public async Task Cosmetic_polling_and_restart_add_nothing_while_a_change_or_reopening_adds_one_event()
    {
        var scope = host.AlphaScope;
        const string slug = "owner-lifecycle";
        var path = $"/api/magazine/{scope}/{slug}";
        var ask = Ask("rotate-keys", "Rotate the deploy keys.", 95);
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", path, Put("Keys", "report", [ask]), host.OwnerSession)).Status);

        // Cosmetic: a new title, headline, score and body; the proposal differs only in case, spacing and the full stop.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        var cosmetic = ask with { Headline = "Deploy keys are old", Importance = 97, Proposal = "  rotate the   DEPLOY keys " };
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", path, Put("Keys, corrected", "report", [cosmetic]),
            host.OwnerSession, ifMatch: "\"1\"")).Status);
        Assert.Single(await Rows(host.OwnerSession, slug));
        Assert.Single(await Rows(host.OwnerSession, slug));
        Assert.Single(MagazineOwnerAttentionFeed.Read(new MagazineStore(Store().Root, host.Clock),
            host.Services.GetRequiredService<ProjectRegistry>(), Allow), row => row.Magazine.Slug == slug);

        // A materially different action supersedes the first event.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", path,
            Put("Keys", "report", [ask with { Proposal = "Revoke the leaked deploy key now." }]),
            host.OwnerSession, ifMatch: "\"2\"")).Status);
        var changed = await Rows(host.OwnerSession, slug);
        Assert.Equal(2, changed.Count);
        Assert.Equal(["open", "superseded"], changed.Select(row => row["magazine"]!["status"]!.GetValue<string>()));
        Assert.Equal("changed", changed[0]["magazine"]!["reason"]!.GetValue<string>());
        Assert.Equal(3, changed[0]["magazine"]!["revision"]!.GetValue<int>());

        // Clearing removes the actionable status and keeps the history labelled.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", path, Put("Keys", "report", [ask with { NeedsOwner = false }]),
            host.OwnerSession, ifMatch: "\"3\"")).Status);
        var cleared = await Rows(host.OwnerSession, slug);
        Assert.Equal(["cleared", "superseded"], cleared.Select(row => row["magazine"]!["status"]!.GetValue<string>()));
        Assert.All(cleared, row => Assert.Equal("observation", row["kind"]!.GetValue<string>()));

        // The same ask returning after the clearing is one reopened event.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", path, Put("Keys", "report", [ask]),
            host.OwnerSession, ifMatch: "\"4\"")).Status);
        var reopened = await Rows(host.OwnerSession, slug);
        Assert.Equal(3, reopened.Count);
        Assert.Equal("reopened", reopened[0]["magazine"]!["reason"]!.GetValue<string>());
        Assert.Equal(5, reopened[0]["magazine"]!["revision"]!.GetValue<int>());
        Assert.Equal("open", reopened[0]["magazine"]!["status"]!.GetValue<string>());

        // Archiving ends the actionable status without deleting the evidence.
        Assert.Equal(HttpStatusCode.OK, (await host.Send("POST", path + "/archive", new { archived = true }, host.OwnerSession)).Status);
        var archived = await Rows(host.OwnerSession, slug);
        Assert.Equal(3, archived.Count);
        Assert.Equal("archived", archived[0]["magazine"]!["status"]!.GetValue<string>());
        Assert.Equal("observation", archived[0]["kind"]!.GetValue<string>());
        Assert.Contains("archived", archived[0]["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_head_written_before_owner_attention_is_rebuilt_from_its_revisions_once()
    {
        const string slug = "owner-legacy";
        var scope = new MagazineScope(MagazineScopeKind.Project, host.AlphaId);
        var store = Store();
        store.Upsert(scope, slug, Request("Legacy", [Ask("legacy-ask", "Confirm the retention policy.", 90)]), "operator", null);
        store.Upsert(scope, slug, Request("Legacy", [Routine("legacy-ask", 90)]), "operator", 1);
        var headPath = Path.Combine(store.Root, scope.FolderName, slug, MagazineStore.HeadFileName);
        var head = JsonNode.Parse(File.ReadAllText(headPath))!.AsObject();
        Assert.True(head.Remove("ownerAttention"));
        File.WriteAllText(headPath, head.ToJsonString());

        var article = Assert.Single(store.OwnerAttention(scope), entry => entry.Slug == slug);
        var evt = Assert.Single(article.State.Events);
        Assert.Equal(1, evt.Revision);
        Assert.Equal(MagazineOwnerAttention.Cleared, evt.Closure);
        Assert.Equal(2, article.State.ThroughRevision);
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(headPath))!["ownerAttention"]);

        // The next revision continues from the rebuilt state: reopening, not a first ask.
        store.Upsert(scope, slug, Request("Legacy", [Ask("legacy-ask", "Confirm the retention policy.", 90)]), "operator", 2);
        Assert.Equal(MagazineOwnerAttention.Reopened,
            Assert.Single(store.OwnerAttention(scope), entry => entry.Slug == slug).State.Events[^1].Reason);
    }

    [Fact]
    public async Task The_feed_checks_scope_and_audience_before_titles_or_counts()
    {
        var targets = new (string Scope, string Slug)[]
        {
            ("installation", "audience-installation"),
            ("workspace:" + host.AlphaWorkspaceId, "audience-alpha-workspace"),
            ("workspace:" + host.BetaWorkspaceId, "audience-beta-workspace"),
            (host.AlphaScope, "audience-alpha"),
            (host.BetaScope, "audience-beta"),
        };
        foreach (var (scope, slug) in targets)
            Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", $"/api/magazine/{scope}/{slug}",
                Put("Secret title " + slug, "report", [Ask("act", "Decide the " + slug + " question.", 90)]),
                host.OwnerSession)).Status);

        var owner = (await Rows(host.OwnerSession, "audience-")).Select(row => row["magazine"]!["slug"]!.GetValue<string>());
        Assert.Equal(targets.Select(target => target.Slug).Order(), owner.Order());

        var viewerReply = await host.Send("GET", FeedPath, null, host.AlphaViewerSession);
        Assert.Equal(HttpStatusCode.OK, viewerReply.Status);
        var viewer = Parse(viewerReply.Body, "audience-").Select(row => row["magazine"]!["slug"]!.GetValue<string>());
        Assert.Equal(["audience-alpha", "audience-alpha-workspace"], viewer.Order());
        foreach (var hidden in new[] { "audience-installation", "audience-beta-workspace", "audience-beta" })
            Assert.DoesNotContain(hidden, viewerReply.Body, StringComparison.Ordinal);

        // The normal chronological entries still answer beside the new array.
        using var json = JsonDocument.Parse(viewerReply.Body);
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("entries").ValueKind);
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("ownerEntries").ValueKind);
    }

    [Fact]
    public void The_row_limit_applies_after_the_scope_check()
    {
        var store = new MagazineStore(Path.Combine(Path.GetTempPath(), "owner-feed-" + Guid.NewGuid().ToString("N")), host.Clock);
        try
        {
            var allowed = new MagazineScope(MagazineScopeKind.Project, host.AlphaId);
            var denied = new MagazineScope(MagazineScopeKind.Project, host.BetaId);
            foreach (var index in Enumerable.Range(1, 3))
            {
                store.Upsert(allowed, $"allowed-{index}", Request("Allowed", [Ask("a", "Act on allowed " + index, 90)]), "operator", null);
                host.Clock.Advance(TimeSpan.FromSeconds(1));
            }
            foreach (var index in Enumerable.Range(1, 3))
            {
                store.Upsert(denied, $"denied-{index}", Request("Denied", [Ask("a", "Act on denied " + index, 90)]), "operator", null);
                host.Clock.Advance(TimeSpan.FromSeconds(1));
            }

            var rows = MagazineOwnerAttentionFeed.Read(store, host.Services.GetRequiredService<ProjectRegistry>(),
                scope => scope == denied
                    ? new MagazineAccess.Resolution(null, Results.StatusCode(StatusCodes.Status403Forbidden))
                    : new MagazineAccess.Resolution(scope, null), limit: 2);
            Assert.Equal(["allowed-3", "allowed-2"], rows.Select(row => row.Magazine.Slug));
        }
        finally
        {
            if (Directory.Exists(store.Root)) Directory.Delete(store.Root, recursive: true);
        }
    }

    private static MagazineAccess.Resolution Allow(MagazineScope scope) => new(scope, null);

    private MagazineStore Store() => host.Services.GetRequiredService<MagazineStore>();

    private async Task<List<JsonNode>> Rows(MagazineEndpointTests.Session session, string slugPrefix)
    {
        var reply = await host.Send("GET", FeedPath, null, session);
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Body);
        return Parse(reply.Body, slugPrefix);
    }

    private static List<JsonNode> Parse(string body, string slugPrefix)
        => JsonNode.Parse(body)!["magazineEntries"]!.AsArray()
            .Select(row => row!)
            .Where(row => row["magazine"]!["slug"]!.GetValue<string>().StartsWith(slugPrefix, StringComparison.Ordinal))
            .ToList();

    private static MagazineEditorialItem Ask(string id, string proposal, int importance)
        => new(id, "Owner decision", importance, "The report scored it.", ["Synthetic evidence."], proposal, true);

    private static MagazineEditorialItem Routine(string id, int importance)
        => new(id, "Routine finding", importance, "The report scored it.", ["Synthetic evidence."], "Nothing to decide.", false);

    private static MagazineUpsertRequest Request(string title, IReadOnlyList<MagazineEditorialItem> items)
        => new(title, "Synthetic report.", "## Findings\n", "report", "Editor", [new("card", "AGT-0001")], Items: items);

    private static object Put(string title, string kind, IReadOnlyList<MagazineEditorialItem> items) => new
    {
        title, summary = "Synthetic report.", body = "## Findings\n", kind, teamMember = "Editor",
        sources = new[] { new { kind = "card", @ref = "AGT-0001" } }, items,
    };
}
