using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.DailyUpdate;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Secrets;
using AgentStudio.Speech;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5594: from the stored cards, goals and reports to an episode that can be played, against a fake Google endpoint.</summary>
public sealed class DailyUpdateEndpointTests : IDisposable
{
    private const string Route = "/api/operator/daily-update/episodes";
    private const string Settings = "/api/operator/daily-update/settings";
    private const string Switch = "/api/projects/Harbor/daily-update/setting";
    private const string Budget = "/api/workspace/speech";
    private const string Update = "2026-12-28-update";
    private const string Decisions = "2026-12-28-decisions";
    // 07:00 UTC, a quarter of an hour after the default time.
    private static readonly DateTime Now = new(2026, 12, 28, 7, 0, 0, DateTimeKind.Utc);
    private readonly PauseClock _clock = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "daily-update-" + Guid.NewGuid().ToString("N"));
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "daily-update-keys-" + Guid.NewGuid().ToString("N"));
    // Built at run time: no key-shaped value stands in the source.
    private readonly string _key = "key-" + Guid.NewGuid().ToString("N");
    private readonly FakeGoogle _google = new();
    private readonly CapturedLog _log = new();

    private string Days => Path.Combine(_root, ".metadata", "daily-update");

    public DailyUpdateEndpointTests() => _clock.SetUtcNow(new DateTimeOffset(Now));

    [Fact]
    public async Task A_normal_day_is_written_checked_spoken_once_and_played()
    {
        WriteDay();
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        await Prepare(factory);

        var list = await Json(client, Route);
        Assert.Equal("2026-12-29T06:45:00Z", list.GetProperty("next").GetString());
        var episodes = list.GetProperty("episodes").EnumerateArray().ToArray();
        Assert.Equal([Update, Decisions], episodes.Select(episode => episode.GetProperty("id").GetString()));
        Assert.Equal(("ready", 4.0, 1), (episodes[0].GetProperty("sound").GetString(), episodes[0].GetProperty("seconds").GetDouble(),
            episodes[0].GetProperty("questions").GetInt32()));
        Assert.Equal(["chief-of-staff", "release-manager", "review-lead", "deployment-hosting"],
            episodes[0].GetProperty("speakers").EnumerateArray().Select(speaker => speaker.GetProperty("role").GetString()));

        var chapters = Chapters(await Json(client, Route + "/" + Update));
        Assert.Equal(["situation", "news", "question", "running"], chapters.Select(chapter => chapter.GetProperty("kind").GetString()));
        var texts = chapters.Select(chapter => chapter.GetProperty("text").GetString()!).ToArray();
        Assert.Contains("Yesterday 2 cards were finished.", texts[0]);
        Assert.Contains("In your projects 1 decision waits for you. 1 card cannot go on without your answer.", texts[0]);
        // The step that was reached before the last update is no news. The night brief says 5, and 4 is recorded.
        Assert.Equal("A step of the goal “Websites for clients” is finished: “First draft”. "
            + "The fleet operator recorded 2 decisions in the last night brief.", texts[1]);
        Assert.Contains("“Which restore path should run?”", texts[2]);
        Assert.Contains("You can choose “Cold host” or “Warm host”. The recommendation is “Cold host”.", texts[2]);
        Assert.StartsWith("decision-card.opened|", chapters[2].GetProperty("occurrenceId").GetString());
        Assert.Equal("At the time of this update 1 card is in work. The newest one is “New menu”. Your running goal is not on track. "
            + "That is all for now. You can leave the rest to us.", texts[3]);
        Assert.All(texts, text => Assert.DoesNotMatch("HARBOR-[0-9]|[*#`]", text));

        // Each member speaks with the own voice. The second episode asks the same question, so its sound is there already.
        var again = Assert.Single(Chapters(await Json(client, Route + "/" + Decisions)));
        Assert.Equal((texts[2], 1.0), (again.GetProperty("text").GetString(), again.GetProperty("seconds").GetDouble()));
        Assert.Equal(4, _google.Requests.Count);
        Assert.Equal(["Gacrux", "Fenrir", "Sulafat", "Algenib"], _google.Requests.Select(Voice));
        await Prepare(factory);
        Assert.Equal(4, _google.Requests.Count);

        var url = chapters[0].GetProperty("soundUrl").GetString()!;
        using var whole = await client.GetAsync(url);
        Assert.Equal("audio/wav", whole.Content.Headers.ContentType!.MediaType);
        Assert.True(whole.Headers.CacheControl!.Private);
        var wav = await whole.Content.ReadAsByteArrayAsync();
        using var range = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(44, 143) } };
        using var part = await client.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(wav[44..144], await part.Content.ReadAsByteArrayAsync());
        foreach (var missing in new[] { Route + "/2026-12-27-update", Route + "/2026-12-28-other", $"{Route}/{Update}/chapters/4/sound" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(missing)).StatusCode);

        // The stored sentence names where its number comes from.
        var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(Days, "2026-12-28.json"))).RootElement;
        var finished = Assert.Single(stored.GetProperty("episodes")[0].GetProperty("chapters")[0].GetProperty("sentences").EnumerateArray(),
            sentence => sentence.GetProperty("text").GetString()!.StartsWith("Yesterday", StringComparison.Ordinal));
        Assert.Equal(("now.days.2026-12-27", "2"), (finished.GetProperty("sources")[0].GetProperty("ref").GetString(),
            finished.GetProperty("sources")[0].GetProperty("value").GetString()));
        await KeyAppearsNowhere(client, url);
    }

    [Fact]
    public async Task A_night_brief_already_told_is_not_repeated_when_the_next_day_is_written_less_than_24_hours_later()
    {
        using var factory = Factory();
        using var client = Client(factory);

        // The first update is written late, at noon, well after its 06:45 schedule (a restart that caught up).
        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc)));
        // Published between the first update's own 24-hour lookback and the moment it is written, so it is told once, today.
        WriteBrief(new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc));
        await Prepare(factory);
        var first = Chapters(await Json(client, Route + "/" + Update));
        Assert.Contains(first, chapter => chapter.GetProperty("kind").GetString() == "news");
        Assert.Contains("The fleet operator recorded 1 decision in the last night brief.", first[1].GetProperty("text").GetString());

        // The next day's schedule falls under 19 hours later; a lookback counted from "now" instead of from the
        // last written update would reach back past noon and tell the same brief again.
        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2026, 12, 29, 6, 45, 0, DateTimeKind.Utc)));
        await Prepare(factory);
        var second = Chapters(await Json(client, Route + "/2026-12-29-update"));
        Assert.DoesNotContain(second, chapter => chapter.GetProperty("kind").GetString() == "news");
        Assert.All(second.Select(chapter => chapter.GetProperty("text").GetString()!),
            text => Assert.DoesNotContain("night brief", text));
    }

    private void WriteBrief(DateTime publishedAtUtc)
    {
        var brief = new TeamMemberReportRecordV1("prp_night", "fleet-operator", "fleet-operator", "night", FleetOperatorPolicy.ReportTemplate,
            "published", "", publishedAtUtc, [new("limit", "Raised the limit to 5", 90) { Body = "applied: 3 → 4 (receipt-5)" }], [], [], 0, 0);
        Directory.CreateDirectory(Path.Combine(_root, ".metadata", "team-member-reports"));
        DurableFile.WriteAllText(Path.Combine(_root, ".metadata", "team-member-reports", DefaultWorkspace.Id + ".json"),
            JsonSerializer.Serialize(new[] { brief }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task The_schedule_keeps_its_local_time_over_the_Berlin_spring_clock_change()
    {
        using var factory = Factory();
        using var client = Client(factory);
        factory.Services.GetRequiredService<WorkspaceSettingsService>().SetUsageCalendar(DefaultWorkspace.Id, "Europe/Berlin", DayOfWeek.Monday);

        // 2027-03-28 is the day Berlin leaves winter time; local 06:45 is 05:45 UTC the day before and 04:45 UTC that day.
        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2027, 3, 27, 5, 45, 0, DateTimeKind.Utc)));
        await Prepare(factory);
        Assert.True(File.Exists(Path.Combine(Days, "2027-03-27.json")));
        Assert.False(File.Exists(Path.Combine(Days, "2027-03-28.json")));

        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2027, 3, 28, 4, 44, 0, DateTimeKind.Utc)));
        await Prepare(factory);
        Assert.False(File.Exists(Path.Combine(Days, "2027-03-28.json")));

        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2027, 3, 28, 4, 45, 0, DateTimeKind.Utc)));
        await Prepare(factory);
        Assert.True(File.Exists(Path.Combine(Days, "2027-03-28.json")));
        var ids = (await Json(client, Route)).GetProperty("episodes").EnumerateArray()
            .Select(episode => episode.GetProperty("id").GetString()).ToArray();
        Assert.Contains("2027-03-28-update", ids);
    }

    [Fact]
    public async Task A_day_without_news_has_no_second_episode()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await Prepare(factory);
        var episode = Assert.Single((await Json(client, Route)).GetProperty("episodes").EnumerateArray());
        Assert.Equal((0, JsonValueKind.Null), (episode.GetProperty("questions").GetInt32(), episode.GetProperty("seconds").ValueKind));
        var chapters = Chapters(await Json(client, Route + "/" + Update));
        Assert.Equal(["situation", "running"], chapters.Select(chapter => chapter.GetProperty("kind").GetString()));
        Assert.EndsWith("There is no other news since the last update.", chapters[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task The_owner_sets_the_time_and_one_update_is_written_a_day()
    {
        using var factory = Factory();
        using var client = Client(factory);
        Assert.Equal(("06:45", "UTC", true), await Time(await client.GetAsync(Settings)));
        foreach (var wrong in new object[] { new { time = "25:00" }, new { time = "7:00" }, new { } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Settings, wrong)).StatusCode);
        Assert.Equal(("07:01", "UTC", true), await Time(await client.PutAsJsonAsync(Settings, new { time = "07:01" })));

        await Prepare(factory);
        Assert.Empty((await Json(client, Route)).GetProperty("episodes").EnumerateArray());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Prepare(factory);
        var written = File.ReadAllText(Path.Combine(Days, "2026-12-28.json"));
        _clock.Advance(TimeSpan.FromHours(3));
        await Prepare(factory);
        Assert.Equal(written, File.ReadAllText(Path.Combine(Days, "2026-12-28.json")));

        // The next one looks back to this one; after a week it is gone.
        for (var day = 0; day < 7; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await Prepare(factory);
        }
        var ids = (await Json(client, Route)).GetProperty("episodes").EnumerateArray().Select(episode => episode.GetProperty("id").GetString()).ToArray();
        Assert.Equal((7, "2027-01-04-update", "2026-12-29-update"), (ids.Length, ids[0], ids[^1]));
        Assert.False(File.Exists(Path.Combine(Days, "2026-12-28.json")));
        Assert.True(File.Exists(Path.Combine(Days, "settings.json")));

        async Task<(string?, string?, bool)> Time(HttpResponseMessage response)
        {
            var body = await Body(response);
            return (body.GetProperty("time").GetString(), body.GetProperty("timeZone").GetString(), body.GetProperty("canEdit").GetBoolean());
        }
    }

    [Fact]
    public async Task Switched_off_or_without_a_key_the_episode_is_text_that_says_why()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await StoreKey(factory);
        await Prepare(factory);
        Assert.False((await Json(client, Switch)).GetProperty("enabled").GetBoolean());
        await TextOnly("off");

        await factory.Services.GetRequiredService<ISecretProvider>().DeleteAsync(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName, SecretActor.Human("owner"));
        await SwitchOn(client);
        await Prepare(factory);
        await TextOnly("no-key");
        Assert.Empty(_google.Requests);

        // The key is all that was missing.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await StoreKey(factory);
        await Prepare(factory);
        Assert.Equal("ready", await Sound(client, Update));

        // Sound that exists is not played for a project that is switched off.
        var url = Chapters(await Json(client, Route + "/" + Update))[0].GetProperty("soundUrl").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Switch, new { enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        await TextOnly("off");

        async Task TextOnly(string state)
        {
            var episode = await Json(client, Route + "/" + Update);
            Assert.Equal((state, JsonValueKind.Null), (episode.GetProperty("episode").GetProperty("sound").GetString(), episode.GetProperty("episode").GetProperty("seconds").ValueKind));
            Assert.All(Chapters(episode), chapter =>
            {
                Assert.NotEmpty(chapter.GetProperty("text").GetString()!);
                Assert.Equal(JsonValueKind.Null, chapter.GetProperty("soundUrl").ValueKind);
            });
        }
    }

    [Fact]
    public async Task The_limit_in_the_middle_keeps_the_spoken_chapters_and_the_next_month_continues()
    {
        WriteDay();
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Budget + "/limit", new { monthlyLimitUsd = 0.0004m })).StatusCode);
        await Prepare(factory);
        await Prepare(factory);
        Assert.Equal(2, _google.Requests.Count);
        Assert.Equal("limit", await Sound(client, Update));
        Assert.Equal([true, true, false, false], Chapters(await Json(client, Route + "/" + Update))
            .Select(chapter => chapter.GetProperty("soundUrl").ValueKind == JsonValueKind.String));

        // A new month has a new budget.
        _clock.Advance(TimeSpan.FromDays(4));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Budget + "/limit", new { monthlyLimitUsd = 5 })).StatusCode);
        await Prepare(factory);
        Assert.Equal("ready", await Sound(client, "2027-01-01-update"));
    }

    [Fact]
    public async Task Only_the_newest_update_is_still_spoken()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await Prepare(factory);
        _clock.Advance(TimeSpan.FromDays(1));
        await StoreKey(factory);
        await Prepare(factory);
        Assert.Equal("ready", await Sound(client, "2026-12-29-update"));
        Assert.DoesNotContain(_google.Requests, request => request.Body.Contains("Monday", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, Chapters(await Json(client, Route + "/" + Update))[0].GetProperty("soundUrl").ValueKind);
        // The episodes that will never have all sounds do not keep a person waiting.
        Assert.Contains(await Sound(client, Update), new[] { "ready", "none" });
    }

    [Fact]
    public async Task An_unreadable_budget_costs_the_sound_and_not_the_text()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Directory.CreateDirectory(Path.Combine(_root, ".metadata", "speech"));
        File.WriteAllText(Path.Combine(_root, ".metadata", "speech", "budget.json"), "{ broken");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(factory));
        Assert.Empty(_google.Requests);
        Assert.Equal("none", await Sound(client, Update));
    }

    [Fact]
    public async Task A_text_google_cannot_speak_is_paid_for_once_and_the_others_are_spoken()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        _google.Answer = number => number == 1 ? FakeGoogle.Error(HttpStatusCode.BadRequest) : FakeGoogle.Pcm();
        await Prepare(factory);
        var asked = _google.Requests.Count;
        await Prepare(factory);
        Assert.Equal(asked, _google.Requests.Count);
        var chapters = Chapters(await Json(client, Route + "/" + Update));
        Assert.Equal([false, true], chapters.Select(chapter => chapter.GetProperty("soundUrl").ValueKind == JsonValueKind.String));
        Assert.Equal("ready", await Sound(client, Update));
    }

    [Fact]
    public async Task Only_a_person_who_reads_every_project_gets_an_episode_and_only_the_owner_changes_it()
    {
        WriteDay();
        using var factory = Factory(SecurityProfiles.Networked);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var harbor = registry.FindByIdOrDisplayName("Harbor")!;
        var other = registry.EnsureProjectForStorage(Path.Combine(_root, "projects", "lighthouse"), "Lighthouse", DefaultWorkspace.Id);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var first = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        await StoreKey(factory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var owner = (first.SessionToken, first.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, (await Send(owner, HttpMethod.Put, Switch, new { enabled = true })).StatusCode);
        // Harbor alone is switched on, so the update is about Harbor alone.
        await Prepare(factory);

        (string, string) Person(string name, string role, params string[] projects)
        {
            var invitation = store.InviteUser(new InviteUserRequest(name, name, role, projects));
            var accepted = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
            return (accepted.SessionToken, accepted.CsrfToken);
        }
        var reader = Person("harbor.reader", StudioRoles.Operator, harbor.Id);
        var stranger = Person("lighthouse.reader", StudioRoles.Operator, other.Id);
        var sound = $"{Route}/{Update}/chapters/0/sound";
        foreach (var person in new[] { owner, reader })
        {
            Assert.Equal(2, (await Body(await Send(person, HttpMethod.Get, Route))).GetProperty("episodes").GetArrayLength());
            foreach (var route in new[] { Route + "/" + Update, sound })
                Assert.Equal(HttpStatusCode.OK, (await Send(person, HttpMethod.Get, route)).StatusCode);
        }
        Assert.Equal(0, (await Body(await Send(stranger, HttpMethod.Get, Route))).GetProperty("episodes").GetArrayLength());
        foreach (var route in new[] { Route + "/" + Update, sound })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(stranger, HttpMethod.Get, route)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(null, HttpMethod.Get, route)).StatusCode);
        }

        Assert.False((await Body(await Send(reader, HttpMethod.Get, Settings))).GetProperty("canEdit").GetBoolean());
        Assert.False((await Body(await Send(reader, HttpMethod.Get, Switch))).GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Put, Settings, new { time = "05:00" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Put, Switch, new { enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(owner, HttpMethod.Put, Settings, new { time = "05:00" })).StatusCode);

        async Task<HttpResponseMessage> Send((string Session, string Csrf)? person, HttpMethod method, string route, object? body = null)
        {
            using var request = new HttpRequestMessage(method, route);
            if (person is { } signedIn)
            {
                request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={signedIn.Session}");
                request.Headers.Add("X-CSRF-Token", signedIn.Csrf);
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
            }
            if (body is not null) request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }

    [Fact]
    public async Task The_worker_writes_and_speaks_the_update_of_today()
    {
        using var factory = Factory(host: services => services.AddHostedService<DailyUpdateWorker>());
        using var client = Client(factory);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!File.Exists(Path.Combine(Days, "2026-12-28.json"))) await Task.Delay(20, limit.Token);
        Assert.Equal("off", await Sound(client, Update));
    }

    [Fact]
    public async Task An_unknown_project_has_no_switch()
    {
        using var factory = Factory();
        using var client = Client(factory);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/unknown-project/daily-update/setting")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Switch, new { })).StatusCode);
    }

    // ---- The day --------------------------------------------------------------

    private string Tasks => Path.Combine(_root, "projects", "harbor", "tasks");
    private string Repository => Path.Combine(_root, "projects", "harbor", "repository");

    /// <summary>Two finished cards, one in work, one question that holds a card, a goal with a new step, and a night brief.</summary>
    private void WriteDay()
    {
        WriteCard("HARBOR-1", TaskStates.Completed, Now.AddHours(-20), "Sign in");
        WriteCard("HARBOR-2", TaskStates.Completed, Now.AddHours(-18), "Sign out");
        WriteCard("HARBOR-3", TaskStates.Progress, Now.AddMinutes(-20), "New menu");
        WriteCard("HARBOR-4", TaskStates.Ready, Now.AddHours(-9), "Restore the backup");
        WriteCard("HARBOR-5", TaskStates.Preparation, Now.AddHours(-8), "Restore", new DecisionContent
        {
            Question = "Which restore path should run?", RecommendedOptionId = "cold", Dependants = ["HARBOR-4"],
            Options = [new() { Id = "cold", Label = "Cold host" }, new() { Id = "warm", Label = "Warm host" }],
        });
        DurableFile.WriteAllText(Path.Combine(Repository, GoalService.Folder, "HARBOR-G1.json"), """
            {"schemaVersion":1,"key":"HARBOR-G1","type":"outcome","title":"Websites for clients","state":"active","owner":"product-manager","milestones":[
              {"id":"M1","title":"Old step","due":"2026-12-20","state":"reached","reachedAt":"2026-12-19T10:00:00Z","criteria":[],"moves":[]},
              {"id":"M2","title":"First draft","due":"2026-12-30","state":"reached","reachedAt":"2026-12-27T20:00:00Z","criteria":[],"moves":[]}]}
            """);
        var brief = new TeamMemberReportRecordV1("prp_night", "fleet-operator", "fleet-operator", "night", FleetOperatorPolicy.ReportTemplate, "published", "",
            Now.AddHours(-2), [new("limit", "Raised the limit to 5", 90) { Body = "applied: 3 → 4 (receipt-5)" },
                new("later", "Slower start", 50) { Body = "proposed: off → on (unmatched)" }, new("action", "Look at the disk", 60) { Body = "Owner owner, urgency today" }], [], [], 0, 0);
        DurableFile.WriteAllText(Path.Combine(_root, ".metadata", "team-member-reports", DefaultWorkspace.Id + ".json"),
            JsonSerializer.Serialize(new[] { brief }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private void WriteCard(string key, string state, DateTime entered, string title, DecisionContent? decision = null)
    {
        var folder = Path.Combine(Tasks, state, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title, state, mode = TaskModes.Coding, kind = decision is null ? "task" : "decision",
            createdBy = "requester", enteredLaneAt = entered, createdAt = entered, decision,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Do it.");
    }

    // ---- The host --------------------------------------------------------------

    /// <summary>The local Owner; a write names the client, as the app does.</summary>
    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private static Task Prepare(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<DailyUpdateService>().PrepareAsync(CancellationToken.None);

    private Task<SecretRecord> StoreKey(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ISecretProvider>().PutAsync(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName, _key, SecretActor.Human("owner"));

    private static async Task SwitchOn(HttpClient client)
    {
        using var response = await client.PutAsJsonAsync(Switch, new { enabled = true });
        Assert.True((await Body(response)).GetProperty("enabled").GetBoolean());
    }

    private static string? Voice(FakeGoogle.Request request) => JsonDocument.Parse(request.Body).RootElement
        .GetProperty("generation_config").GetProperty("speech_config")[0].GetProperty("voice").GetString();

    private static JsonElement[] Chapters(JsonElement episode) => [.. episode.GetProperty("chapters").EnumerateArray()];

    private static async Task<string?> Sound(HttpClient client, string id)
        => (await Json(client, Route + "/" + id)).GetProperty("episode").GetProperty("sound").GetString();

    private static async Task<JsonElement> Json(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        return await Body(response);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, response.StatusCode + body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task KeyAppearsNowhere(HttpClient client, string sound)
    {
        foreach (var route in new[] { Route, Route + "/" + Update, Settings, Switch, Budget, sound })
            Assert.DoesNotContain(_key, await client.GetStringAsync(route));
        Assert.Contains(_log.Lines, line => line.Contains(GeminiSpeechClient.KeyHeader, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_log.Lines, line => line.Contains(_key, StringComparison.Ordinal));
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray();
        Assert.Contains(files, file => file.EndsWith("2026-12-28.json", StringComparison.Ordinal));
        foreach (var file in files)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            Assert.False((await reader.ReadToEndAsync()).Contains(_key, StringComparison.Ordinal), file);
        }
    }

    private WebApplicationFactory<Program> Factory(string profile = SecurityProfiles.Local, Action<IServiceCollection>? host = null)
    {
        Directory.CreateDirectory(Tasks);
        Directory.CreateDirectory(Repository);
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                // The host writes no HTTP headers at its own log level; here it would, so the test sees what they hold.
                services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(_ => LoggerFactory.Create(logging =>
                    logging.AddProvider(_log).AddFilter("System.Net.Http.HttpClient", LogLevel.Trace))));
                services.AddHttpClient(GeminiSpeechClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
                host?.Invoke(services);
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Cards:ReaderLanguage"] = "English",
                ["Security:Profile"] = profile,
                ["Secrets:KeyFile"] = Path.Combine(_keys, "secrets.kek"),
                ["AllowedHosts"] = profile == SecurityProfiles.Networked ? "studio.test" : "*",
                ["WatchPaths:0:Name"] = "Harbor",
                ["WatchPaths:0:Path"] = Tasks,
                ["WatchPaths:0:RootPath"] = Repository,
                ["WatchPaths:0:RepositoryPath"] = Repository,
            }));
        });
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Tasks, "Harbor", DefaultWorkspace.Id);
        factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        // The Wiki warmup publishes the snapshot that the goals and the questions of documents are read from.
        factory.Services.GetRequiredService<ProjectDocsService>().ListWikiWorkbenchPreviews("Harbor", "none");
        return factory;
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _keys })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
