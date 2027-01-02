using System.Net.Http.Json;
using AgentStudio.Cli;
using AgentStudio.Prompts;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Run = AgentStudio.Tests.CardShortVersionWorkerTests.Run;

namespace AgentStudio.Tests;

/// <summary>AGT-5865: when the worker writes the short brief of a card, and what the Brief tab reads.</summary>
public sealed class ShortBriefWorkerTests(TaskMutationServiceTests.Host host) : IClassFixture<TaskMutationServiceTests.Host>
{
    private const string Plain = "## Goal\n\nPeople read the brief faster.\n\n## Do\n\n1. Show a short form.\n\n"
        + "## Not in this card\n\nNone.\n\n## Acceptance\n\n- The tab opens in the short form.\n";
    private const string ForModel = "## Goal\n\nPeople read it.\n\n## Do\n\n1. Change `prompt.md`.\n\n## Acceptance\n\n- It opens.\n- It closes.\n";

    [Fact]
    public async Task A_simple_brief_is_stored_without_a_call()
    {
        var card = CreateCard(Plain);
        await using var run = await Run.StartAsync(host, Answer);
        await run.Clock.NextPauseAsync();

        var view = View(card, run);
        Assert.Equal("brief", view.Brief!.Source);
        Assert.Equal(["Show a short form."], view.Brief.Built);
        Assert.DoesNotContain(BriefCalls(run), call => call.JobId == card.Id);
        Assert.DoesNotContain("shortBrief", File.ReadAllText(Path.Combine(card.FolderPath, "task.json")));
    }

    [Fact]
    public async Task Readers_of_another_language_get_the_text_of_the_model()
    {
        var card = CreateCard(Plain);
        await using var run = await Run.StartAsync(host, Answer, language: "Italian");
        await run.Clock.NextPauseAsync();
        Assert.Equal(("model", "Italian"), (View(card, run).Brief!.Source, View(card, run).Brief!.Language));
    }

    [Fact]
    public async Task A_changed_brief_shows_the_note_until_the_worker_wrote_the_new_version()
    {
        var card = CreateCard(ForModel);
        await using var run = await Run.StartAsync(host, Answer);
        var pause = await run.Clock.NextPauseAsync();
        Assert.Equal(["It opens", "It closes"], View(card, run).Brief!.Accepted);

        Assert.True(host.Mutations.UpdateJobFile(card.Id, "prompt.md", ForModel + "- It stays.\n", host.WatchPath));
        Assert.Equal((null, true), (View(card, run).Brief, View(card, run).Changed));

        run.Clock.Advance(pause);
        await run.Clock.NextPauseAsync();
        Assert.Equal(["It opens", "It closes", "It stays"], View(card, run).Brief!.Accepted);
        Assert.False(View(card, run).Changed);
        // A round the platform appends is not a change of the brief.
        host.Mutations.AppendContinuationNote(card.Id, "Fix the finding.", host.WatchPath);
        Assert.NotNull(View(card, run).Brief);
    }

    [Fact]
    public async Task A_refused_answer_keeps_the_stored_version_and_ends_after_three_tries()
    {
        var card = CreateCard(ForModel);
        var refuse = false;
        await using var run = await Run.StartAsync(host, (request, call) => IsBrief(request) && refuse
            ? ScriptedOneShot.Answer(true, Reply("Only one")) : Answer(request, call));
        var pause = await run.Clock.NextPauseAsync();
        var file = Path.Combine(card.FolderPath, ShortBrief.FileName);
        var stored = File.ReadAllText(file);

        refuse = true;
        Assert.True(host.Mutations.UpdateJobFile(card.Id, "prompt.md", ForModel + "- It stays.\n", host.WatchPath));
        var before = BriefCalls(run).Count(call => call.JobId == card.Id);
        for (var round = 0; round < 5; round++)
        {
            run.Clock.Advance(pause);
            pause = await run.Clock.NextPauseAsync();
        }

        Assert.Equal(stored, File.ReadAllText(file));
        Assert.Equal(ShortBriefRequests.Tries, BriefCalls(run).Count(call => call.JobId == card.Id) - before);
        Assert.Contains("3 conditions", BriefCalls(run).Last(call => call.JobId == card.Id).Prompt);
        Assert.True(View(card, run).GaveUp);
    }

    [Fact]
    public async Task Two_open_pages_of_a_finished_card_share_one_call()
    {
        var card = CreateCard(ForModel, TaskStates.Archive);
        await using var run = await Run.StartAsync(host, Answer);
        await run.Clock.NextPauseAsync();
        Assert.DoesNotContain(BriefCalls(run), call => call.JobId == card.Id);
        Assert.True(View(card, run).CanRequest);

        run.Requests.Add(card);
        run.Requests.Add(card);
        await WaitUntil(() => View(card, run).Brief is not null && !run.Requests.IsWaiting(card.TaskKey));
        run.Requests.Add(card);
        await WaitUntil(() => !run.Requests.IsWaiting(card.TaskKey));
        Assert.Single(BriefCalls(run), call => call.JobId == card.Id);
        Assert.False(View(card, run).CanRequest);
    }

    [Fact]
    public async Task The_routes_answer_the_state_and_take_one_request_for_a_finished_card()
    {
        var open = CreateCard(ForModel);
        var finished = CreateCard(ForModel, TaskStates.Archive);
        var requests = host.Services.GetRequiredService<ShortBriefRequests>();
        using var client = host.CreateClient();

        // No worker runs on this host, so nobody would serve a request.
        Assert.False((await Post(finished)).Waiting);
        requests.Served = true;
        Assert.False((await Post(open)).Waiting);
        Assert.True((await Post(finished)).Waiting);
        Assert.True((await Post(finished)).Waiting);
        Assert.Equal(finished.Id, Assert.Single(requests.Waiting).Id);
        var read = await client.GetFromJsonAsync<ShortBriefResponse>(host.Route(finished, "short-brief"));
        Assert.Equal(new ShortBriefResponse(null, false, true, false, false), read);

        var unknown = host.Route(finished, "short-brief").Replace(finished.Id, "no-such-card");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync(unknown)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PostAsync(unknown, null)).StatusCode);
        Assert.Single(requests.Waiting);

        async Task<ShortBriefResponse> Post(TaskInfo card)
        {
            using var response = await client.PostAsync(host.Route(card, "short-brief"), null);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ShortBriefResponse>())!;
        }
    }

    [Fact]
    public void An_unreadable_file_reads_as_absent()
    {
        var card = CreateCard(ForModel);
        File.WriteAllText(Path.Combine(card.FolderPath, ShortBrief.FileName), "{\"goal\":");
        Assert.Null(ShortBrief.Read(card.FolderPath));
    }

    private const string Version = "{\"shortVersion\":\"People can read the card.\",\"cannotSummarize\":false}";

    /// <summary>Answers a short brief with the conditions the request names.</summary>
    private static CliOneShotResult Answer(CliOneShotRequest request, int call)
    {
        if (!IsBrief(request)) return ScriptedOneShot.Answer(true, Version);
        using var material = System.Text.Json.JsonDocument.Parse(JsonReplyExtractor.ExtractJsonObject(request.Prompt)!);
        return ScriptedOneShot.Answer(true, Reply(material.RootElement.GetProperty("conditions").EnumerateArray()
            .Select(condition => condition.GetString()!.TrimEnd('.')).ToArray()));
    }

    private static string Reply(params string[] accepted) => System.Text.Json.JsonSerializer.Serialize(new
    { goal = "People read it.", built = new[] { "A short form" }, accepted, leftOut = Array.Empty<object>(), cannotSummarize = false });

    private static bool IsBrief(CliOneShotRequest request) => request.TemplateRef == RuntimePromptService.CardShortBrief;
    private static List<CliOneShotRequest> BriefCalls(Run run) => run.Model.Requests.Where(IsBrief).ToList();
    private ShortBriefResponse View(TaskInfo card, Run run) => ShortBriefEndpoints.Respond(Find(card), run.Requests);
    private TaskInfo Find(TaskInfo card) => host.Services.GetRequiredService<TaskScannerService>().FindJob(card.Id, host.WatchPath)!;

    private TaskInfo CreateCard(string brief, string state = TaskStates.Backlog)
    {
        var card = host.CreateCard();
        File.WriteAllText(Path.Combine(card.FolderPath, "prompt.md"), brief);
        if (state != card.State)
        {
            var moved = host.Services.GetRequiredService<TaskStateMachine>().MoveJob(card.Id, state, host.WatchPath);
            Assert.True(moved.Status == MoveJobStatus.Success, moved.ToString());
        }
        card = host.Services.GetRequiredService<TaskScannerService>().FindCurrentJob(card.Id, host.WatchPath)!;
        Assert.Equal(state, card.State);
        return card;
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var attempt = 0; attempt < 400 && !done(); attempt++) await Task.Delay(25);
        Assert.True(done());
    }
}
