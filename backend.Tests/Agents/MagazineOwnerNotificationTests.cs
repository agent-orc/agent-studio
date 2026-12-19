using System.Net;
using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class MagazineOwnerNotificationTests
{
    private const string SyncPath = "/api/magazine/owner-notifications";
    private const string FeedPath = "/api/runner/orchestrator-feed";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Offline_publication_delivers_one_revision_notice_to_the_owner_and_preserves_the_feed()
    {
        using var host = new MagazineEndpointTests.Host();
        var scope = host.AlphaScope;
        var path = $"/api/magazine/{scope}/owner-brief";
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await Publish(host, path, "Owner brief");
        await Publish(host, path, "Cosmetic correction", revision: 1);
        await Publish(host, $"/api/magazine/{scope}/quiet-brief", "Quiet but important", needsOwner: false);

        var anonymous = await host.Send("POST", SyncPath, new { clientId = first });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.Status);
        var viewer = await Sync(host, first, session: host.AlphaViewerSession);
        Assert.Equal(HttpStatusCode.Forbidden, viewer.Status);
        Assert.DoesNotContain("Owner brief", viewer.Body);
        Assert.DoesNotContain(scope, viewer.Body);
        var token = await host.Send("POST", SyncPath, new { clientId = first }, bearer: host.OperatorToken);
        Assert.Equal(HttpStatusCode.Forbidden, token.Status);

        var access = host.Services.GetRequiredService<AccessSecurityStore>();
        var member = access.CreateUser(new CreateUserRequest("beta.member", "Beta member", StudioRoles.Operator, [host.BetaId], null));
        var memberLogin = access.Login(member.User.Username, member.TemporaryPassword, "beta-device");
        access.ChangePassword(access.AuthenticateSession(memberLogin.SessionToken)!,
            new ChangePasswordRequest(member.TemporaryPassword, "another long passphrase!"));
        var outside = await Sync(host, first, session: new(memberLogin.SessionToken, memberLogin.CsrfToken));
        Assert.Equal(HttpStatusCode.Forbidden, outside.Status);
        Assert.DoesNotContain("owner-brief", outside.Body);

        var signIn = access.Login("magazine.owner", "correct horse battery staple!", "new-device");
        var owner = new MagazineEndpointTests.Session(signIn.SessionToken, signIn.CsrfToken);
        var reply = await Sync(host, first, session: owner);
        Assert.Contains("no-store", reply.CacheControl);
        var notice = Assert.Single(Notices(reply));
        Assert.Equal(new($"{scope}/owner-brief@1", scope, "owner-brief", 1, "Owner brief"), notice);

        var feed = await host.Send("GET", FeedPath, null, owner);
        Assert.Equal(HttpStatusCode.OK, feed.Status);
        using var rows = JsonDocument.Parse(feed.Body);
        var row = Assert.Single(rows.RootElement.GetProperty("magazineEntries").EnumerateArray()).GetProperty("magazine");
        Assert.Equal(notice.EventId, row.GetProperty("eventId").GetString());
        Assert.Equal(2, row.GetProperty("ownerItems").GetInt32());

        var article = await host.Send("GET", $"/api/magazine/{notice.Scope}/{notice.Slug}?revision={notice.Revision}", null, owner);
        Assert.Equal(HttpStatusCode.OK, article.Status);
        using var opened = JsonDocument.Parse(article.Body);
        Assert.Equal(1, opened.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(2, opened.RootElement.GetProperty("currentRevision").GetInt32());

        Assert.Single(Notices(await Sync(host, first, displayed: [notice.EventId], session: owner)));
        Assert.Empty(Notices(await Sync(host, second)));
        Assert.Empty(Notices(await Sync(host, first, dismissed: [notice.EventId], session: owner)));
        Assert.Empty(Notices(await Sync(host, first, dismissed: [notice.EventId], session: owner)));
        await Publish(host, path, "Another correction", revision: 2);
        Assert.Empty(Notices(await Sync(host, Guid.NewGuid())));

        var list = await host.Send("GET", $"/api/magazine?scope={scope}&includeReadState=true", null, owner);
        using var readState = JsonDocument.Parse(list.Body);
        Assert.Empty(readState.RootElement.GetProperty("readState").EnumerateObject());
        var magazine = host.Services.GetRequiredService<MagazineStore>();
        Assert.True(MagazineScope.TryParse(scope, out var canonical));
        Assert.Equal(2, Assert.Single(magazine.OwnerAttention(canonical)).State.OpenAsks.Count);

        await Publish(host, path, "Changed request", revision: 3, proposal: "Switch to a different supplier.");
        var changed = Assert.Single(Notices(await Sync(host, second)));
        Assert.Equal(4, changed.Revision);
        Assert.NotEqual(notice.EventId, changed.EventId);
        await Publish(host, path, "Cleared requests", revision: 4, needsOwner: false);
        Assert.Empty(Notices(await Sync(host, second)));
        Assert.Empty(Notices(await Sync(host, Guid.NewGuid())));

        await Publish(host, path, "Reopened requests", revision: 5);
        var reopened = Assert.Single(Notices(await Sync(host, second)));
        Assert.Equal(6, reopened.Revision);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("POST", path + "/archive", new { archived = true }, owner)).Status);
        Assert.Empty(Notices(await Sync(host, second)));
        Assert.Empty(Notices(await Sync(host, Guid.NewGuid())));
    }

    [Fact]
    public async Task Concurrent_browser_claims_are_bounded_and_an_unacknowledged_claim_can_be_recovered()
    {
        using var host = new MagazineEndpointTests.Host();
        for (var index = 0; index <= MagazineOwnerNotifications.BatchSize; index++)
            await Publish(host, $"/api/magazine/{host.AlphaScope}/brief-{index}", $"Brief {index}");

        var clients = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var responses = await Task.WhenAll(clients.Select(client => Sync(host, client)));
        var batches = responses.Select(Notices).ToArray();
        Assert.Equal([1, MagazineOwnerNotifications.BatchSize], batches.Select(batch => batch.Length).Order());
        Assert.Equal(MagazineOwnerNotifications.BatchSize + 1, batches.SelectMany(batch => batch).Select(notice => notice.EventId).Distinct().Count());

        var lostResponse = Array.FindIndex(batches, batch => batch.Length == 1);
        var delivered = 1 - lostResponse;
        var displayed = batches[delivered].Select(notice => notice.EventId).ToArray();
        Assert.Equal(batches[delivered], Notices(await Sync(host, clients[delivered], displayed: displayed)));
        Assert.Equal(batches[delivered], Notices(await Sync(host, clients[delivered], displayed: displayed)));
        host.Clock.Advance(MagazineOwnerNotifications.ClaimDuration);
        var next = Guid.NewGuid();
        Assert.Equal(batches[lostResponse], Notices(await Sync(host, clients[lostResponse])));
        Assert.Empty(Notices(await Sync(host, next)));
        host.Clock.Advance(MagazineOwnerNotifications.ClaimDuration);
        Assert.Equal(batches[lostResponse], Notices(await Sync(host, next)));
        Assert.Empty(Notices(await Sync(host, clients[lostResponse], dismissed: [batches[lostResponse][0].EventId])));
        Assert.Equal(batches[lostResponse], Notices(await Sync(host, next)));
    }

    [Fact]
    public async Task Failed_claim_and_dismissal_writes_retry_without_publishing_a_revision()
    {
        var writer = new FailNotificationWrite();
        using var host = new MagazineEndpointTests.Host(services => services.AddSingleton<IAtomicJsonFileWriter>(writer));
        var path = $"/api/magazine/{host.AlphaScope}/retry-brief";
        var client = Guid.NewGuid();
        await Publish(host, path, "Retry brief");
        writer.FailNext = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Sync(host, client)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("GET", path + "?revision=1", null, host.OwnerSession)).Status);
        var feed = await host.Send("GET", FeedPath, null, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, feed.Status);
        Assert.Contains("Retry brief", feed.Body);

        var notice = Assert.Single(Notices(await Sync(host, client)));
        Assert.Equal(1, notice.Revision);
        Assert.Single(Notices(await Sync(host, client, displayed: [notice.EventId])));
        writer.FailNext = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Sync(host, client, dismissed: [notice.EventId])).Status);
        Assert.Single(Notices(await Sync(host, client)));
        Assert.Empty(Notices(await Sync(host, client, dismissed: [notice.EventId])));
        Assert.Empty(Notices(await Sync(host, Guid.NewGuid())));
    }

    private static async Task Publish(MagazineEndpointTests.Host host, string path, string title,
        int? revision = null, bool needsOwner = true, string proposal = "Approve the budget.")
    {
        MagazineEditorialItem[] items =
        [
            new("budget", "Budget", 100, "Editorial score.", ["Synthetic evidence."], proposal, needsOwner),
            new("schedule", "Schedule", 88, "Editorial score.", ["Synthetic evidence."], "Approve the schedule.", needsOwner),
        ];
        var reply = await host.Send("PUT", path, new { title, summary = "Owner briefing.", body = "## Evidence", kind = "report", items },
            host.OwnerSession, ifMatch: revision?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(reply.Status == (revision is null ? HttpStatusCode.Created : HttpStatusCode.OK), reply.Body);
    }

    private static Task<MagazineEndpointTests.Reply> Sync(MagazineEndpointTests.Host host, Guid clientId,
        string[]? displayed = null, string[]? dismissed = null, MagazineEndpointTests.Session? session = null)
        => host.Send("POST", SyncPath, new { clientId, displayed, dismissed }, session ?? host.OwnerSession);

    private static MagazineOwnerNotifications.Notice[] Notices(MagazineEndpointTests.Reply reply)
    {
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Body);
        using var document = JsonDocument.Parse(reply.Body);
        return document.RootElement.GetProperty("notices").Deserialize<MagazineOwnerNotifications.Notice[]>(Wire)!;
    }

    private sealed class FailNotificationWrite : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public bool FailNext { get; set; }

        public void Write(string path, string content)
        {
            if (FailNext && Path.GetFileName(Path.GetDirectoryName(path)) == ".owner-notifications")
            {
                FailNext = false;
                throw new IOException("Injected notification receipt write failure.");
            }
            _inner.Write(path, content);
        }
    }
}
