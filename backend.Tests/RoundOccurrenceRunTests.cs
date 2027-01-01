using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.MorningRound;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5544: whole runs of the morning round, from the schedule over a host to the stored text.</summary>
public sealed class RoundOccurrenceRunTests : TeamMemberEndpointsTests
{
    private const string RunnerInstance = "round-runner-instance";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateOnly Tuesday = new(2026, 11, 24);
    // 07:00 in Berlin.
    private static readonly DateTime Start = new(2026, 11, 24, 6, 0, 0, DateTimeKind.Utc);
    private string _runnerId = "";
    private int _advertised;

    private FakeTimeProvider Clock => _clock;

    // The owner signs in shortly before the round, so the session lasts for the test.
    public RoundOccurrenceRunTests() => Clock.SetUtcNow(Start.AddMinutes(-30));

    [Fact]
    public async Task The_schedule_writes_one_text_per_member_and_day_and_charges_weekly_tokens_only()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });

        At(Start.AddSeconds(-10));
        await round.Runs.StepAsync(default);
        Assert.Empty(round.Sessions());

        At(Start);
        await round.Runs.StepAsync(default);
        var quality = Assert.Single(round.Sessions());
        Assert.Equal((round.Member("quality-lead"), RoundOccurrence.Daily), (quality.InstanceId, quality.WakeCause));
        var lease = await round.Claim();
        await round.Runs.StepAsync(default);
        Assert.Equal(["waiting", "running"], await round.States());
        Assert.Contains("Skill quality-report.", lease.Prompt);
        Assert.Contains("Skill morning-round.", lease.Prompt);
        await round.Complete(lease, Answer("{f:bugs.open} Fehler sind offen."));

        // The others are finished, so the chief of staff does not wait twenty minutes and reads the text.
        At(Start.AddMinutes(1));
        await round.Runs.StepAsync(default);
        var briefing = await round.Claim();
        Assert.Contains("{f:quality-lead.bugs.open} Fehler sind offen.", briefing.Prompt);
        await round.Complete(briefing, Answer("{f:questions.open} Fragen warten."));
        At(Start.AddMinutes(2));
        await round.Runs.StepAsync(default);
        await NobodyObjects(round);

        var run = Assert.Single(await round.List());
        // Two texts, two members asked for an objection, and the second look of the quality lead.
        Assert.Equal(("daily-2026-11-24", "schedule", 5 * 1_200L), (run.GetProperty("id").GetString(),
            run.GetProperty("startedBy").GetProperty("kind").GetString(), run.GetProperty("tokens").GetInt64()));
        Assert.NotEqual(JsonValueKind.Null, run.GetProperty("finishedAtUtc").ValueKind);
        Assert.Equal(["written", "written"], await round.States());
        Assert.Equal(["morning-round", "decision-briefing"], run.GetProperty("members")[0].GetProperty("skills").EnumerateArray().Select(name => name.GetString()));
        var day = await round.Day();
        Assert.Equal(2, day.Length);
        Assert.All(day, member => Assert.Equal("written", member.GetProperty("state").GetString()));
        var stored = day.Single(member => member.GetProperty("roleId").GetString() == "quality-lead").GetProperty("text");
        Assert.Equal(("Der Morgen", "Guten Morgen."), (stored.GetProperty("report").GetProperty("title").GetString(), stored.GetProperty("spoken")[0].GetString()));

        // The same day starts no second session, the next working day does.
        var balances = await round.Allowances();
        Assert.Equal(3 * 1_200L, balances.GetProperty(round.Member("quality-lead")).GetProperty("usedTokens").GetInt64());
        Assert.Equal(2 * 1_200L, balances.GetProperty(round.Member("chief-of-staff")).GetProperty("usedTokens").GetInt64());
        Assert.All(balances.EnumerateObject(), row => Assert.Equal(0, row.Value.GetProperty("usedSessions").GetInt32()));
        At(Start.AddHours(4));
        await round.Runs.StepAsync(default);
        Assert.Equal(5, round.Sessions().Count);
        At(Start.AddDays(1));
        await round.Runs.StepAsync(default);
        Assert.Equal(6, round.Sessions().Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_daily_session_writes_in_the_stored_tone_and_keeps_its_format()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead");
        var member = round.Member("quality-lead");
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var path = new TeamScope(round.Project.WorkspaceId, round.Project.Id).Path;
        data.Read(path);
        WriteDataByHand(data.Root, path, JsonSerializer.Serialize(new TeamDefinition(1, [member], [], [], MemberSettings: new Dictionary<string, TeamMemberSettings>
        {
            [member] = new(Presentation: new(Voice: "Tone: dry.", AnswerLength: new(4, 4, 1))),
        }), TeamDefinition.Json));
        data.ReadSnapshot(refreshRemote: false);
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);

        var lease = await round.Claim();
        Assert.Equal(RoundOccurrence.Daily, Assert.Single(round.Sessions()).WakeCause);
        Assert.Contains("Wording: Tone: dry. Answer in one line. " + TeamMemberStyleNote.Limits, lease.Prompt);
        // The validator takes the same answer as without a tone.
        await round.Complete(lease, Answer("{f:bugs.open} Fehler sind offen."));
        At(Start.AddMinutes(1));
        await round.Runs.StepAsync(default);
        Assert.Equal(["written"], await round.States());
    }

    [Fact]
    public async Task With_the_setting_off_no_session_starts()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead");
        var settings = await ReadOk(round.Owner.GetAsync(round.Url + "/settings"));
        Assert.Equal((false, "working", "07:00", 600_000L, JsonValueKind.Null), (settings.GetProperty("enabled").GetBoolean(),
            settings.GetProperty("days").GetString(), settings.GetProperty("start").GetString(), settings.GetProperty("memberBudgets")[0].GetProperty("tokensLeft").GetInt64(), settings.GetProperty("nextRunUtc").ValueKind));
        At(Start);
        await round.Runs.StepAsync(default);
        await Refused(round, new { scope = "all" }, HttpStatusCode.Conflict, "switched-off");
        Assert.Empty(round.Sessions());
        Assert.Empty(await round.List());
    }

    [Fact]
    public async Task Switching_off_ends_what_has_not_started()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        await round.Put(new { enabled = false, days = "working", start = "07:00" });
        var run = Assert.Single(await round.List());
        Assert.All(run.GetProperty("members").EnumerateArray(), member => Assert.Equal(("failed", RoundOccurrence.SwitchedOff),
            (member.GetProperty("state").GetString(), member.GetProperty("reason").GetString())));
        Assert.Null(await round.TryClaim());
    }

    [Fact]
    public async Task Without_a_host_every_member_fails_with_the_reason_forty_minutes_after_the_start()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        foreach (var minutes in new[] { 0, 10, 20, 30, 40 })
        {
            Clock.SetUtcNow(Start.AddMinutes(minutes));
            await round.Runs.StepAsync(default);
        }
        var run = Assert.Single(await round.List());
        Assert.NotEqual(JsonValueKind.Null, run.GetProperty("finishedAtUtc").ValueKind);
        Assert.All(run.GetProperty("members").EnumerateArray(), member => Assert.Equal(("failed", "no-host"),
            (member.GetProperty("state").GetString(), member.GetProperty("reason").GetString())));
        Assert.All(await round.Day(), member => Assert.Equal(("failed", "no-host"),
            (member.GetProperty("state").GetString(), member.GetProperty("reason").GetString())));
        // A host that comes back later finds nothing to start.
        At(Start.AddMinutes(41));
        Assert.Null(await round.TryClaim());
        Assert.DoesNotContain(round.Sessions(), session => session.ClaimedAtUtc is not null);
    }

    [Fact]
    public async Task A_refused_answer_is_corrected_once_and_a_failed_second_run_keeps_the_text()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        var lease = await round.Claim();
        Assert.Equal((false, "response-schema-invalid"), await round.TryComplete(lease, Answer("12 Fehler sind offen.")));
        Assert.Contains("say", round.Occurrences.RetryDetail(round.Completion(lease, Answer("12 Fehler sind offen."))));
        await round.Complete(lease, Answer("{f:bugs.open} Fehler sind offen."));
        At(Start.AddMinutes(1));
        await round.Runs.StepAsync(default);
        Assert.Equal(["written"], await round.States());

        // The second run is refused twice.
        var runId = (await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs", new { scope = "all" }))).GetProperty("runId").GetString();
        await Refused(round, new { scope = "all" }, HttpStatusCode.Conflict, "run-active", body => Assert.Equal(runId, body.GetProperty("runId").GetString()));
        await round.Runs.StepAsync(default);
        var second = await round.Claim();
        Assert.Equal(RoundOccurrence.Manual, round.Sessions().Single(session => session.Key == second.Key).WakeCause);
        Assert.False((await round.TryComplete(second, Answer("12 Fehler."))).Accepted);
        Assert.False((await round.TryComplete(second, Answer("13 Fehler."))).Accepted);
        At(Start.AddMinutes(2));
        await round.Runs.StepAsync(default);

        var newest = (await round.List())[0];
        Assert.Equal((runId, "person", "first.owner"), (newest.GetProperty("id").GetString(),
            newest.GetProperty("startedBy").GetProperty("kind").GetString(), newest.GetProperty("startedBy").GetProperty("name").GetString()));
        var member = Assert.Single(newest.GetProperty("members").EnumerateArray());
        Assert.Equal(("failed", RoundOccurrence.TextRefused), (member.GetProperty("state").GetString(), member.GetProperty("reason").GetString()));
        Assert.Equal("{f:bugs.open} Fehler sind offen.", Assert.Single(await round.Day()).GetProperty("text").GetProperty("say").GetString());
    }

    [Fact]
    public async Task A_text_refused_twice_is_never_stored()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        var lease = await round.Claim();
        Assert.False((await round.TryComplete(lease, Answer("<b>Fehler</b>"))).Accepted);
        Assert.False((await round.TryComplete(lease, Answer("<b>Fehler</b>"))).Accepted);
        await round.Runs.StepAsync(default);
        var member = Assert.Single(await round.Day());
        Assert.Equal(("failed", RoundOccurrence.TextRefused, JsonValueKind.Null), (member.GetProperty("state").GetString(),
            member.GetProperty("reason").GetString(), member.GetProperty("text").ValueKind));

        // The failure ends the wait of the chief of staff, whose grounds name it.
        Assert.Contains("{\"roleId\":\"quality-lead\",\"state\":\"failed\"", (await round.Claim()).Prompt);
    }

    [Fact]
    public async Task The_next_schedule_skips_only_the_member_with_too_few_weekly_tokens()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round, 489_000);
        await NobodyObjects(round);

        At(Start.AddDays(1));
        await round.Runs.StepAsync(default);
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles ist ruhig."));
        await round.Runs.StepAsync(default);
        // The Owner session from the previous day has expired.
        using var today = round with { Owner = await OwnerClientAsync(factory) };
        var members = (await today.List())[0].GetProperty("members");
        var absent = members.EnumerateArray().Single(member => member.GetProperty("roleId").GetString() == "chief-of-staff");
        Assert.Equal("weekly-budget-used-up", absent.GetProperty("reason").GetString());
        Assert.Equal("failed", absent.GetProperty("state").GetString());
        Assert.Contains(members.EnumerateArray(), member => member.GetProperty("state").GetString() == "written");
    }

    [Fact]
    public async Task The_chief_can_repeat_a_lone_report_at_the_exact_weekly_balance()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles ist ruhig."), 486_300);
        await round.Runs.StepAsync(default);

        var plan = await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs/plan", new { scope = "all" }));
        Assert.Equal(13_500L, plan.GetProperty("tokensLeft").GetInt64());
        Assert.Equal(13_500L, plan.GetProperty("estimatedTokens").GetInt64());
        Assert.False(plan.GetProperty("requiresConfirmation").GetBoolean());
        await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs", new { scope = "all" }));
    }

    [Fact]
    public async Task The_chief_can_object_to_another_members_earlier_report_of_the_day()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round);
        await NobodyObjects(round);

        var request = new { scope = "members", instanceIds = new[] { round.Member("chief-of-staff") } };
        var plan = await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs/plan", request));
        Assert.Equal(17_000L, plan.GetProperty("estimatedTokens").GetInt64());
        var all = await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs/plan", new { scope = "all" }));
        Assert.Equal(37_500L, all.GetProperty("estimatedTokens").GetInt64());
        var quality = all.GetProperty("memberBudgets").EnumerateArray().Single(row => row.GetProperty("roleId").GetString() == "quality-lead");
        Assert.Equal(20_500L, quality.GetProperty("estimatedTokens").GetInt64());
    }

    [Fact]
    public async Task A_manual_run_needs_confirmation_and_charges_the_member_even_when_confirmed()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles ist ruhig."), 599_000);
        await round.Runs.StepAsync(default);
        At(Start.AddMinutes(5));

        var plan = await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs/plan", new { scope = "all" }));
        Assert.Equal((13_500L, 800L), (plan.GetProperty("estimatedTokens").GetInt64(), plan.GetProperty("tokensLeft").GetInt64()));
        Assert.True(plan.GetProperty("requiresConfirmation").GetBoolean());
        var balance = plan.GetProperty("memberBudgets")[0];
        Assert.Equal(round.Member("quality-lead"), balance.GetProperty("instanceId").GetString());
        Assert.Equal(800L, balance.GetProperty("tokensLeft").GetInt64());
        Assert.Equal([round.Member("quality-lead")], plan.GetProperty("instanceIds").EnumerateArray().Select(id => id.GetString()));
        await Refused(round, new { scope = "all" }, HttpStatusCode.Conflict, "over-limit",
            body => Assert.Equal((13_500L, 800L), (body.GetProperty("estimatedTokens").GetInt64(), body.GetProperty("tokensLeft").GetInt64())));
        Assert.Single(await round.List());

        // Allowed once, the run starts; its session is a new one of the same day.
        await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs", new { scope = "all", allowOverLimit = true }));
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles bleibt ruhig."));
        await round.Runs.StepAsync(default);
        Assert.Equal("Alles bleibt ruhig.", Assert.Single(await round.Day()).GetProperty("text").GetProperty("say").GetString());
        var settings = await ReadOk(round.Owner.GetAsync(round.Url + "/settings"));
        Assert.Equal(600_400L, (await round.Allowances()).GetProperty(round.Member("quality-lead")).GetProperty("usedTokens").GetInt64());
        Assert.Equal((0L, Start.AddDays(1)), (settings.GetProperty("memberBudgets")[0].GetProperty("tokensLeft").GetInt64(), settings.GetProperty("nextRunUtc").GetDateTime()));
    }

    [Fact]
    public async Task Changed_selects_the_members_with_news_and_the_chief_who_reads_them()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        async Task<string?[]> Plan() => (await ReadOk(round.Owner.PostAsJsonAsync(round.Url + "/runs/plan", new { scope = "changed" })))
            .GetProperty("instanceIds").EnumerateArray().Select(id => id.GetString()).ToArray();
        At(Start);
        Assert.Equal([round.Member("chief-of-staff"), round.Member("quality-lead")], await Plan());
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles ist ruhig."));
        At(Start.AddMinutes(1));
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("Alles ist ruhig."));
        await round.Runs.StepAsync(default);
        await NobodyObjects(round);

        Assert.Empty(await Plan());
        await Refused(round, new { scope = "changed" }, HttpStatusCode.Conflict, "nothing-to-run");
        await Refused(round, new { scope = "members", instanceIds = new[] { "nobody" } }, HttpStatusCode.BadRequest, "unknown-member");
        await Refused(round, new { scope = "some" }, HttpStatusCode.BadRequest, "invalid-scope");
    }

    [Fact]
    public async Task An_objection_with_a_source_is_stored_in_the_text_of_its_member()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round);
        var before = await Texts(round);
        Assert.Equal(2, round.Sessions().Count(IsObjection));
        Assert.Equal(JsonValueKind.Null, (await round.List())[0].GetProperty("finishedAtUtc").ValueKind);

        foreach (var _ in new[] { 1, 2 })
        {
            var lease = await round.Claim();
            var quality = round.Sessions().Single(row => row.Key == lease.Key).InstanceId == round.Member("quality-lead");
            Assert.Contains("\"instanceId\":\"" + round.Member(quality ? "chief-of-staff" : "quality-lead") + "\"", lease.Prompt);
            Assert.DoesNotContain("\"instanceId\":\"" + round.Member(quality ? "quality-lead" : "chief-of-staff") + "\"", lease.Prompt);
            await round.Complete(lease, quality ? Objection(round.Member("chief-of-staff"), "{f:bugs.open} Fehler fehlen in deinem Text.", "bugs") : None);
            await round.Runs.StepAsync(default);
        }

        var run = (await round.List())[0];
        Assert.NotEqual(JsonValueKind.Null, run.GetProperty("finishedAtUtc").ValueKind);
        Assert.Equal((4 * 1_200L, "raised"), (run.GetProperty("tokens").GetInt64(), run.GetProperty("objections").GetProperty("state").GetString()));
        Assert.Equal(["none", "objected"], Outcomes(run).Order());
        var stored = (await round.Day()).Single(member => member.GetProperty("roleId").GetString() == "quality-lead").GetProperty("text").GetProperty("objection");
        Assert.Equal((round.Member("chief-of-staff"), "bugs", "bugs.open"), (stored.GetProperty("toInstanceId").GetString(),
            stored.GetProperty("sources")[0].GetProperty("ref").GetString(), stored.GetProperty("facts")[0].GetProperty("id").GetString()));
        Assert.Equal(before, await Texts(round));
        Assert.Equal("raised", await round.Objections("state"));
    }

    [Fact]
    public async Task When_nobody_objects_the_quality_lead_looks_once_more_and_none_is_stored()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round);
        Assert.Null(await round.Objections("state"));
        foreach (var _ in new[] { 1, 2 })
        {
            await round.Complete(await round.Claim(), None);
            await round.Runs.StepAsync(default);
        }
        Assert.Null(await round.Objections("state"));
        await round.Runs.StepAsync(default);
        var proof = await round.Claim();
        Assert.Equal((round.Member("quality-lead"), RoundSteps.Proof), (round.Sessions().Single(row => row.Key == proof.Key).InstanceId,
            RoundOccurrence.Target(round.Sessions().Single(row => row.Key == proof.Key))!.Step));
        Assert.Contains("weakest proof", proof.Prompt);
        await round.Complete(proof, None);
        await round.Runs.StepAsync(default);
        Assert.Equal("none", await round.Objections("state"));
        Assert.Equal(["none", "none", "none"], Outcomes((await round.List())[0]));
        Assert.Null(await round.TryClaim());
    }

    [Fact]
    public async Task A_refused_objection_fails_its_session_and_leaves_the_texts_unchanged()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round);
        var before = await Texts(round);
        foreach (var _ in new[] { 1, 2 })
        {
            var lease = await round.Claim();
            var self = round.Sessions().Single(row => row.Key == lease.Key).InstanceId!;
            var other = round.Members.Values.Single(id => id != self);
            var (wrong, field) = self == round.Member("quality-lead") ? (Objection(other, "Der Beleg fehlt."), "objection.sources")
                : (Objection(self, "Der Beleg fehlt.", "questions"), "objection.toInstanceId");
            Assert.Equal((false, "response-schema-invalid"), await round.TryComplete(lease, wrong));
            Assert.Contains(field, round.Occurrences.RetryDetail(round.Completion(lease, wrong)));
            Assert.False((await round.TryComplete(lease, wrong)).Accepted);
            await round.Runs.StepAsync(default);
        }
        // Nobody could answer, so there is no second look, and the round does not claim that nobody objects.
        Assert.Equal(("failed", RoundOccurrence.ObjectionRefused), (await round.Objections("state"), await round.Objections("reason")));
        Assert.Equal(["failed", "failed"], Outcomes((await round.List())[0]));
        Assert.All(await round.Day(), member => Assert.Equal(("written", JsonValueKind.Null),
            (member.GetProperty("state").GetString(), member.GetProperty("text").GetProperty("objection").ValueKind)));
        Assert.Equal(before, await Texts(round));
    }

    [Fact]
    public async Task Without_time_nobody_is_asked_and_the_reason_is_stored()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round, minutes: 35);
        const string reason = RoundOccurrence.TimeOver;
        Assert.Equal(("skipped", reason), (await round.Objections("state"), await round.Objections("reason")));
        Assert.DoesNotContain(round.Sessions(), IsObjection);
        Assert.NotEqual(JsonValueKind.Null, (await round.List())[0].GetProperty("finishedAtUtc").ValueKind);
    }

    [Fact]
    public async Task An_objection_that_no_host_started_in_time_ends_before_the_round_is_due()
    {
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead", "chief-of-staff");
        await WriteTexts(round, minutes: 20);
        Clock.SetUtcNow(Start.AddMinutes(34));
        await round.Runs.StepAsync(default);
        Assert.Equal(("failed", RoundOccurrence.TimeOver), (await round.Objections("state"), await round.Objections("reason")));
        At(Start.AddMinutes(35));
        Assert.Null(await round.TryClaim());
    }

    [Fact]
    public async Task A_restart_continues_the_run_and_does_not_start_a_second_session()
    {
        RoundHost round;
        using (var factory = BuildFactory())
        {
            round = await RoundAsync(factory, "quality-lead");
            await round.Put(new { enabled = true, days = "working", start = "07:00" });
            At(Start);
            await round.Runs.StepAsync(default);
            round.Dispose();
            _present = null;
        }
        using var restarted = BuildFactory(bootstrapOwner: false);
        Clock.SetUtcNow(Start.AddMinutes(2));
        using var again = round with { Factory = restarted, Owner = await OwnerClientAsync(restarted) };
        // The grounds are in memory only, so a claim before the first step waits for them.
        Assert.Null(await again.TryClaim());
        await again.Runs.StepAsync(default);
        await again.Complete(await again.Claim(), Answer("Alles ist ruhig."));
        await again.Runs.StepAsync(default);
        Assert.Equal(["written"], await again.States());
        Assert.Single(again.Sessions());
    }

    [Fact]
    public async Task Only_the_owner_uses_the_routes_of_the_round()
    {
        foreach (var (method, route) in new[] { ("GET", "settings"), ("PUT", "settings"), ("GET", "runs"), ("POST", "runs"), ("POST", "runs/plan"), ("GET", "skills") })
            Assert.Equal(IamPermissions.WorkspaceAdminister, RoutePermissionCatalog.Resolve(method, "/api/projects/{}/morning-round/" + route)?.Permission);
        using var factory = BuildFactory();
        using var round = await RoundAsync(factory, "quality-lead");
        var skills = (await ReadOk(round.Owner.GetAsync(round.Url + "/skills"))).EnumerateArray().ToArray();
        Assert.Equal(["morning-round", "decision-briefing", "release-report", "host-report", "quality-report", "review-queue-report", "quota-report"],
            skills.Select(skill => skill.GetProperty("name").GetString()));
        Assert.Equal((JsonValueKind.Null, "prompts/runtime/morning-round/morning-round.md"),
            (skills[0].GetProperty("roleId").ValueKind, skills[0].GetProperty("path").GetString()));
        Assert.All(skills, skill => Assert.True(skill.GetProperty("rules").GetArrayLength() > 0 && skill.GetProperty("sentence").GetString()!.Length > 0));
        using (var wrong = await round.Owner.PutAsJsonAsync(round.Url + "/settings", new { enabled = true, days = "all", start = "09:00" }))
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        using (var unknown = await round.Owner.GetAsync("/api/projects/nowhere/morning-round/runs"))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = store.InviteUser(new InviteUserRequest("operator.person", "Operator", StudioRoles.Operator, [round.Project.Id]));
        var person = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        foreach (var route in new[] { "settings", "runs", "skills" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, round.Url + "/" + route);
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={person.SessionToken}");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    private const string None = """{"objection":null}""";

    private static string Objection(string to, string text, params string[] figures) => JsonSerializer.Serialize(new
        { objection = new { toInstanceId = to, text, sources = figures.Select(figure => new { kind = "figure", @ref = figure }) } }, Web);

    private static bool IsObjection(TeamMemberOccurrenceReceipt row) => RoundOccurrence.Target(row)?.Step is not null;

    private static string?[] Outcomes(JsonElement run) => run.GetProperty("objectionSessions").EnumerateArray()
        .Select(session => session.GetProperty("state").GetString()).ToArray();

    /// <summary>Writes the texts of the quality lead and the chief of staff; the step after them decides about the objections.</summary>
    private async Task WriteTexts(RoundHost round, long input = 1_000, int minutes = 2)
    {
        await round.Put(new { enabled = true, days = "working", start = "07:00" });
        At(Start);
        await round.Runs.StepAsync(default);
        await round.Complete(await round.Claim(), Answer("{f:bugs.open} Fehler sind offen."));
        At(Start.AddMinutes(1));
        await round.Runs.StepAsync(default);
        var briefing = await round.Claim();
        await round.Complete(briefing, Answer("{f:questions.open} Fragen warten."), input);
        At(Start.AddMinutes(minutes));
        await round.Runs.StepAsync(default);
        await round.Runs.StepAsync(default);
    }

    /// <summary>The words of the stored texts, without the objections.</summary>
    private static async Task<string[]> Texts(RoundHost round) => (await round.Day()).Select(member => string.Join('|',
        member.GetProperty("text").EnumerateObject().Where(field => field.Name != "objection").Select(field => field.Value.GetRawText()))).ToArray();

    private static async Task NobodyObjects(RoundHost round)
    {
        await round.Runs.StepAsync(default);
        for (var session = 0; session < 3; session++)
        {
            await round.Complete(await round.Claim(), None);
            await round.Runs.StepAsync(default);
            await round.Runs.StepAsync(default);
        }
    }

    private static async Task Refused(RoundHost round, object request, HttpStatusCode status, string code, Action<JsonElement>? check = null)
    {
        using var response = await round.Owner.PostAsJsonAsync(round.Url + "/runs", request);
        var body = await Body(response);
        Assert.Equal((status, code), (response.StatusCode, body.GetProperty("errorCode").GetString()));
        check?.Invoke(body);
    }

    private static string Answer(string say) => JsonSerializer.Serialize(new
    {
        greeting = "Guten Morgen.", bubble = "Der Stand ist klar.", say, mark = "unknown", details = Array.Empty<string>(), sources = Array.Empty<object>(),
        questions = new[] { "Was ist neu?", "Was kommt als Nächstes?" }.Select(question => new { question, answer = "Das weiß ich nicht.", mark = "unknown", sources = Array.Empty<object>() }),
        report = new { title = "Der Morgen", parts = new { happened = "Es blieb ruhig.", reason = "Niemand hat etwas geändert.", next = "Ich schaue weiter.", unknown = "Nichts ist offen." } },
        spoken = new[] { "Guten Morgen." },
    }, Web);

    /// <summary>Moves the clock and keeps the host present with one free slot.</summary>
    private void At(DateTime time)
    {
        Clock.SetUtcNow(time);
        _present?.Invoke();
    }

    private Action? _present;

    private async Task<RoundHost> RoundAsync(WebApplicationFactory<Program> factory, params string[] roles)
    {
        var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        factory.Services.GetRequiredService<WorkspaceSettingsService>().SetUsageCalendar(project.WorkspaceId, "Europe/Berlin", DayOfWeek.Monday);
        var members = new Dictionary<string, string>();
        foreach (var role in roles)
            members[role] = (await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
                new(role, role == RoundTeam.ChiefOfStaff ? new(TeamMemberPlaces.Workspace, project.WorkspaceId) : new(TeamMemberPlaces.Project, project.Id)))).InstanceId!;
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        _runnerId = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("round-runner", [RunnerScopes.Claim], null, null)).Code).Runner.Id;
        return new(this, factory, owner, project, members);
    }

    private void Advertise(IServiceProvider services)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(_runnerId, "round-runner");
        clients.RecordRunnerActivity(_runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(_runnerId, new RegisterRunnerRequest("round-runner", "host-a", RunnerInstance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        AdvertisedCapabilityDto Accepts(string cli, string model) => new(CapabilityProtocol.ModelAcceptance(cli, model),
            "model-acceptance", "ready", CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1);
        registry.AdvertiseCapabilities(_runnerId, new CapabilityAdvertisementRequest(_runnerId, RunnerInstance, CapabilityProtocol.CurrentSchemaVersion,
            now, 180, ++_advertised,
            [
                new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                Accepts(CliTypes.Codex, CodexCliRelease.Gpt62Astra), Accepts(CliTypes.Codex, CodexCliRelease.Gpt62Sol),
                new(CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
                Accepts(CliTypes.Claude, "claude-sonnet-5-5"), Accepts(CliTypes.Claude, ClaudeCliRelease.Haiku55),
            ]));
        foreach (var (cli, account) in new[] { (CliTypes.Claude, 'a'), (CliTypes.Codex, 'b') })
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(cli, new string(account, 64), "host-a", now,
                "2.1.293", "Max", [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));
    }

    private sealed record RoundHost(RoundOccurrenceRunTests Test, WebApplicationFactory<Program> Factory, HttpClient Owner, ProjectRecord Project,
        IReadOnlyDictionary<string, string> Members) : IDisposable
    {
        internal string Url => $"/api/projects/{Project.Id}/morning-round";
        internal MorningRoundRuns Runs { get { Test._present = () => Test.Advertise(Factory.Services); return Factory.Services.GetRequiredService<MorningRoundRuns>(); } }
        internal TeamMemberOccurrenceService Occurrences => Factory.Services.GetRequiredService<TeamMemberOccurrenceService>();
        private DateTime Now => Test.Clock.GetUtcNow().UtcDateTime;

        internal string Member(string role) => Members[role];

        internal IReadOnlyList<TeamMemberOccurrenceReceipt> Sessions() => Factory.Services.GetRequiredService<TeamMemberSchedulingService>()
            .Receipts(Project.WorkspaceId).Where(row => RoundOccurrence.IsRound(row.WakeCause)).ToArray();

        internal async Task Put(object settings)
        {
            Test._present = () => Test.Advertise(Factory.Services);
            await ReadOk(Owner.PutAsJsonAsync(Url + "/settings", settings));
        }

        internal Task<TeamMemberLeaseV1?> TryClaim()
        {
            Test.Advertise(Factory.Services);
            return Occurrences.ClaimAsync(new(Test._runnerId, RunnerInstance, SlotAvailable: true, RoutedProviderSupported: true), Now, default,
                Factory.Services.GetRequiredService<TeamMemberSweepCoordinator>());
        }

        internal async Task<TeamMemberLeaseV1> Claim()
        {
            var lease = await TryClaim();
            Assert.True(lease is not null, JsonSerializer.Serialize(Sessions(), Web));
            return lease!;
        }

        internal TeamMemberLeaseCompletion Completion(TeamMemberLeaseV1 lease, string answer, long input = 1_000)
            => new(Test._runnerId, Project.WorkspaceId, lease.Key, lease.ClaimToken, true, answer, input, 200, "model");

        internal Task<(bool Accepted, string? Error)> TryComplete(TeamMemberLeaseV1 lease, string answer, long input = 1_000)
            => Occurrences.CompleteAsync(Completion(lease, answer, input), Now, default);

        internal async Task Complete(TeamMemberLeaseV1 lease, string answer, long input = 1_000)
        {
            var completion = Completion(lease, answer, input);
            var done = await Occurrences.CompleteAsync(completion, Now, default);
            Assert.True(done.Accepted, done.Error + " " + Occurrences.RetryDetail(completion));
            Assert.Equal((true, null), await Occurrences.CompleteAsync(completion, Now, default));
        }

        internal async Task<JsonElement[]> List() => (await ReadOk(Owner.GetAsync(Url + "/runs"))).EnumerateArray().ToArray();

        internal async Task<string?[]> States() => (await List())[0].GetProperty("members").EnumerateArray()
            .Select(member => member.GetProperty("state").GetString()).ToArray();

        /// <summary>The stored states of the staffed members.</summary>
        internal async Task<JsonElement[]> Day() => (await ReadOk(Owner.GetAsync($"{Url}?date={Tuesday:yyyy-MM-dd}")))
            .GetProperty("members").EnumerateArray().Where(member => member.GetProperty("state").GetString() != "not-staffed").ToArray();

        /// <summary>A field of what asking for objections led to, as the round of the day answers it.</summary>
        internal async Task<string?> Objections(string field)
            => (await ReadOk(Owner.GetAsync($"{Url}?date={Tuesday:yyyy-MM-dd}"))).TryGetProperty("objections", out var objections)
                ? objections.GetProperty(field).GetString() : null;

        /// <summary>The weekly figures of each member as the budget route shows them.</summary>
        internal async Task<JsonElement> Allowances() => (await ReadOk(Owner.GetAsync($"/api/workspaces/{Project.WorkspaceId}/team-members/budget")))
            .GetProperty("instances");

        public void Dispose() => Owner.Dispose();
    }
}
