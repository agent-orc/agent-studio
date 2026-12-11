using System.Net;
using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AcceptedResearchArticleTests(MagazineEndpointTests.Host host)
    : IClassFixture<MagazineEndpointTests.Host>
{
    private const string TeamMember = "security-officer";
    private const string Body = "# Findings\n\nThe reviewed report.";
    private static readonly MagazineReportingWindow Window = new(new(2026, 11, 21), new(2026, 11, 27));
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly MagazineEditorialItem Item = new("finding", "Check the queue", 96,
        "Measured in the report", ["Run 42"], "Check the latest cycle", false);
    private static readonly MagazineSource Batch = new("batch", "batch-42");

    [Theory]
    [InlineData("POST", "human-review/accept")]
    [InlineData("POST", "move")]
    [InlineData("PUT", "state")]
    public async Task Confirmed_acceptance_publishes_the_reviewed_bundle_once(string method, string action)
    {
        var slug = "accepted-" + action.Replace('/', '-');
        var card = await Create(host, Destination(host, slug));
        card = await EnterReview(host, card);
        Assert.Null(Article(host, slug));
        var results = await Task.WhenAll(
            Decide(host, card, method, action),
            Decide(host, card, method, action));
        Assert.Contains(results, result => result.Status == HttpStatusCode.OK);
        Assert.All(results, response =>
            Assert.True(response.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, response.Body));

        var article = Assert.IsType<MagazineArticle>(Article(host, slug));
        Assert.Equal(1, article.Revision);
        Assert.Equal(Body, article.Body);
        Assert.Equal("report", article.Kind);
        Assert.Equal(TeamMember, article.Author.TeamMemberId);
        Assert.Equal(TeamMember, article.Author.RoleId);
        Assert.Equal(AcceptedResearchArticlePublisher.Principal, article.Author.Principal);
        Assert.Equal(96, Assert.Single(article.Items).Importance);
        Assert.Equal([Batch, new MagazineSource("card", card.Key!)], article.Sources);

        var receipt = await Receipt(host, card);
        Assert.Equal(article.Publication, receipt);
        Assert.Equal(Window, receipt.ReportingWindow);
        Assert.Equal(card.Key, receipt.TaskKey);
        Assert.StartsWith("review-", receipt.AcceptedResultVersion, StringComparison.Ordinal);
        Assert.Equal(slug, receipt.Slug);
        Assert.Equal(host.AlphaScope, receipt.Scope);
        Assert.Single(host.Services.GetRequiredService<ControlPlaneAuditLog>().Read(1, 5000),
            record => record.Operation == "magazine.article.upsert" && record.ParameterDigest == receipt.DeliveryId);
    }

    [Fact]
    public async Task Arrival_run_completion_archive_and_undeclared_acceptance_leave_the_magazine_empty()
    {
        var reportOnly = await EnterReview(host, await Create(host, null));
        await Accept(host, reportOnly);

        var archive = await EnterReview(host, await Create(host, Destination(host, "archive-only")));
        await Move(host, archive, TaskStates.Archive);
        Assert.Null(Article(host, "archive-only"));

        var completion = await Create(host, Destination(host, "run-completion"));
        CompletionContentFixture.RecordPassedReview(completion.FolderPath);
        await Move(host, completion, TaskStates.Completed);
        Assert.Null(Article(host, "run-completion"));

        var sendBack = await EnterReview(host, await Create(host, Destination(host, "send-back")));
        await Move(host, sendBack, TaskStates.Ready);
        Assert.Null(Article(host, "send-back"));

        var rejected = await EnterReview(host, await Create(host, Destination(host, "rejected-move")));
        File.Delete(Path.Combine(rejected.FolderPath, "aspect-requirement-fit.json"));
        var refusal = await Decide(host, rejected);
        Assert.Equal(HttpStatusCode.Conflict, refusal.Status);
        Assert.Contains("completion-content-gap", refusal.Body, StringComparison.Ordinal);
        Assert.Null(Article(host, "rejected-move"));
        Assert.Null(Article(host, reportOnly.Key!.ToLowerInvariant()));
    }

    [Theory]
    [InlineData("missing", "items.json")]
    [InlineData("malformed", "items.json")]
    [InlineData("unsafe", "article.md")]
    [InlineData("team-member", "byline")]
    [InlineData("changed", "changed after entering Human Review")]
    public async Task Invalid_or_changed_bundles_leave_the_card_in_review(string fault, string expected)
    {
        var card = await Create(host, Destination(host, "invalid-" + fault));
        var results = Path.Combine(card.FolderPath, "results");
        if (fault == "missing")
            File.Delete(Path.Combine(results, "items.json"));
        if (fault == "malformed")
            File.WriteAllText(Path.Combine(results, "items.json"), """[{"importance":"99"}]""");
        if (fault == "unsafe")
        {
            File.Move(Path.Combine(results, "article.md"), Path.Combine(card.FolderPath, "outside.md"));
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(Path.Combine(results, "article.md"));
            else
                File.CreateSymbolicLink(Path.Combine(results, "article.md"), Path.Combine(card.FolderPath, "outside.md"));
        }
        if (fault == "team-member")
            WriteArticle(results, "line-guardian", Body);
        card = await EnterReview(host, card);
        if (fault == "changed")
            File.AppendAllText(Path.Combine(card.FolderPath, "results", "article.md"), "\nAn unreviewed change.");

        var reply = await Decide(host, card);
        Assert.Equal(HttpStatusCode.Conflict, reply.Status);
        Assert.Contains(card.Key!, reply.Body, StringComparison.Ordinal);
        Assert.Contains(expected, reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TaskStates.HumanReview, Find(host, card.Id).State);
        Assert.Null(Article(host, "invalid-" + fault));
    }

    [Fact]
    public async Task Losing_the_declarers_scope_authority_refuses_publication()
    {
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = Assert.Single(security.ListUsers(), user => user.Role == StudioRoles.Owner);
        var (token, secret) = security.CreateApiToken(new CreateApiTokenRequest(
            "temporary publisher", StudioRoles.Operator, [host.AlphaId], host.Clock.GetUtcNow().AddDays(1).UtcDateTime), owner.Id);
        var card = await EnterReview(host, await Create(host, Destination(host, "revoked"), secret));
        security.RevokeApiToken(token.Id, owner.Id);

        var reply = await Decide(host, card);
        Assert.Equal(HttpStatusCode.Conflict, reply.Status);
        Assert.Contains("publication authority", reply.Body, StringComparison.Ordinal);
        Assert.Equal(TaskStates.HumanReview, Find(host, card.Id).State);
        Assert.Null(Article(host, "revoked"));
    }

    [Fact]
    public async Task A_bound_slug_rejects_another_card_and_a_reviewed_correction_uses_the_expected_revision()
    {
        const string slug = "corrected-research";
        var original = await EnterReview(host, await Create(host, Destination(host, slug)));
        await Accept(host, original);
        var first = await Receipt(host, original);

        var other = await EnterReview(host, await Create(host, Destination(host, slug) with { ExpectedRevision = 1 }));
        await Accept(host, other);
        Assert.Contains("different research card", (await Receipt(host, other)).Error!, StringComparison.Ordinal);
        Assert.Equal(1, Article(host, slug)!.Revision);

        await Move(host, original, TaskStates.Ready);
        var reopened = Find(host, original.Id);
        var attach = new AttachMagazineDeliverableRequest(Destination(host, slug) with { ExpectedRevision = 1 });
        var updated = await host.Send("PUT", $"/api/tasks/{original.Id}/magazine-deliverable", attach, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, updated.Status);
        WriteArticle(Path.Combine(reopened.FolderPath, "results"), TeamMember, "# Correction");
        reopened = await EnterReview(host, reopened);
        await Accept(host, reopened);

        var second = await Receipt(host, reopened);
        Assert.Equal(2, second.Revision);
        Assert.NotEqual(first.AcceptedResultVersion, second.AcceptedResultVersion);
        Assert.Equal("# Correction", Article(host, slug)!.Body);
        Assert.Equal(Body, Store(host).Get(Scope(host), slug, 1)!.Body);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task Explicit_manual_match_reuses_the_revision_or_enriches_once(bool scored, int expected)
    {
        var slug = scored ? "match-complete" : "match-unscored";
        var card = await Create(host, Destination(host, slug) with { MatchRevision = 1 });
        var write = new MagazineUpsertRequest("Research finding", "A short report.", Body, "report", TeamMemberTitle(host),
            [Batch, new MagazineSource("card", card.Key!)], TeamMember, TeamMember, scored ? [Item] : []);
        Store(host).Upsert(Scope(host), slug, write, "operator", null);
        card = await EnterReview(host, card);
        await Accept(host, card);
        Assert.Equal(expected, (await Receipt(host, card)).Revision);
        Assert.Equal(expected, Article(host, slug)!.Revision);
        Assert.Equal(96, Assert.Single(Article(host, slug)!.Items).Importance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_outage_or_lost_receipt_recovers_the_same_delivery_after_restart(bool loseReceipt)
    {
        var fault = new FaultWriter();
        using var isolated = new MagazineEndpointTests.Host(services =>
            services.AddSingleton<IAtomicJsonFileWriter>(fault));
        var slug = loseReceipt ? "lost-receipt" : "store-outage";
        var card = await EnterReview(isolated, await Create(isolated, Destination(isolated, slug)));
        fault.Fail = loseReceipt
            ? (path, json) => path.Contains("/pending/", StringComparison.Ordinal) && json.Contains("\"final\":{", StringComparison.Ordinal)
            : (path, _) => Path.GetFileName(path) == MagazineStore.HeadFileName && Path.GetFileName(Path.GetDirectoryName(path)) == slug;
        await Accept(isolated, card);
        Assert.Equal(TaskStates.Completed, Find(isolated, card.Id).State);
        var pending = await Receipt(isolated, card);
        Assert.Equal("pending", pending.Status);
        fault.Fail = null;
        if (loseReceipt)
        {
            var article = Article(isolated, slug)!;
            Assert.Equal(1, article.Revision);
            Store(isolated).Upsert(Scope(isolated), slug,
                new(article.Title, article.Summary, "A later manual revision", article.Kind, article.Author.TeamMember,
                    article.Sources, article.Author.TeamMemberId, article.Author.RoleId, article.Items), "operator", 1);
        }
        else
        {
            Assert.Null(Article(isolated, slug));
            Assert.Contains("will be retried", pending.Error!, StringComparison.Ordinal);
        }

        isolated.Clock.Advance(TimeSpan.FromMinutes(1));
        var restarted = ActivatorUtilities.CreateInstance<AcceptedResearchArticlePublisher>(isolated.Services,
            new MagazineStore(Store(isolated).Root, isolated.Clock, fault));
        restarted.Reconcile(CancellationToken.None);
        restarted.Reconcile(CancellationToken.None);
        var recovered = await Receipt(isolated, card);
        Assert.Equal("published", recovered.Status);
        Assert.Equal(1, recovered.Revision);
        Assert.Equal(pending.DeliveryId, recovered.DeliveryId);
        Assert.Equal(loseReceipt ? 2 : 1, Article(isolated, slug)!.Revision);
    }

    internal static MagazineDeliverableRequest Destination(MagazineEndpointTests.Host fixture, string slug)
        => new(fixture.AlphaScope, slug, TeamMember, TeamMember, Window);

    private static MagazineScope Scope(MagazineEndpointTests.Host fixture)
        => new(MagazineScopeKind.Project, fixture.AlphaId);

    private static MagazineStore Store(MagazineEndpointTests.Host fixture)
        => fixture.Services.GetRequiredService<MagazineStore>();

    private static MagazineArticle? Article(MagazineEndpointTests.Host fixture, string slug)
        => Store(fixture).Get(Scope(fixture), slug);

    private static string TeamMemberTitle(MagazineEndpointTests.Host fixture)
        => fixture.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberCatalogue>().Find(TeamMember)!.Descriptor.Title;

    private static TaskInfo Find(MagazineEndpointTests.Host fixture, string id)
        => fixture.Services.GetRequiredService<TaskScannerService>().FindJob(id)!;

    internal static async Task<TaskInfo> Create(MagazineEndpointTests.Host fixture,
        MagazineDeliverableRequest? declaration, string? bearer = null, IReadOnlyList<MagazineEditorialItem>? items = null)
    {
        var reply = await fixture.Send("POST", "/api/tasks", new
        {
            title = declaration?.Slug ?? "Undeclared research",
            mode = "research",
            project = fixture.AlphaId,
            promptMarkdown = "Research the week.",
            magazineDeliverable = declaration,
            cliType = "codex",
            model = "gpt-6-sol",
            thinkingLevel = "medium",
        }, bearer is null ? fixture.OwnerSession : null, bearer);
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Body);
        using var root = JsonDocument.Parse(reply.Body);
        var card = Find(fixture, root.RootElement.GetProperty("id").GetString()!);
        var results = Path.Combine(card.FolderPath, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(Path.Combine(results, "report.html"), "<html><body>Research findings</body></html>");
        WriteArticle(results, TeamMember, Body);
        File.WriteAllText(Path.Combine(results, "items.json"), JsonSerializer.Serialize(items ?? [Item], Json));
        return card;
    }

    private static void WriteArticle(string results, string teamMember, string body)
    {
        File.WriteAllText(Path.Combine(results, "article.md"), body);
        File.WriteAllText(Path.Combine(results, "article.json"), JsonSerializer.Serialize(new
        {
            title = "Research finding",
            summary = "A short report.",
            kind = "report",
            teamMember,
            sources = new[] { Batch },
        }, Json));
    }

    internal static async Task<TaskInfo> EnterReview(MagazineEndpointTests.Host fixture, TaskInfo card)
    {
        CompletionContentFixture.RecordPassedReview(card.FolderPath);
        await Move(fixture, card, TaskStates.HumanReview);
        return Find(fixture, card.Id);
    }

    private static async Task Move(MagazineEndpointTests.Host fixture, TaskInfo card, string state)
    {
        var moved = await fixture.Services.GetRequiredService<TaskTransitionService>()
            .MoveAsync(card.Id, state, card.WatchPath);
        Assert.True(moved.Status == MoveJobStatus.Success, moved.Message);
    }

    private static async Task Accept(MagazineEndpointTests.Host fixture, TaskInfo card)
    {
        var reply = await Decide(fixture, card);
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Body);
    }

    internal static Task<MagazineEndpointTests.Reply> Decide(MagazineEndpointTests.Host fixture, TaskInfo card,
        string method = "POST", string action = "human-review/accept")
        => fixture.Send(method, $"/api/tasks/{card.Id}/{action}?project={fixture.AlphaId}",
            action == "human-review/accept" ? new { note = "Reviewed the article." }
                : (object)new { targetState = TaskStates.Completed }, fixture.OwnerSession);

    private static async Task<MagazinePublication> Receipt(MagazineEndpointTests.Host fixture, TaskInfo card)
    {
        var response = await fixture.Send("GET", $"/api/tasks/{card.Id}?project={fixture.AlphaId}", null, fixture.OwnerSession);
        Assert.True(response.Status == HttpStatusCode.OK, response.Body);
        using var root = JsonDocument.Parse(response.Body);
        return root.RootElement.GetProperty("info").GetProperty("magazineDeliverable").GetProperty("publication")
            .Deserialize<MagazinePublication>(Json)!;
    }

    private sealed class FaultWriter : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _writer = new();
        public Func<string, string, bool>? Fail { get; set; }

        public void Write(string path, string content)
        {
            if (Fail?.Invoke(path.Replace('\\', '/'), content) == true)
                throw new IOException("Simulated publication storage failure.");
            _writer.Write(path, content);
        }
    }
}
