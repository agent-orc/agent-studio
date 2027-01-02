using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Journal;
using AgentStudio.Milestones;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5599 on the real host: entries built from stored cards, deploy records, milestones, checks and decisions.</summary>
public sealed class JournalTests : IDisposable
{
    private const string Route = "/api/journal";
    private const string Password = "correct horse battery staple!";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "journal-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly CountingOneShot _model = new();

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_root + "-keys")) Directory.Delete(_root + "-keys", true);
    }

    [Fact]
    public async Task A_deploy_is_named_after_the_card_of_the_first_picture_and_lists_its_other_cards()
    {
        Projects("alpha");
        Card("alpha", "ALPHA-1", "Faster board", "The board loads in one second. It was three.");
        Pictures(Card("alpha", "ALPHA-2", "Clear buttons", "The **buttons** say what they do. Nothing else changed."));
        Deploys(Deploy("d1", 'a', Now.AddHours(-3), "alpha", ["ALPHA-1", "ALPHA-2", "OTHER-9"]) with { Version = "4.2", Responsible = "deploy-lead" });
        await using var host = Factory(["alpha"]);

        var entry = Assert.Single((await Read(host, "?kind=changed")).Entries);

        Assert.Equal(("deploy:d1", "changed", Now.AddHours(-3)), (entry.Id, entry.Kind, entry.At));
        Assert.Equal(("Clear buttons", "The buttons say what they do."), (entry.Title, entry.Sentence));
        Assert.Equal(("alpha", "deploy-lead"), (entry.Project, entry.Responsible));
        Assert.Equal([new("card", "ALPHA-2", "ALPHA-2"), new("deploy", "d1", "Version 4.2")], entry.Links);
        Assert.Equal([new("ALPHA-1", "Faster board"), new("OTHER-9", "OTHER-9")], entry.Cards);
        Assert.Equal(("ALPHA-2", "Board", "results/board/before-1440-light.png"),
            (entry.Picture!.CardKey, entry.Picture.Pair.View, entry.Picture.Pair.Before.Path));
    }

    [Fact]
    public async Task A_deploy_without_pictures_has_no_pair_and_one_without_cards_is_named_after_its_version()
    {
        Projects("alpha");
        Card("alpha", "ALPHA-1", "Faster board", null);
        Deploys(Deploy("with", 'a', Now.AddHours(-1), "alpha", ["ALPHA-1"]), Deploy("without", 'b', Now.AddHours(-2), "alpha", null));
        await using var host = Factory(["alpha"]);

        var entries = (await Read(host, "?kind=changed")).Entries;

        Assert.Equal(["Faster board", "Version bbbbbbbbb"], entries.Select(entry => entry.Title));
        Assert.All(entries, entry => Assert.Null(entry.Picture));
        // A source without a summary shows no sentence.
        Assert.All(entries, entry => Assert.Null(entry.Sentence));
        Assert.Equal([new("deploy", "without", "Version bbbbbbbbb")], entries[1].Links);
    }

    [Fact]
    public async Task Only_a_successful_deploy_that_reached_people_is_an_entry()
    {
        Projects("alpha", "studio");
        Environments("alpha");
        Deploys(Deploy("live", 'a', Now.AddHours(-1), "alpha", []) with { EnvironmentId = "production" },
            Deploy("staging", 'b', Now.AddHours(-2), "alpha", []) with { EnvironmentId = "stage" },
            Deploy("failed", 'c', Now.AddHours(-3), "alpha", []) with { Outcome = "failed" },
            Deploy("running", 'd', Now.AddHours(-4), "alpha", []) with { Outcome = null, EndedAtUtc = null },
            Deploy("own", 'e', Now.AddHours(-5), null, []),
            Deploy("hosts-own", 'f', Now.AddHours(-6), null, []));
        await using var host = Factory(["alpha", "studio"], source: "studio");

        Assert.Equal([("deploy:live", "alpha"), ("deploy:own", "studio")],
            (await Read(host)).Entries.Select(entry => (entry.Id, entry.Project!)));
    }

    [Fact]
    public async Task A_broken_environment_hides_only_the_deploys_of_its_own_project()
    {
        Projects("alpha", "beta");
        Environments("alpha");
        File.WriteAllText(Path.Combine(Repository("alpha"), "docs", "deployments", "environments", "stage.json"), "{");
        Deploys(Deploy("a", 'a', Now.AddHours(-1), "alpha", []) with { EnvironmentId = "production" },
            Deploy("b", 'b', Now.AddHours(-2), "beta", []) with { EnvironmentId = "production" });
        await using var host = Factory(["alpha", "beta"]);

        var page = await Read(host, "?kind=changed");

        Assert.Equal("deploy:b", Assert.Single(page.Entries).Id);
        Assert.Contains("deploys of alpha", page.Unread!);
    }

    [Fact]
    public async Task A_quick_change_that_went_live_is_an_entry_and_says_when_it_was_taken_back()
    {
        Projects("alpha");
        Pictures(Card("alpha", "ALPHA-1", "Wider search field", "The field fits long names.",
            new { quick = new { by = "human:sam", target = "beta" } }));
        Card("alpha", "ALPHA-2", "Red button", null);
        Card("alpha", "ALPHA-3", "Never live", null);
        await using var host = Factory(["alpha"]);
        var store = host.Services.GetRequiredService<DeployStore>();
        void Quick(string key, string state, double? hours) => store.SaveQuickChange(new("alpha", key, "beta", null, null, null, state, null,
            [new(state, Now.AddDays(-1))]) { Live = hours is { } at ? new("r1", Now.AddHours(at), "r0", "https://beta.example") : null });
        Quick("ALPHA-1", QuickChangeStates.Tested, -1);
        Quick("ALPHA-2", QuickChangeStates.TakenBack, -2);
        Quick("ALPHA-3", QuickChangeStates.CheckRed, null);

        var entries = (await Read(host, "?kind=changed")).Entries;

        Assert.Equal(["Wider search field", "Red button"], entries.Select(entry => entry.Title));
        Assert.Equal([false, true], entries.Select(entry => entry.TakenBack));
        Assert.Equal(("The field fits long names.", Now.AddHours(-1), "ALPHA-1", "human:sam"),
            (entries[0].Sentence, entries[0].At, entries[0].Picture?.CardKey, entries[0].Responsible));
        Assert.Equal([new("card", "ALPHA-1", "ALPHA-1")], entries[0].Links);
    }

    [Fact]
    public async Task A_confirmed_milestone_is_an_entry_and_a_proposed_one_is_not()
    {
        Projects("alpha");
        Pictures(Card("alpha", "ALPHA-1", "Start page", null));
        await using var host = Factory(["alpha"]);
        var store = host.Services.GetRequiredService<MilestoneStore>();
        Milestone(store, "First release", "People can sign in. They see their work.", MilestoneStates.Confirmed, "ALPHA-1");
        Milestone(store, "Second release", null, MilestoneStates.Proposed);

        var entry = Assert.Single((await Read(host, "?kind=changed")).Entries);

        Assert.Equal(("First release", "People can sign in.", Now.AddHours(-1), "team-lead"),
            (entry.Title, entry.Sentence, entry.At, entry.Responsible));
        Assert.Equal([new("milestone", "MS-1", "MS-1"), new("decision-record", "DEC-ALPHA-7", "DEC-ALPHA-7")], entry.Links);
        Assert.Equal([new("ALPHA-1", "Start page")], entry.Cards);
        Assert.Equal("ALPHA-1", entry.Picture?.CardKey);
    }

    [Fact]
    public async Task A_closed_check_shows_its_values_and_the_lesson_at_the_time_it_closed()
    {
        Projects("alpha");
        var lesson = new TaskImprovementLesson { Decision = "standard", Reason = "It holds.", StandardText = "Build once.",
            DocumentPath = "docs/builds.md", FollowUpCard = "ALPHA-3", Author = "human:sam", AtUtc = Now.AddHours(-1) };
        var folder = Improvement("alpha", "ALPHA-1", "Builds run once", "A build ran twice. Now it runs once.", lesson);
        new TimelineLog(NullLogger<TimelineLog>.Instance).Append(folder, new TimelineEvent
        {
            Ts = Now.AddHours(-2), Kind = TimelineEventKinds.ImprovementMeasured, Actor = "system", Summary = "measured",
        });
        // Without the event the day whose list closed the check is the time.
        Improvement("alpha", "ALPHA-2", "Older check", null, null);
        Card("alpha", "ALPHA-4", "Still measured", null, new { improvement = new TaskImprovement { LossKey = "coding.build" } });
        await using var host = Factory(["alpha"]);

        var entries = (await Read(host, "?kind=learned")).Entries;

        Assert.Equal(["Builds run once", "Older check"], entries.Select(entry => entry.Title));
        var entry = entries[0];
        Assert.Equal(("A build ran twice.", Now.AddHours(-2), "human:sam"), (entry.Sentence, entry.At, entry.Responsible));
        Assert.Equal([new("card", "ALPHA-1", "ALPHA-1"), new("document", "docs/builds.md", "docs/builds.md"), new("card", "ALPHA-3", "ALPHA-3")],
            entry.Links);
        Assert.Equal((29.4, 18.1, 20.0, "better", lesson), (entry.Result!.Before, entry.Result.After, entry.Result.Target, entry.Result.Outcome,
            entry.Result.Lesson));
        Assert.NotEqual("coding.build", entry.Result.Label);
        Assert.Equal((TimeSpan.Zero, (TaskImprovementLesson?)null, 1),
            (entries[1].At.TimeOfDay, entries[1].Result!.Lesson, entries[1].Links.Count));
    }

    [Fact]
    public async Task An_open_decision_waits_with_its_whole_question_and_an_answered_one_disappears()
    {
        Projects("alpha");
        var question = string.Join(' ', Enumerable.Repeat("longword", 30)) + "?";
        var folder = Decision("alpha", "ALPHA-1", question);
        await using var host = Factory(["alpha"]);

        var entry = Assert.Single((await Read(host, "?kind=waits")).Entries);

        Assert.Equal(("alpha", "Choose the path", Now.AddHours(-4)), (entry.Project, entry.Sentence, entry.At));
        Assert.Equal(question, entry.FullTitle);
        Assert.InRange(entry.Title.Length, 50, 60);
        Assert.EndsWith("longword…", entry.Title);
        Assert.Equal(["decision", "card"], entry.Links.Select(link => link.Kind));
        Assert.Equal(entry.Id, "decision:" + entry.Links[0].Id);
        Assert.Equal("ALPHA-1", entry.Links[1].Id);

        Directory.Move(folder, Path.Combine(Board("alpha"), TaskStates.Completed, "ALPHA-1"));
        var card = Path.Combine(Board("alpha"), TaskStates.Completed, "ALPHA-1", "task.json");
        File.WriteAllText(card, File.ReadAllText(card).Replace($"\"{TaskStates.Preparation}\"", $"\"{TaskStates.Completed}\""));
        host.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty((await Read(host, "?kind=waits")).Entries);
    }

    [Fact]
    public async Task The_answer_filters_by_kind_and_project_and_a_person_sees_only_the_own_projects()
    {
        Projects("alpha", "beta");
        Improvement("alpha", "ALPHA-1", "Alpha check", null, null);
        Improvement("beta", "BETA-1", "Beta check", null, null);
        Decision("beta", "BETA-2", "Beta question?");
        Deploys(Deploy("a", 'a', Now.AddHours(-1), "alpha", []), Deploy("b", 'b', Now.AddHours(-2), "beta", []));
        await using var host = Factory(["alpha", "beta"], networked: true);
        var projects = host.Services.GetRequiredService<ProjectRegistry>();
        foreach (var project in new[] { "alpha", "beta" }) projects.EnsureProjectForStorage(Board(project), project, DefaultWorkspace.Id);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var invite = security.InviteUser(new InviteUserRequest("viewer", "viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("alpha"))]), owner.User.Id);
        var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        using var anonymous = Client(host);
        using var all = Client(host, owner.SessionToken, owner.CsrfToken);
        using var alpha = Client(host, accepted.SessionToken, accepted.CsrfToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(["deploy:a", "deploy:b"], (await Read(all, "?kind=changed")).Entries.Select(entry => entry.Id));
        Assert.Equal(["beta", "beta", "beta"], (await Read(all, "?project=beta")).Entries.Select(entry => entry.Project));
        Assert.Equal("Beta check", Assert.Single((await Read(all, "?project=beta&kind=learned")).Entries).Title);
        Assert.Equal(["Beta question?"], (await Read(all, "?kind=waits")).Entries.Select(entry => entry.Title));
        Assert.Empty((await Read(all, "?workspace=another")).Entries);

        Assert.Equal(["alpha", "alpha"], (await Read(alpha)).Entries.Select(entry => entry.Project));
        Assert.Equal(1, (await Read(alpha)).Steps!.Sum(step => step.Count));
        Assert.Equal(HttpStatusCode.Forbidden, (await alpha.GetAsync(Route + "?project=beta")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alpha.GetAsync(Route + "/entry?id=deploy%3Ab")).StatusCode);
        var one = await alpha.GetFromJsonAsync<JournalEntry>(Route + "/entry?id=deploy%3Aa");
        Assert.Equal("deploy:a", one?.Id);

        // The own visit is the one write a viewer may send, and each person has an own one.
        Assert.Null((await Visit(alpha)).Since);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(Now.AddHours(-1), (await Visit(alpha)).Since);
        Assert.Null((await Visit(all)).Since);
    }

    /// <summary>The answers that docs/operations/journal.md names for a project and for a visit.</summary>
    [Fact]
    public async Task Access_errors_are_those_of_the_guide()
    {
        Projects("alpha", "beta", "old");
        await using var host = Factory(["alpha", "beta", "old"], networked: true);
        var projects = host.Services.GetRequiredService<ProjectRegistry>();
        foreach (var project in new[] { "alpha", "beta", "old" }) projects.EnsureProjectForStorage(Board(project), project, DefaultWorkspace.Id);
        projects.SetArchived(projects.FindByIdOrDisplayName("old")!.Id, true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        using var all = Client(host, owner.SessionToken, owner.CsrfToken);
        using var alpha = Member(IamRoles.Viewer);
        using var product = Member(IamRoles.Contributor);

        Assert.Equal((HttpStatusCode.Forbidden, "project-scope-denied"), await Refusal(alpha.GetAsync(Route + "?project=beta")));
        Assert.Equal((HttpStatusCode.Forbidden, "project-scope-denied"), await Refusal(alpha.GetAsync(Route + "?project=missing")));
        Assert.Equal((HttpStatusCode.NotFound, "project-not-found"), await Refusal(all.GetAsync(Route + "?project=missing")));
        Assert.Equal((HttpStatusCode.NotFound, "project-not-found"), await Refusal(all.GetAsync(Route + "?project=old")));
        Assert.Equal((HttpStatusCode.NotFound, "journal-entry-not-found"), await Refusal(all.GetAsync(Route + "/entry")));
        Assert.Equal((HttpStatusCode.Forbidden, "role-denied"), await Refusal(product.GetAsync(Route)));
        Assert.Equal((HttpStatusCode.Forbidden, "role-denied"), await Refusal(product.GetAsync(Route + "/entry?id=deploy%3Aa")));
        Assert.Equal((HttpStatusCode.Forbidden, "role-denied"), await Refusal(product.PostAsync(Route + "/visit", null)));

        // A service account carries a synthetic person; it must not get a visit of its own.
        Assert.Equal((HttpStatusCode.Forbidden, "person-required"), await Refusal(Service(IamRoles.Admin).PostAsync(Route + "/visit", null)));
        Assert.Equal((HttpStatusCode.Forbidden, "role-denied"), await Refusal(Service(IamRoles.Viewer).PostAsync(Route + "/visit", null)));
        Assert.False(Directory.Exists(Path.Combine(_root, ".metadata", "journal-visits")));

        HttpClient Member(string role)
        {
            var invite = security.InviteUser(new InviteUserRequest(role, role, "", null,
                [new IamGrantRequest(role, IamScope.ForProject("alpha"))]), owner.User.Id);
            var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
            return Client(host, accepted.SessionToken, accepted.CsrfToken);
        }

        HttpClient Service(string role)
        {
            var account = security.CreateServiceAccount(new CreateServiceAccountRequest(role + " bot", null,
                [new IamGrantRequest(role, IamScope.Workspace)]), owner.User.Id);
            var client = Client(host);
            client.DefaultRequestHeaders.Authorization = new("Bearer",
                security.CreateServiceAccountToken(account.Id, new CreateServiceAccountTokenRequest("bot", null), owner.User.Id).Secret);
            return client;
        }

        static async Task<(HttpStatusCode, string?)> Refusal(Task<HttpResponseMessage> request)
        {
            using var response = await request;
            return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
    }

    /// <summary>The fields that docs/operations/journal.md names, as they are sent: null, missing or an object.</summary>
    [Fact]
    public async Task The_answer_has_the_fields_of_the_guide()
    {
        Projects("alpha");
        Pictures(Card("alpha", "ALPHA-1", "With pictures", null));
        Improvement("alpha", "ALPHA-2", "Measured", null, null);
        Decision("alpha", "ALPHA-3", "Which path?");
        Deploys([Deploy("d1", 'a', Now.AddHours(-1), "alpha", ["ALPHA-1"]),
            .. Enumerable.Range(0, 30).Select(index => Deploy($"old{index:00}", 'b', Now.AddYears(-1).AddHours(-index), "alpha", []))]);
        await using var host = Factory(["alpha"]);
        using var http = Client(host);
        string[] common = ["id", "kind", "at", "projectId", "project", "title", "fullTitle", "sentence", "fullSentence", "responsible", "links"];

        var first = await http.GetFromJsonAsync<JsonElement>(Route);
        JsonElement Entry(string kind) => first.GetProperty("entries").EnumerateArray().First(entry => entry.GetProperty("kind").GetString() == kind);
        static IEnumerable<string> Names(JsonElement value) => value.EnumerateObject().Select(field => field.Name).Order();

        Assert.Equal(["entries", "next", "steps", "unread"], Names(first));
        // Decisions can still be unread right after a start, so this reads only the changes.
        var changes = await http.GetFromJsonAsync<JsonElement>(Route + "?kind=changed");
        Assert.Equal(JsonValueKind.Null, changes.GetProperty("unread").ValueKind);
        Assert.Equal(common.Append("cards").Append("picture").Order(), Names(Entry("changed")));
        Assert.Equal(common.Append("result").Order(), Names(Entry("learned")));
        Assert.Equal(common.Order(), Names(Entry("waits")));
        Assert.Equal(JsonValueKind.Null, Entry("changed").GetProperty("sentence").ValueKind);
        Assert.Equal(JsonValueKind.Null, Entry("waits").GetProperty("responsible").ValueKind);
        Assert.Equal(0, Entry("changed").GetProperty("cards").GetArrayLength());
        Assert.Equal(["after", "before", "label", "lesson", "outcome", "reason", "target"], Names(Entry("learned").GetProperty("result")));
        var picture = Entry("changed").GetProperty("picture");
        Assert.Equal(["cardKey", "pair"], Names(picture));
        Assert.Equal(["height", "path", "url", "width"], Names(picture.GetProperty("pair").GetProperty("before")));

        var second = await http.GetFromJsonAsync<JsonElement>(Route + "?before=" + Uri.EscapeDataString(first.GetProperty("next").GetString()!));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (second.GetProperty("steps").ValueKind, second.GetProperty("next").ValueKind));
    }

    [Fact]
    public async Task Two_pages_of_thirty_hold_every_entry_once_although_a_new_one_arrives_between_them()
    {
        Projects("alpha");
        // Two entries share each time, so the order within one time counts too.
        var records = Enumerable.Range(0, 60).Select(index =>
            Deploy($"d{index:00}", 'a', Now.AddHours(-1 - index / 2), "alpha", []) with { StartedAtUtc = Now.AddDays(-9).AddMinutes(index) }).ToArray();
        Deploys(records);
        await using var host = Factory(["alpha"]);

        var first = await Read(host);
        Deploys([.. records, Deploy("new", 'b', Now, "alpha", [])]);
        var second = await Read(host, "?before=" + Uri.EscapeDataString(first.Next!));

        Assert.Equal((30, 30, null), (first.Entries.Count, second.Entries.Count, second.Next));
        Assert.Equal(records.Select(record => "deploy:" + record.Id), first.Entries.Concat(second.Entries).Select(entry => entry.Id));
        Assert.NotNull(first.Steps);
        Assert.Null(second.Steps);
    }

    [Theory]
    [InlineData("?kind=other", "invalid-journal-kind")]
    [InlineData("?before=yesterday", "invalid-journal-cursor")]
    [InlineData("?before=9223372036854775807_x", "invalid-journal-cursor")]
    [InlineData("?project=missing", "project-not-found")]
    public async Task A_wrong_filter_is_refused(string query, string error)
    {
        Projects("alpha");
        await using var host = Factory(["alpha"]);
        using var http = Client(host);
        using var response = await http.GetAsync(Route + query);
        Assert.Equal(error == "project-not-found" ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_damaged_source_is_named_and_the_others_still_show()
    {
        Projects("alpha");
        Improvement("alpha", "ALPHA-1", "Alpha check", null, null);
        Directory.CreateDirectory(Path.Combine(_root, "deployments"));
        File.WriteAllText(Path.Combine(_root, "deployments", "deploy-records.json"), "[{");
        await using var host = Factory(["alpha"]);

        var page = await Read(host);

        Assert.Equal("Alpha check", Assert.Single(page.Entries).Title);
        Assert.Contains("deploys", page.Unread!);
    }

    [Fact]
    public async Task The_strip_counts_each_improvement_at_the_furthest_step_it_reached()
    {
        Projects("alpha");
        var open = new { improvement = new TaskImprovement { LossKey = "coding.build", TargetMinutesPerCard = 20 } };
        Card("alpha", "ALPHA-1", "Only a fault", null, open);
        Card("alpha", "ALPHA-2", "With a proposal", "It builds twice.", open);
        Improvement("alpha", "ALPHA-3", "Measured", null, null);
        Improvement("alpha", "ALPHA-4", "Decided", null, new() { Decision = "try-other", Reason = "No effect.", Author = "human:sam", AtUtc = Now });
        Card("alpha", "ALPHA-5", "No improvement", null);
        Card("alpha", "ALPHA-6", "Live and still measured", "It runs once.", open);
        Deploys(Deploy("d1", 'a', Now.AddDays(-1), "alpha", ["ALPHA-5", "ALPHA-6"]));
        await using var host = Factory(["alpha"]);

        Assert.Equal([new("fault", 1), new("cause", 0), new("proposal", 1), new("trial", 1), new("result", 1), new("standard", 1)],
            (await Read(host)).Steps);
    }

    [Fact]
    public void Title_and_sentence_are_cut_at_a_word_with_an_ellipsis()
    {
        var title = string.Join(' ', Enumerable.Repeat("seven77", 10)) + "a";
        Assert.Equal(80, title.Length);
        Assert.Equal(string.Join(' ', Enumerable.Repeat("seven77", 7)) + "…", JournalText.Title(title));
        var sentence = string.Join(' ', Enumerable.Repeat("nine99999", 20)) + ".";
        Assert.Equal(200, sentence.Length);
        var full = JournalText.FullSentence("## Result\n\n" + sentence + " A second one.");
        Assert.Equal(sentence, full);
        Assert.Equal(string.Join(' ', Enumerable.Repeat("nine99999", 12)) + "…", JournalText.Sentence(full));
        Assert.Null(JournalText.FullSentence(null));
        Assert.Null(JournalText.FullSentence("  \n"));
        Assert.Null(JournalText.Sentence(null));
    }

    [Fact]
    public void A_visit_within_half_an_hour_continues_and_a_later_one_is_new()
    {
        var first = JournalVisitPolicy.Next(null, Now);
        var reload = JournalVisitPolicy.Next(first, Now.AddMinutes(29));
        var later = JournalVisitPolicy.Next(reload, Now.AddMinutes(59));
        Assert.Equal((null, null, Now.AddMinutes(29)), (first.Since, reload.Since, later.Since));
        Assert.Equal(Now.AddMinutes(29), JournalVisitPolicy.Next(later, Now.AddMinutes(60)).Since);
    }

    [Fact]
    public async Task A_visit_survives_a_restart_and_a_damaged_file_and_a_full_disk_is_named()
    {
        Projects("alpha");
        await using (var host = Factory(["alpha"]))
        {
            using var http = Client(host);
            Assert.Null((await Visit(http)).Since);
        }
        var visited = Now;
        _clock.Advance(TimeSpan.FromDays(1));
        await using var again = Factory(["alpha"]);
        using var client = Client(again);
        Assert.Equal(visited, (await Visit(client)).Since);

        var file = Path.Combine(_root, ".metadata", "journal-visits", "local.json");
        File.WriteAllText(file, "{");
        Assert.Null((await Visit(client)).Since);
        File.Delete(file);
        Directory.CreateDirectory(file);
        using var refused = await client.PostAsync(Route + "/visit", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Two_hundred_entries_start_no_model_call_and_take_less_than_300_ms()
    {
        Projects("alpha");
        for (var index = 0; index < 100; index++)
            Pictures(Card("alpha", $"ALPHA-{index}", $"Change {index}", "The page is faster. More text."));
        Deploys(Enumerable.Range(0, 100).Select(index =>
            Deploy($"d{index}", 'a', Now.AddHours(-index), "alpha", [$"ALPHA-{index}"]) with { StartedAtUtc = Now.AddDays(-9).AddMinutes(index) }).ToArray());
        for (var index = 0; index < 100; index++)
        {
            var folder = Improvement("alpha", $"ALPHA-{500 + index}", $"Check {index}", "It is measured. More text.", null);
            new TimelineLog(NullLogger<TimelineLog>.Instance).Append(folder, new TimelineEvent
            {
                Ts = Now.AddHours(-index), Kind = TimelineEventKinds.ImprovementMeasured, Actor = "system", Summary = "measured",
            });
        }
        await using var host = Factory(["alpha"]);
        var reader = host.Services.GetRequiredService<JournalReader>();
        // The board itself is loaded once at the start of the server.
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobsWithArchive();
        var fastest = long.MaxValue;
        // The fastest of three reads: other work on the machine only adds time.
        for (var round = 0; round < 3; round++)
        {
            var watch = Stopwatch.StartNew();
            var page = await reader.Read(new DefaultHttpContext { RequestServices = host.Services }, new(), null, 200, CancellationToken.None);
            fastest = Math.Min(fastest, watch.ElapsedMilliseconds);
            Assert.Equal(200, page.Entries.Count);
            Assert.Equal(100, page.Entries.Count(entry => entry.Picture is not null));
        }

        Assert.Equal(0, _model.Calls);
        Assert.True(fastest < 300, $"200 entries took {fastest} ms.");
    }

    /// <summary>Counts every prompt that would reach a model.</summary>
    private sealed class CountingOneShot : ICliOneShot
    {
        internal int Calls;
        public string CliType => "claude";
        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("The journal calls no model.");
        }
    }

    private static async Task<JournalPage> Read(WebApplicationFactory<Program> host, string query = "")
    {
        using var http = Client(host);
        return await Read(http, query);
    }

    private static async Task<JournalPage> Read(HttpClient http, string query = "")
    {
        using var response = await http.GetAsync(Route + query);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<JournalPage>())!;
    }

    private static async Task<JournalVisit> Visit(HttpClient http)
    {
        using var response = await http.PostAsync(Route + "/visit", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JournalVisit>())!;
    }

    private string Board(string project) => Path.Combine(_root, "projects", project);
    private string Repository(string project) => Path.Combine(_root, "repositories", project);

    private void Projects(params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Board(name), state));
            Directory.CreateDirectory(Repository(name));
        }
    }

    private string Card(string project, string key, string title, string? summary, object? more = null, string state = TaskStates.Completed)
    {
        var folder = Path.Combine(Board(project), state, key);
        Directory.CreateDirectory(folder);
        var card = JsonSerializer.SerializeToNode(new
        {
            id = key, key, title, summary, state, order = 1, agent = "claude", createdAt = Now.AddHours(-4), enteredLaneAt = Now.AddHours(-4),
        }, Web)!.AsObject();
        if (more is not null)
            foreach (var (name, value) in JsonSerializer.SerializeToNode(more, Web)!.AsObject()) card[name] = value?.DeepClone();
        File.WriteAllText(Path.Combine(folder, "task.json"), card.ToJsonString());
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
        return folder;
    }

    private string Improvement(string project, string key, string title, string? summary, TaskImprovementLesson? lesson)
        => Card(project, key, title, summary, new
        {
            improvement = new TaskImprovement
            {
                LossKey = "coding.build", TargetMinutesPerCard = 20, Lesson = lesson,
                Effect = new()
                {
                    LiveSince = Now.AddDays(-18), BeforeMinutesPerCard = 29.4, AfterMinutesPerCard = 18.1, Outcome = "better",
                    TargetReached = true, Reason = "The value fell.",
                },
            },
        });

    private string Decision(string project, string key, string question)
        => Card(project, key, "Choose the path", null, new
        {
            kind = TaskKinds.Decision,
            decision = new DecisionContent { Question = question, Options = [new() { Id = "a", Label = "One" }, new() { Id = "b", Label = "Two" }] },
        }, TaskStates.Preparation);

    private static void Pictures(string folder)
    {
        var view = Path.Combine(folder, "results", "board");
        Directory.CreateDirectory(view);
        foreach (var state in new[] { "before", "after" })
            File.WriteAllBytes(Path.Combine(view, state + "-1440-light.png"), PngFixture.Create(1440, 900));
        File.WriteAllText(Path.Combine(folder, "results", "picture-pairs.json"), """
            { "pairs": [ { "view": "Board", "width": 1440, "theme": "light",
              "before": "results/board/before-1440-light.png", "after": "results/board/after-1440-light.png", "marks": [] } ] }
            """);
    }

    private static DeployRecord Deploy(string id, char commit, DateTime ended, string? project, string[]? cards) => new()
    {
        Id = id, StartedAtUtc = ended.AddMinutes(-20), EndedAtUtc = ended, ToCommit = new string(commit, 40), Outcome = "succeeded",
        Project = project, CardsInRange = cards, CardRangeVersion = 1,
    };

    /// <summary>The file as the deploy record store writes it; the store itself would read the cards from Git.</summary>
    private void Deploys(params DeployRecord[] records)
    {
        Directory.CreateDirectory(Path.Combine(_root, "deployments"));
        File.WriteAllText(Path.Combine(_root, "deployments", DeployRecordStore.FileName), JsonSerializer.Serialize(records, Web));
    }

    private void Environments(string project)
    {
        var folder = Path.Combine(Repository(project), "docs", "deployments", "environments");
        Directory.CreateDirectory(folder);
        foreach (var (id, kind) in new[] { ("production", "production"), ("stage", "stage") })
            File.WriteAllText(Path.Combine(folder, id + ".json"), $$"""
                { "id": "{{id}}", "name": "{{id}}", "kind": "{{kind}}", "targetHostId": "host-{{id}}",
                  "address": "http://{{id}}.example", "template": "container", "destination": "8082",
                  "healthUrl": "https://{{id}}.example/health" }
                """);
    }

    private void Milestone(MilestoneStore store, string name, string? story, string state, params string[] cards)
        => store.Add("alpha", (id, _) => new Milestone(id, "alpha", name, MilestoneSourceKinds.Release, "v1", new string('a', 40), story,
            "chronicler", state, state == MilestoneStates.Confirmed ? "DEC-ALPHA-7" : null, Now.AddHours(-2),
            state == MilestoneStates.Confirmed ? Now.AddHours(-1) : null,
            new(MilestoneCodeChangeStates.FirstMilestone, null, null, null, []),
            MilestoneUiChange.Of(cards.Select(card => new MilestoneViewChange("Start", Shot(card), Shot(card))).ToArray()))
        { DecidedBy = "team-lead" });

    private MilestoneScreenshot Shot(string card) => new(card, Now.AddHours(-3), "results/start.png", "/start.png", "Start");

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return client;
    }

    private WebApplicationFactory<Program> Factory(string[] projects, bool networked = false, string source = "none")
        => new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                projects.SelectMany((name, index) => new Dictionary<string, string?>
                {
                    [$"WatchPaths:{index}:Name"] = name, [$"WatchPaths:{index}:Path"] = Board(name),
                    [$"WatchPaths:{index}:RootPath"] = Repository(name), [$"WatchPaths:{index}:RepositoryPath"] = Repository(name),
                }).Concat(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root, ["Security:Profile"] = networked ? "networked" : "local", ["AllowedHosts"] = "*",
                    ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"), ["InstanceDeploy:SourceProject"] = source,
                })));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(new CliOneShotRegistry([_model]));
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
            });
        });
}
