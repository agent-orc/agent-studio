using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests
{
    private const string Reviews = "/api/operator/sub-apps/reviews";
    private const string AnswerReview = "/api/operator/attention/sub-app-review";
    private const string Morning = "sub-app-review|morning-round|2027-01-24";
    private static readonly DateTimeOffset ReviewDay = new(2027, 1, 24, 0, 0, 0, TimeSpan.Zero);

    private WebApplicationFactory<Program> ReviewFactory()
    {
        var factory = Build(networked: true, configure: config => config.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["InstanceDeploy:SourceProject"] = Project,
                ["Security:Session:IdleMinutes"] = "60000",
                ["Security:Session:AbsoluteMinutes"] = "60000",
            }));
        Assert.IsType<FakeTimeProvider>(factory.Services.GetRequiredService<TimeProvider>()).SetUtcNow(ReviewDay.AddDays(-1));
        return factory;
    }

    private static HttpClient ReviewClient(WebApplicationFactory<Program> factory, bool restart = false)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = restart
            ? security.Login("owner.account", "owner password phrase!", "restart")
            : security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        return SessionClient(factory, owner.SessionToken, owner.CsrfToken);
    }

    private static async Task<JsonNode[]> ReviewsOnPhone(HttpClient http)
        => (await Body(await http.GetAsync(BriefRoute)))["items"]!.AsArray().OfType<JsonNode>()
            .Where(item => Value(item, "subjectKind") == "sub-app").ToArray();

    [Fact]
    public async Task Only_the_owner_sees_one_due_question_per_experiment_until_answered()
    {
        using var factory = ReviewFactory();
        using var http = ReviewClient(factory);
        var clock = Assert.IsType<FakeTimeProvider>(factory.Services.GetRequiredService<TimeProvider>());

        Assert.Empty(await ReviewsOnPhone(http));
        Assert.Equal(HttpStatusCode.Conflict,
            (await http.PostAsJsonAsync(AnswerReview, new { occurrenceId = Morning, choice = "extend" })).StatusCode);
        clock.SetUtcNow(ReviewDay);
        var item = Assert.Single(await ReviewsOnPhone(http));
        Assert.Equal(Morning, Value(item, "occurrenceId"));
        Assert.Equal("questions", Value(item, "group"));
        var detail = await Body(await http.PostAsJsonAsync(Route,
            new DecisionDeskQuery(Morning, "sub-app", "morning-round", null, View: "brief")));
        Assert.Equal(["adopt", "extend", "remove"], detail["options"]!.AsArray().Select(option => Value(option!, "id")));
        Assert.All(detail["options"]!.AsArray(), option => Assert.NotEmpty(Value(option!, "consequences")));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.PostAsJsonAsync(AnswerReview, new { occurrenceId = Morning, choice = "discard" })).StatusCode);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(2, (await ReviewsOnPhone(http)).Length);
        Assert.Single(await ReviewsOnPhone(http), row => Value(row, "occurrenceId") == Morning);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invite = security.InviteUser(new InviteUserRequest("limited.viewer", "Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), security.ListUsers().Single().Id);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));
        using var limited = SessionClient(factory, viewer.SessionToken, viewer.CsrfToken);
        Assert.Empty(await ReviewsOnPhone(limited));
        var hidden = await limited.PostAsJsonAsync(Route, new DecisionDeskQuery(Morning, "sub-app", "morning-round", null));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        var refused = await limited.PostAsJsonAsync(AnswerReview, new { occurrenceId = Morning, choice = "extend" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(2, (await ReviewsOnPhone(http)).Length);
    }

    [Fact]
    public async Task Extension_survives_restart_and_returns_once_four_weeks_later()
    {
        using (var factory = ReviewFactory())
        using (var http = ReviewClient(factory))
        {
            Assert.IsType<FakeTimeProvider>(factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromDays(1));
            var answer = new { occurrenceId = Morning, choice = "extend" };
            Assert.Equal("2027-02-21", Value(await Body(await http.PostAsJsonAsync(AnswerReview, answer)), "reviewOn"));
            Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(AnswerReview, answer)).StatusCode);
            Assert.Empty(await ReviewsOnPhone(http));
        }
        using var restarted = ReviewFactory();
        using var next = ReviewClient(restarted, restart: true);
        Assert.Equal("2027-02-21", Value(await Body(await next.GetAsync(Reviews)), "morning-round"));
        var clock = Assert.IsType<FakeTimeProvider>(restarted.Services.GetRequiredService<TimeProvider>());
        clock.Advance(TimeSpan.FromDays(28));
        Assert.DoesNotContain(await ReviewsOnPhone(next), row => Value(row, "subjectKey") == "morning-round");
        clock.Advance(TimeSpan.FromDays(1));
        var again = Assert.Single(await ReviewsOnPhone(next), row => Value(row, "subjectKey") == "morning-round");
        Assert.Equal("sub-app-review|morning-round|2027-02-21", Value(again, "occurrenceId"));
        Assert.Empty(restarted.Services.GetRequiredService<TaskScannerService>().ScanAllJobs());
    }

    [Theory]
    [InlineData("adopt", "adopted")]
    [InlineData("remove", "Delete the page")]
    public async Task Final_choice_publishes_one_backlog_card_across_retries_and_restart(string choice, string work)
    {
        var request = new { occurrenceId = Morning, choice, comment = "Check on the phone." };
        using (var factory = ReviewFactory())
        using (var http = ReviewClient(factory))
        {
            Assert.IsType<FakeTimeProvider>(factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromDays(1));
            var replies = await Task.WhenAll(http.PostAsJsonAsync(AnswerReview, request), http.PostAsJsonAsync(AnswerReview, request));
            Assert.Contains(replies, response => response.IsSuccessStatusCode);
            Assert.All(replies, response => Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict));
            Assert.Empty(await ReviewsOnPhone(http));
        }
        using var restarted = ReviewFactory();
        using var again = ReviewClient(restarted, restart: true);
        Assert.Empty(await ReviewsOnPhone(again));
        Assert.Equal(HttpStatusCode.Conflict, (await again.PostAsJsonAsync(AnswerReview, request)).StatusCode);
        var card = Assert.Single(restarted.Services.GetRequiredService<TaskScannerService>().ScanAllJobs());
        Assert.Equal(TaskStates.Backlog, card.State);
        var prompt = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
        Assert.Contains(work, prompt);
        Assert.Contains("Check on the phone.", prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_after_publication_before_confirmation_finds_the_existing_card(bool collision)
    {
        const string preferredId = "sub-app-morning-round-2027-01-24";
        string? published = null;
        using (var factory = ReviewFactory())
        using (var http = ReviewClient(factory))
        {
            var store = factory.Services.GetRequiredService<StudioDecisionStore>();
            var app = new SubAppRegistration("morning-round", "Morning round", "Chief of staff", "experiment",
                new(2026, 12, 27), new(2027, 1, 24));
            var project = ProjectId(factory);
            if (collision)
            {
                var mutations = factory.Services.GetRequiredService<TaskMutationService>();
                Assert.Equal(preferredId, mutations.CreateJob(new()
                {
                    Id = preferredId, Project = project, Title = "Unrelated work", PromptMarkdown = "Keep this card.",
                }));
            }
            var proposed = new SubAppAnswer(app.Id, app.ReviewOn!.Value, "adopt", "First browser", "owner",
                ReviewDay, null, project);
            var reviews = factory.Services.GetRequiredService<SubAppReviews>();
            Assert.Throws<IOException>(() => store.AnswerReview(proposed, saved =>
            {
                published = reviews.CreateCard(factory.Services.GetRequiredService<ProjectRegistry>().FindById(project)!, app, saved);
                Assert.NotNull(published);
                if (collision) Assert.NotEqual(preferredId, published);
                else Assert.Equal(preferredId, published);
                throw new IOException("Confirmation interrupted.");
            }));
            Assert.True(store.LastReview(app.Id)!.Pending);
        }

        using var restarted = ReviewFactory();
        using var again = ReviewClient(restarted, restart: true);
        Assert.IsType<FakeTimeProvider>(restarted.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromDays(1));
        var retry = await again.PostAsJsonAsync(AnswerReview, new { occurrenceId = Morning, choice = "adopt" });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Empty(await ReviewsOnPhone(again));
        var cards = restarted.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        if (collision) Assert.Contains(cards, card => card.Id == preferredId && card.Title == "Unrelated work");
        var card = Assert.Single(cards, card => card.CreationSource == "sub-app-review:morning-round:2027-01-24:adopt");
        Assert.Equal(published, card.Id);
        Assert.Equal(card.Id, restarted.Services.GetRequiredService<StudioDecisionStore>().LastReview("morning-round")!.Card);
    }

    [Fact]
    public void Adopted_pages_have_no_review_even_with_an_old_extension()
    {
        var adopted = new SubAppRegistration("example", "Example", "Operations", "adopted", new(2026, 12, 27), null);
        Assert.Null(SubAppReview.Current(adopted, null));
        Assert.Null(SubAppReview.Current(adopted, new("example", new(2027, 1, 24), "extend", null,
            "owner", ReviewDay, new(2027, 2, 21), null)));
    }
}
