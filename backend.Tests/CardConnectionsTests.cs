using System.Net;
using System.Text.Json;
using AgentStudio.Integration;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5868: the read of the cards connected with one card.</summary>
public sealed class CardConnectionsTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-connections-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, "jobs");
    private string Secret => Path.Combine(_root, "secret");

    public CardConnectionsTests()
    {
        Directory.CreateDirectory(Jobs);
        Directory.CreateDirectory(Secret);
    }

    // ---- The read ------------------------------------------------------------

    [Fact]
    public async Task Each_kind_of_connection_is_read_once_with_key_title_and_lane()
    {
        var card = Seed("AGT-20", TaskStates.HumanReview, references: new
        {
            dependsOn = new[] { "AGT-1", "AGT-999" }, relatedTo = new[] { "AGT-4", "AGT-1" }, followUpOf = new[] { "AGT-5" },
        });
        Seed("AGT-1", TaskStates.Archive);
        Seed("AGT-2", TaskStates.Ready, references: new { dependsOn = new[] { "AGT-20" } });
        Seed("AGT-3", TaskStates.Backlog, references: new { blockedBy = new[] { "AGT-20" }, relatedTo = new[] { "AGT-20" } });
        Seed("AGT-4", TaskStates.Completed);
        Seed("AGT-5", TaskStates.Completed, references: new { raisedFollowUps = new[] { "AGT-20" } });
        var repair = Seed("AGT-21", TaskStates.Completed, rows: [Row(11, TimelineEventKinds.IntegrationSucceeded)],
            source: IntegrationConflictOwnership.SourceFor(card, "develop"));
        IntegrationConflictOwnership.LinkRepair(repair, card);
        IntegrationConflictOwnership.WriteQuarantine(card, new QuarantinedIntegrationDelivery(1, "repair-recorded",
            new ReviewSubjectRecord { TaskKey = card.TaskKey, RunAttemptId = "run-1", AttemptChainId = "chain-1", ResultSha = Sha('b'),
                ImmutableResultRef = "refs/heads/results/original" },
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with { PreviousIntegrationSha = Sha('c') },
            "develop", ["src/a.cs"], repair.Id, repair.CreationSource!, null));
        await using var factory = Factory();

        var data = await Read(factory, "AGT-20");

        Assert.Equal(["AGT-1|Card AGT-1|7-archive", "AGT-999||"], Cards(data, "neededFirst"));
        Assert.Equal(["AGT-2|Card AGT-2|2-ready"], Cards(data, "buildsOn"));
        Assert.Equal(["AGT-21|Card AGT-21|6-completed"], Cards(data, "repairs"));
        Assert.True(data.GetProperty("repairs")[0].GetProperty("broughtDelivery").GetBoolean());
        Assert.Equal(["AGT-5 followUpOf", "AGT-3 blocks", "AGT-4 related"],
            data.GetProperty("others").EnumerateArray().Select(item => $"{Text(item, "key")} {Text(item, "relation")}"));
        Assert.Equal(0, data.GetProperty("hidden").GetInt32());

        // The repair card names the card it repairs.
        var other = Assert.Single((await Read(factory, "AGT-21")).GetProperty("others").EnumerateArray());
        Assert.Equal("AGT-20 repairOf", $"{Text(other, "key")} {Text(other, "relation")}");
    }

    [Fact]
    public async Task The_read_names_the_branch_and_the_concept_of_the_card()
    {
        Seed("AGT-20", TaskStates.Archive, merged: 3, dossier: new { path = "docs/plan/index.html", implementationIndex = 1 });
        await using var factory = Factory();
        var data = await Read(factory, "AGT-20");
        Assert.Equal("task/AGT-20", Text(data, "branch"));
        Assert.Equal("docs/plan/index.html", Text(data.GetProperty("dossier"), "path"));
    }

    [Fact]
    public async Task A_card_without_any_connection_has_empty_lists()
    {
        Seed("AGT-20", TaskStates.Backlog);
        await using var factory = Factory();
        var data = await Read(factory, "AGT-20");
        foreach (var list in new[] { "neededFirst", "buildsOn", "repairs", "others", "subCards" })
            Assert.Empty(data.GetProperty(list).EnumerateArray());
        var same = data.GetProperty("sameFiles");
        Assert.Empty(same.GetProperty("cards").EnumerateArray());
        Assert.Equal("time", Text(same, "rule"));
        Assert.Equal("not-started", Text(same, "gap"));
        Assert.Equal("develop", Text(data, "integrationBranch"));
        Assert.Equal(JsonValueKind.Null, data.GetProperty("branch").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("dossier").ValueKind);
        Assert.NotEqual(default, data.GetProperty("createdAt").GetDateTime());
    }

    [Fact]
    public async Task A_card_the_person_may_not_read_is_left_out_and_counted_once()
    {
        Seed("AGT-20", TaskStates.Ready, references: new { dependsOn = new[] { "AGT-1", "SEC-1" }, relatedTo = new[] { "SEC-1" } });
        Seed("AGT-1", TaskStates.Ready);
        Seed("SEC-1", TaskStates.Ready, folder: Secret);
        Seed("SEC-2", TaskStates.Ready, references: new { dependsOn = new[] { "AGT-20" } }, folder: Secret);
        await using var factory = Factory();

        var all = await Read(factory, "AGT-20");
        Assert.Equal(2, all.GetProperty("neededFirst").GetArrayLength());
        Assert.Equal(1, all.GetProperty("buildsOn").GetArrayLength());

        var scoped = await Read(factory, "AGT-20", scoped: true);
        Assert.Equal(["AGT-1|Card AGT-1|2-ready"], Cards(scoped, "neededFirst"));
        Assert.Empty(scoped.GetProperty("buildsOn").EnumerateArray());
        Assert.Empty(scoped.GetProperty("others").EnumerateArray());
        Assert.Equal(2, scoped.GetProperty("hidden").GetInt32());
        Assert.DoesNotContain("SEC-", scoped.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stopped_card_is_compared_with_the_files_of_its_stops()
    {
        Seed("AGT-20", TaskStates.HumanReview, rows: [
            Row(5, TimelineEventKinds.MergeStopped, new { stopId = "1", integrationBranch = "develop", resultSha = Sha('a'),
                integrationTipSha = Sha('c'), files = "src/a.cs\nsrc/b.cs", changedBy = "AGT-31, AGT-32, AGT-33" })]);
        Seed("AGT-31", TaskStates.Completed, files: ["src/a.cs", "src/z.cs"], merged: 3);
        Seed("AGT-32", TaskStates.Archive, files: ["src/a.cs", "src/b.cs"], merged: 2);
        Seed("AGT-33", TaskStates.Completed);
        // Changed the same file, but the stop does not name it.
        Seed("AGT-34", TaskStates.Completed, files: ["src/a.cs"], merged: 4);
        await using var factory = Factory();

        var same = (await Read(factory, "AGT-20")).GetProperty("sameFiles");
        Assert.Equal("stops", Text(same, "rule"));
        Assert.Equal(["AGT-32 2", "AGT-31 1", "AGT-33 "], same.GetProperty("cards").EnumerateArray()
            .Select(item => $"{Text(item, "key")} {(item.TryGetProperty("files", out var files) ? files.ToString() : "")}"));
    }

    [Fact]
    public async Task A_card_that_never_stopped_is_compared_between_its_start_and_its_merge()
    {
        Seed("AGT-20", TaskStates.Completed, files: ["src/a.cs", "src/b.cs", "docs/note.md"], merged: 8, rows: [
            Row(2, TimelineEventKinds.AgentRunStarted), Row(8, TimelineEventKinds.IntegrationSucceeded)]);
        Session("AGT-20", TaskStates.Completed, 2, 6);
        Seed("AGT-31", TaskStates.Completed, files: ["src/a.cs", "src/b.cs"], merged: 3);
        Seed("AGT-32", TaskStates.Archive, files: ["src/b.cs"], merged: 7);
        Seed("AGT-33", TaskStates.Completed, files: ["src/a.cs"], merged: 1);
        Seed("AGT-34", TaskStates.Completed, files: ["src/a.cs"], merged: 9);
        Seed("AGT-35", TaskStates.Completed, files: ["docs/note.md"], merged: 4);
        Seed("AGT-36", TaskStates.HumanReview, files: ["src/a.cs"]);
        await using var factory = Factory();

        var same = (await Read(factory, "AGT-20")).GetProperty("sameFiles");
        Assert.Equal("time", Text(same, "rule"));
        Assert.Equal(["AGT-31 2", "AGT-32 1"], same.GetProperty("cards").EnumerateArray()
            .Select(item => $"{Text(item, "key")} {item.GetProperty("files")}"));
    }

    [Fact]
    public async Task A_planning_card_names_the_cards_created_from_it_and_a_concept_card_its_slices()
    {
        var planning = Seed("AGT-20", TaskStates.Completed, mode: "planning");
        Directory.CreateDirectory(Path.Combine(planning.FolderPath, ".metadata"));
        File.WriteAllText(Path.Combine(planning.FolderPath, SpawnedTaskLedger.RelativePath),
            JsonSerializer.Serialize(new { targetKey = "AGT-21", targetJobId = "AGT-21", at = Day.UtcDateTime }));
        Seed("AGT-21", TaskStates.Ready);
        Seed("AGT-30", TaskStates.Completed, mode: "concept", dossier: new { path = "docs/plan/index.html" });
        Seed("AGT-32", TaskStates.Ready, dossier: new { path = "docs/plan/index.html", implementationIndex = 1 });
        Seed("AGT-31", TaskStates.Completed, dossier: new { path = "docs/plan/index.html", implementationIndex = 0 });
        await using var factory = Factory();
        Assert.Equal(["AGT-21|Card AGT-21|2-ready"], Cards(await Read(factory, "AGT-20"), "subCards"));
        Assert.Equal(["AGT-31|Card AGT-31|6-completed", "AGT-32|Card AGT-32|2-ready"], Cards(await Read(factory, "AGT-30"), "subCards"));
    }

    // ---- The policy ----------------------------------------------------------

    [Theory]
    [InlineData(40, 0)]
    [InlineData(41, 1)]
    public void A_file_that_more_than_forty_cards_changed_in_sixty_days_is_left_out(int cards, int busy)
    {
        var all = Enumerable.Range(1, cards).Select(index => Changed($"AGT-{index}", 3, "src/hub.cs"))
            // AGT-900 is the last of the cards that changed the busy file.
            .Append(Changed("AGT-900", 4, "src/a.cs", "src/hub.cs"))
            // An old change does not make a file busy.
            .Append(Changed("AGT-901", -24 * 61, "src/hub.cs", "src/a.cs")).Skip(1).ToArray();
        var changes = CardFileChanges.Build(all);
        var own = new HashSet<string>(["src/a.cs", "src/hub.cs"]);

        var time = CardConnectionsPolicy.SameFiles([], own, Day, Day.AddHours(10), changes, new HashSet<string>(), Day.AddHours(10));
        Assert.Equal(busy, time.BusyFiles);
        Assert.Equal(new SharedFiles("AGT-900", busy == 1 ? 1 : 2), time.Cards[0]);
        Assert.Equal(busy == 1 ? 1 : 40, time.Cards.Count);

        MergeStop[] stops = [new(Day.AddHours(5), null, null, ["src/a.cs", "src/hub.cs"], ["AGT-5", "AGT-900"])];
        var stopped = CardConnectionsPolicy.SameFiles(stops, own, Day, Day.AddHours(10), changes, new HashSet<string>(), Day.AddHours(10));
        Assert.Equal(busy == 1 ? [new("AGT-900", 1)] : [new("AGT-900", 2), new("AGT-5", 1)], stopped.Cards);
    }

    [Fact]
    public void A_stop_without_recorded_cards_uses_the_cards_that_merged_its_files_until_then()
    {
        var changes = CardFileChanges.Build([Changed("AGT-1", 2, "src/a.cs"), Changed("AGT-2", 6, "src/a.cs"), Changed("AGT-3", 3, "src/a.cs")]);
        var same = CardConnectionsPolicy.SameFiles([new(Day.AddHours(5), null, null, ["src/a.cs"], null)], new HashSet<string>(),
            Day.AddHours(1), null, changes, new HashSet<string> { "AGT-3" }, Day.AddHours(10));
        Assert.Equal(CardSameFilesRules.Stops, same.Rule);
        Assert.Equal([new("AGT-1", 1)], same.Cards);
    }

    [Theory]
    [InlineData(null, "src/a.cs", 5, CardSameFilesGaps.NotStarted)]
    [InlineData(1, "docs/a.md", 5, CardSameFilesGaps.NoFiles)]
    [InlineData(1, "src/a.cs", null, CardSameFilesGaps.NoMergeTime)]
    [InlineData(1, "src/a.cs", 5, null)]
    public void A_record_that_cannot_answer_says_why(int? start, string file, int? merge, string? gap)
    {
        DateTimeOffset? At(int? hour) => hour is { } value ? Day.AddHours(value) : null;
        Assert.Equal(gap, CardConnectionsPolicy.SameFiles([], new HashSet<string> { file }, At(start), At(merge),
            CardFileChanges.Build([]), new HashSet<string>(), Day.AddHours(10)).Gap);
    }

    [Fact]
    public void A_stop_without_files_names_its_cards_without_a_number_and_says_why()
    {
        var changes = CardFileChanges.Build([Changed("AGT-1", 2, "src/a.cs")]);
        var same = CardConnectionsPolicy.SameFiles([new(Day.AddHours(5), null, null, null, ["AGT-1", "AGT-2", "agt-2"])], new HashSet<string>(),
            Day, null, changes, new HashSet<string>(), Day.AddHours(10));
        Assert.Equal(CardSameFilesGaps.NoFiles, same.Gap);
        Assert.Equal([new("AGT-1", null), new("AGT-2", null)], same.Cards);
    }

    [Fact]
    public void A_stop_with_busy_files_only_connects_no_card()
    {
        var changes = CardFileChanges.Build(Enumerable.Range(1, 41).Select(index => Changed($"AGT-{index}", 3, "src/hub.cs")));
        var same = CardConnectionsPolicy.SameFiles([new(Day.AddHours(5), null, null, ["src/hub.cs"], ["AGT-1", "AGT-99"])], new HashSet<string>(),
            Day, null, changes, new HashSet<string>(), Day.AddHours(10));
        Assert.Empty(same.Cards);
        Assert.Equal(1, same.BusyFiles);
        Assert.Null(same.Gap);
    }

    [Theory]
    [InlineData(TaskReferenceKinds.BlockedBy, CardRelations.BlockedBy, CardRelations.Blocks)]
    [InlineData(TaskReferenceKinds.RelatedTo, CardRelations.Related, CardRelations.Related)]
    [InlineData(TaskReferenceKinds.Supersedes, CardRelations.Supersedes, CardRelations.SupersededBy)]
    [InlineData(TaskReferenceKinds.FollowUpOf, CardRelations.FollowUpOf, CardRelations.FollowUp)]
    [InlineData(TaskReferenceKinds.RaisedFollowUps, CardRelations.FollowUp, CardRelations.FollowUpOf)]
    [InlineData(TaskReferenceKinds.DependsOn, null, null)]
    public void A_relation_is_named_from_the_side_of_this_card(string kind, string? outgoing, string? incoming)
    {
        var own = JsonSerializer.Deserialize<TaskReferences>($$"""{"{{kind}}":["AGT-1"]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var link = new TaskReferenceLink("AGT-2", "AGT-2", "Card AGT-2", TaskStates.Ready, Jobs, kind);
        Assert.Equal(outgoing is null ? [] : [("AGT-1", outgoing)], CardConnectionsPolicy.Others(own, []));
        Assert.Equal(incoming is null ? [] : [("AGT-2", incoming)], CardConnectionsPolicy.Others(new(), [link]));
    }

    [Fact]
    public void A_commit_that_a_later_attempt_replaced_does_not_count()
    {
        var card = Changed("AGT-1", 2, "src/new.cs") with { };
        card.Commits.Add(new() { Sha = Sha('d'), Files = ["src/old.cs"], SupersededByAttempt = "run-2" });
        card.Commits.Add(new() { Sha = Sha('e'), Files = ["src/rebased.cs"], SupersededBySha = Sha('f') });
        Assert.Equal(["src/new.cs", "src/rebased.cs"], CardFileChanges.FilesOf(card).Order());
    }

    // ---- Fixtures ------------------------------------------------------------

    private static TaskInfo Changed(string key, int hour, params string[] files) => new()
    {
        Id = key, Key = key, ProjectName = "Core Project", Commits = [new() { Sha = Sha('a'), Files = [.. files] }],
        Provenance = new() { Merge = new() { MergeCommit = Sha('b'), AtUtc = Day.AddHours(hour).UtcDateTime } },
    };

    private static string Sha(char digit) => new(digit, 40);
    private static string? Text(JsonElement data, string name) => data.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static string[] Cards(JsonElement data, string name) => data.GetProperty(name).EnumerateArray()
        .Select(item => $"{Text(item, "key")}|{Text(item, "title")}|{Text(item, "lane")}").ToArray();
    private static object Row(int hour, string kind, object? details = null)
        => new { ts = Day.AddHours(hour).UtcDateTime, kind, actor = "system", summary = kind, details };

    private TaskInfo Seed(string id, string state, object[]? rows = null, object? references = null, string[]? files = null,
        int? merged = null, string? source = null, string mode = "coding", object? dossier = null, string? folder = null)
    {
        var jobs = folder ?? Jobs;
        var path = Path.Combine(jobs, state, id);
        Directory.CreateDirectory(Path.Combine(path, "logs"));
        File.WriteAllText(Path.Combine(path, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = $"Card {id}", state, order = 10, mode, creationSource = source, ownerClientId = "local-default",
            references = references ?? new { }, dossier,
            commits = files is null ? [] : new[] { new { sha = Sha('a'), shortSha = "aaaaaaa", message = id, filesChanged = files.Length, files, at = Day.UtcDateTime } },
            provenance = merged is { } hour ? new { branch = "task/" + id, merge = new { mergeCommit = Sha('b'), atUtc = Day.AddHours(hour).UtcDateTime } } : null,
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        File.WriteAllText(Path.Combine(path, "prompt.md"), "Fixture");
        File.WriteAllLines(Path.Combine(path, "logs", "timeline.jsonl"), (rows ?? []).Select(row => JsonSerializer.Serialize(row)));
        return new TaskInfo
        {
            Id = id, Key = id, TaskKey = TaskIdentity.CreateKey(jobs, id), FolderPath = path, WatchPath = jobs,
            ProjectName = "Core Project", State = state, CreationSource = source,
        };
    }

    private void Session(string id, string state, int start, int end)
        => File.WriteAllLines(Path.Combine(Jobs, state, id, "logs", "session-events.jsonl"), [
            JsonSerializer.Serialize(new { ts = Day.AddHours(start).UtcDateTime, kind = "started", sessionId = "s1" }),
            JsonSerializer.Serialize(new { ts = Day.AddHours(end).UtcDateTime, kind = "completed", sessionId = "s1" })]);

    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "Core Project", ["WatchPaths:0:Path"] = Jobs, ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:1:Name"] = "Secret Project", ["WatchPaths:1:Path"] = Secret, ["WatchPaths:1:RootPath"] = _root,
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.AddSingleton<IStartupFilter>(new ScopedPerson(Jobs));
        });
    });

    /// <summary>Signs a request with the test header in as a person who may read only one project.</summary>
    private sealed class ScopedPerson(string storage) : IStartupFilter
    {
        internal const string Header = "X-Test-Scoped";
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                if (!context.Request.Headers.ContainsKey(Header)) return following();
                var project = context.RequestServices.GetRequiredService<ProjectRegistry>().FindByStorageLocation(storage)!;
                var at = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
                context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = new HumanPrincipal(
                    new StudioUser { Id = "usr_scoped", Username = "scoped", DisplayName = "Scoped", Role = StudioRoles.Operator,
                        PasswordHash = "unused", Projects = [project.Id], CreatedAt = at, PasswordChangedAt = at },
                    new StudioSession { Id = "sess", UserId = "usr_scoped", TokenHash = "h", CsrfHash = "h", CreatedAt = at,
                        LastSeenAt = at, ExpiresAt = at.AddHours(1), AbsoluteExpiresAt = at.AddHours(8) });
                return following();
            });
            next(app);
        };
    }

    private async Task<JsonElement> Read(WebApplicationFactory<Program> factory, string id, bool scoped = false)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (scoped) client.DefaultRequestHeaders.Add(ScopedPerson.Header, "1");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        for (var wait = 0; index.GetCore(id, Jobs).Warming && wait < 300; wait++)
            await (index.RefreshInFlight ?? Task.Delay(TimeSpan.FromMilliseconds(50)));
        using var response = await client.GetAsync($"/api/tasks/{id}/details/connections?project={project.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("connections", body.RootElement.GetProperty("resource").GetString());
        return body.RootElement.GetProperty("data").Clone();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException ex) { SilentCatch.Note(ex, "Watcher disposal may complete after the test."); }
    }
}
