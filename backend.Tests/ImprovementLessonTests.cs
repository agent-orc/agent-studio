using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Improvements;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the live time is only copied, and no assertion compares the time of a lesson.

/// <summary>AGT-5598: the lesson of a closed check through the real host: route, refusals, list and audit log.</summary>
public sealed class ImprovementLessonTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "improvement-lesson-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private static readonly DateTime Now = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private string Tasks => Path.Combine(_root, ".orchestrator", "jobs");

    public ImprovementLessonTests()
    {
        var repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(Tasks);
        // The registry only checks that the folder is a checkout; no test here starts git.
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        Directory.CreateDirectory(Path.Combine(repository, "docs"));
        File.WriteAllText(Path.Combine(repository, "docs", "builds.md"), "# Builds");
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "local",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Tasks,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddSingleton<ImprovementLiveTimes>(new NoLiveTimes());
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
            });
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var projects = _factory.Services.GetRequiredService<ProjectRegistry>();
        projects.SetRepositoryPath(projects.EnsureProjectForStorage(Tasks, "Project", DefaultWorkspace.Id).Id, repository);
        SeedCard("AGT-1", closed: true);
        SeedCard("AGT-2", closed: false);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("standard", "Author checks build the affected projects.", "docs/builds.md", null)]
    [InlineData("taken-back", null, null, "AGT-2")]
    [InlineData("try-other", null, null, null)]
    public async Task Each_decision_is_stored_with_author_and_time_and_the_list_shows_it(string decision, string? standardText,
        string? documentPath, string? followUpCard)
    {
        var reason = new string('r', 200);
        var answer = await Put("AGT-1", new { decision, reason, standardText, documentPath, followUpCard }, HttpStatusCode.OK);

        var card = Assert.Single((await _client.GetFromJsonAsync<JsonElement>("/api/projects/Project/improvements"))
            .GetProperty("cards").EnumerateArray(), row => Text(row, "key") == "AGT-1");
        Assert.Equal("Builds run once.", Text(card, "summary"));
        foreach (var lesson in new[] { answer.GetProperty("lesson"), card.GetProperty("lesson") })
        {
            Assert.Equal((decision, reason, standardText, documentPath, followUpCard), (Text(lesson, "decision"), Text(lesson, "reason"),
                Text(lesson, "standardText"), Text(lesson, "documentPath"), Text(lesson, "followUpCard")));
            Assert.StartsWith("human:", Text(lesson, "author"));
            Assert.Equal(Now, lesson.GetProperty("atUtc").GetDateTime());
        }
        Assert.Equal("better", Text(card, "outcome"));
        Assert.Equal(decision, Stored("AGT-1")!.Lesson!.Decision);
    }

    [Theory]
    [InlineData("standard", 10, null, null, null, "needs a standardText")]
    [InlineData("standard", 10, 121, null, null, "at most 120 characters")]
    [InlineData("try-other", 201, null, null, null, "at most 200 characters")]
    [InlineData("try-other", 0, null, null, null, "reason is required")]
    [InlineData("try-other", 10, 5, null, null, "the other decisions have none")]
    [InlineData("forget", 10, null, null, null, "Unknown decision 'forget'")]
    [InlineData("standard", 10, 5, "../secret.md", null, "relative to the repository")]
    [InlineData("standard", 10, 5, "/etc/passwd", null, "relative to the repository")]
    [InlineData("standard", 10, 5, "docs/missing.md", null, "no file 'docs/missing.md'")]
    [InlineData("taken-back", 10, null, null, "AGT-404", "no card 'AGT-404'")]
    public async Task A_lesson_that_breaks_a_rule_is_refused(string decision, int reason, int? standardText, string? documentPath,
        string? followUpCard, string error)
    {
        var answer = await Put("AGT-1", new
        {
            decision, reason = new string('r', reason), standardText = standardText is { } length ? new string('s', length) : null,
            documentPath, followUpCard,
        }, HttpStatusCode.BadRequest);

        Assert.Contains(error, Text(answer, "error"));
        Assert.Null(Stored("AGT-1")!.Lesson);
    }

    [Fact]
    public async Task A_check_that_is_not_closed_and_an_unknown_card_take_no_lesson()
    {
        var lesson = new { decision = "try-other", reason = "No gain." };
        Assert.Equal("improvement-not-closed", Text(await Put("AGT-2", lesson, HttpStatusCode.Conflict), "error"));
        Assert.Null(Stored("AGT-2")!.Lesson);
        await Put("AGT-404", lesson, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_second_lesson_replaces_the_first_which_stays_in_the_audit_log()
    {
        await Put("AGT-1", new { decision = "try-other", reason = "First reason." }, HttpStatusCode.OK);
        await Put("AGT-1", new { decision = "try-other", reason = "First reason." }, HttpStatusCode.OK);
        Assert.Empty(Audit());

        await Put("AGT-1", new { decision = "standard", reason = "Second reason.", standardText = "Build once." }, HttpStatusCode.OK);

        Assert.Equal(("standard", "Second reason."), (Stored("AGT-1")!.Lesson!.Decision, Stored("AGT-1")!.Lesson!.Reason));
        var entry = Assert.Single(Audit());
        Assert.Equal(("card:AGT-1", Stored("AGT-1")!.Lesson!.Author), (entry.Target, entry.Actor));
        var previous = entry.Details!.Value.GetProperty("details").GetProperty("previous");
        Assert.Equal(("try-other", "First reason."), (Text(previous, "decision"), Text(previous, "reason")));
    }

    private IReadOnlyList<ControlPlaneAuditEntry> Audit() => _factory.Services.GetRequiredService<AccessSecurityStore>()
        .ControlPlaneAudit.ReadNewest(entry => entry.Operation == ImprovementLessonService.ReplaceAction, 10).ToList();

    private TaskImprovement? Stored(string key)
        => _factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, Tasks)!.Improvement;

    private async Task<JsonElement> Put(string card, object body, HttpStatusCode expected)
    {
        using var response = await _client.PutAsJsonAsync($"/api/tasks/{card}/improvement/lesson?project=Project", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    private sealed class NoLiveTimes() : ImprovementLiveTimes(null!)
    {
        public override IReadOnlyDictionary<string, DateTime> Read(string projectName) => new Dictionary<string, DateTime>();
    }

    private static string? Text(JsonElement value, string name) => value.GetProperty(name).GetString();

    private void SeedCard(string key, bool closed)
    {
        var folder = Path.Combine(Tasks, TaskStates.Completed, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex", summary = "Builds run once.",
            improvement = new TaskImprovement
            {
                LossKey = "coding.build", TargetMinutesPerCard = 20,
                Effect = closed ? new TaskImprovementEffect
                {
                    LiveSince = new DateTime(2026, 12, 10, 15, 30, 0, DateTimeKind.Utc), BeforeMinutesPerCard = 29.4,
                    AfterMinutesPerCard = 18.1, Outcome = "better", TargetReached = true, Reason = "The value fell.",
                } : null,
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
        _factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
    }
}
