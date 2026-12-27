using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskMutationServiceTests(TaskMutationServiceTests.Host host)
    : IClassFixture<TaskMutationServiceTests.Host>
{
    [Theory]
    [InlineData("title", "title", false)]
    [InlineData("task-type", "taskType", false)]
    [InlineData("summary", "summary", false)]
    [InlineData("title", "title", true)]
    [InlineData("task-type", "taskType", true)]
    [InlineData("summary", "summary", true)]
    public async Task Route_reports_write_failure_without_successful_history_or_notification(
        string route, string field, bool uncertain)
    {
        var card = host.CreateCard();
        var path = Path.Combine(card.FolderPath, "task.json");
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        var updates = new List<TaskChangeEvent>();
        var notifier = host.Services.GetRequiredService<TaskChangeNotifier>();
        notifier.TaskUpdated += updates.Add;
        var requested = field == "title" ? "New title" : "bug";

        var writes = 0;
        host.Writer.Replace = (target, content) =>
        {
            if (target != path) return;
            writes++;
            if (!uncertain) throw new IOException("Injected write failure.");
            // The rename has landed when the directory flush fails.
            new AtomicJsonFileWriter().ReplaceExisting(target, content);
            throw new DirectoryDurabilityException(target, card.FolderPath, "fsync", 5);
        };

        try
        {
            using var client = host.CreateClient();
            using var response = await client.PutAsJsonAsync(host.Route(card, route),
                new Dictionary<string, string> { [field] = requested });
            Assert.Equal(uncertain ? HttpStatusCode.Conflict : HttpStatusCode.InternalServerError, response.StatusCode);
            using var body = await ReadResponse(response);
            Assert.Equal(uncertain ? "task-write-uncertain" : "task-write-failed",
                body.RootElement.GetProperty("error").GetString());
            if (uncertain)
            {
                Assert.Contains("Reload", body.RootElement.GetProperty("message").GetString());
                Assert.Equal(requested, ReadField(path, field));
            }
            else
            {
                Assert.Equal(revision, OperatorCoordinationStore.Revision(card.FolderPath));
            }
            Assert.Equal(1, writes);
            Assert.Empty(TitleHistoryLog.Read(card.FolderPath));
            Assert.Empty(updates);
        }
        finally
        {
            host.Writer.Replace = null;
            notifier.TaskUpdated -= updates.Add;
        }
    }

    [Theory]
    [InlineData("title", "title", "  New title  ", "New title")]
    [InlineData("task-type", "taskType", " USER-STORY ", "feature")]
    [InlineData("summary", "summary", "  Plain **summary**  ", "Plain **summary**")]
    public async Task Route_returns_stored_value_and_revision(string route, string field, string requested, string stored)
    {
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        var endpoint = Assert.Single(endpoints.OfType<RouteEndpoint>(),
            entry => entry.RoutePattern.RawText == $"/api/tasks/{{jobId}}/{route}"
                && RoutePermissionCatalog.Methods(entry).Contains("PUT"));
        Assert.Equal(IamPermissions.ProjectCardsWrite, RoutePermissionCatalog.Resolve(endpoint, "PUT")?.Permission);
        var card = host.CreateCard();
        var path = Path.Combine(card.FolderPath, "task.json");
        var previousRevision = OperatorCoordinationStore.Revision(card.FolderPath);
        using var client = host.CreateClient();
        using var response = await client.PutAsJsonAsync(host.Route(card, route),
            new Dictionary<string, string> { [field] = requested });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await ReadResponse(response);
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        Assert.NotEqual(previousRevision, revision);
        Assert.Equal(stored, ReadField(path, field));
        Assert.Equal(stored, body.RootElement.GetProperty(field).GetString());
        Assert.Equal(revision, body.RootElement.GetProperty("revision").GetString());
        Assert.Equal(revision, response.Headers.ETag?.Tag);
        if (field == "title")
        {
            var entry = Assert.Single(TitleHistoryLog.Read(card.FolderPath));
            Assert.Equal(card.Title, entry.OldTitle);
            Assert.Equal(stored, entry.NewTitle);
        }
    }

    [Theory]
    [InlineData("title", "title")]
    [InlineData("task-type", "taskType")]
    public async Task Route_returns_not_found_if_task_disappears_during_write(string route, string field)
    {
        var card = host.CreateCard();
        var path = Path.Combine(card.FolderPath, "task.json");
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        var moved = card.FolderPath + "-moved";
        host.Writer.Replace = (target, _) =>
        {
            if (target != path) return;
            Directory.Move(card.FolderPath, moved);
            throw new DirectoryNotFoundException();
        };
        try
        {
            using var client = host.CreateClient();
            using var response = await client.PutAsJsonAsync(host.Route(card, route),
                new Dictionary<string, string> { [field] = "bug" });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.False(Directory.Exists(card.FolderPath));
            Assert.Equal(revision, OperatorCoordinationStore.Revision(moved));
            Assert.Empty(TitleHistoryLog.Read(moved));
        }
        finally
        {
            host.Writer.Replace = null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Integration_override_returns_failure_on_write_or_clear(bool? requiresIntegration)
    {
        var card = host.CreateCard();
        Assert.True(host.Mutations.SetJobRequiresIntegration(card.Id, false, host.WatchPath));
        var path = Path.Combine(card.FolderPath, "task.json");
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        host.Writer.Replace = (target, _) =>
        {
            if (target == path) throw new UnauthorizedAccessException("Injected permission failure.");
        };
        try
        {
            using var client = host.CreateClient();
            using var response = await client.PutAsJsonAsync(host.Route(card, "requires-integration"),
                new { requiresIntegration });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            using var body = await ReadResponse(response);
            Assert.Equal("task-write-failed", body.RootElement.GetProperty("error").GetString());
            Assert.Equal(revision, OperatorCoordinationStore.Revision(card.FolderPath));
        }
        finally
        {
            host.Writer.Replace = null;
        }
    }

    [Fact]
    public void Preference_pin_is_one_write_and_fails_without_partial_fields()
    {
        var card = host.CreateCard();
        var path = Path.Combine(card.FolderPath, "task.json");
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        var writes = 0;
        host.Writer.Replace = (target, _) =>
        {
            if (target != path) return;
            writes++;
            throw new IOException("Injected write failure.");
        };
        try
        {
            Assert.False(host.Mutations.SetJobPreferencePin(card.Id, "test-model", "high",
                DateTime.UnixEpoch.AddHours(1), host.WatchPath));
            Assert.Equal(1, writes);
            Assert.Equal(revision, OperatorCoordinationStore.Revision(card.FolderPath));
        }
        finally
        {
            host.Writer.Replace = null;
        }
    }

    [Theory]
    [InlineData(LifecyclePhases.ExecutionRunning)]
    [InlineData(null)]
    public void Same_phase_retry_requires_directory_flush_and_preserves_task_json(string? phase)
    {
        if (OperatingSystem.IsWindows()) return;
        var card = host.CreateCard();
        var path = Path.Combine(card.FolderPath, "task.json");
        Assert.True(host.Mutations.SetJobPhase(card.FolderPath, LifecyclePhases.QuotaWaiting));

        var flushes = 0;
        string replacement;
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            _ => 42, _ => { flushes++; return -1; }, _ => { }))
        {
            Assert.False(host.Mutations.SetJobPhase(card.FolderPath, phase));
            Assert.Equal(phase ?? "", ReadField(path, "phase"));
            replacement = File.ReadAllText(path);

            Assert.False(host.Mutations.SetJobPhase(card.FolderPath, phase));
            Assert.Equal(2, flushes);
            Assert.Equal(replacement, File.ReadAllText(path));
        }

        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            _ => 42, _ => { flushes++; return 0; }, _ => { }))
        {
            Assert.True(host.Mutations.SetJobPhase(card.FolderPath, phase));
            Assert.Equal(3, flushes);
            Assert.Equal(replacement, File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task Summary_round_trips_in_create_update_detail_core_and_grouped_board()
    {
        using var client = host.CreateClient();
        var legacy = host.CreateCard();
        Assert.Null(legacy.Summary);
        using (var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(legacy.FolderPath, "task.json"))))
            Assert.False(json.RootElement.TryGetProperty("summary", out _));

        var summary = new string('s', 1000);
        using var created = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest
        {
            Title = "Summary API proof", WatchPath = host.WatchPath,
            Summary = summary, PromptMarkdown = "Original agent brief.",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var receipt = await ReadResponse(created);
        var id = receipt.RootElement.GetProperty("id").GetString()!;
        var task = host.Services.GetRequiredService<TaskScannerService>().FindJob(id, host.WatchPath)!;
        var detailUrl = $"/api/tasks/{id}?watchPath={Uri.EscapeDataString(host.WatchPath)}";
        var updateUrl = host.Route(task, "summary");
        using var detail = await client.GetFromJsonAsync<JsonDocument>(detailUrl);
        Assert.Equal(summary, detail!.RootElement.GetProperty("info").GetProperty("summary").GetString());
        Assert.Equal("Original agent brief.", detail.RootElement.GetProperty("promptMarkdown").GetString());
        using var core = await client.GetFromJsonAsync<JsonDocument>($"/api/tasks/{id}/core?project=mutations");
        Assert.Equal(summary, core!.RootElement.GetProperty("summary").GetString());
        using var board = await client.GetFromJsonAsync<JsonDocument>("/api/tasks/grouped");
        var card = Assert.Single(board!.RootElement.GetProperty("backlog").EnumerateArray(),
            item => item.GetProperty("id").GetString() == id);
        Assert.Equal(summary, card.GetProperty("summary").GetString());

        using var refused = await client.PutAsJsonAsync(updateUrl, new { summary = summary + "!" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var validation = await ReadResponse(refused);
        Assert.Equal("summary-too-long", validation.RootElement.GetProperty("error").GetString());
        Assert.Equal("summary", validation.RootElement.GetProperty("field").GetString());
        Assert.Equal(summary, ReadField(Path.Combine(task.FolderPath, "task.json"), "summary"));

        using var cleared = await client.PutAsJsonAsync(updateUrl, new { summary = (string?)null });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null(host.Services.GetRequiredService<TaskScannerService>().FindJob(id, host.WatchPath)!.Summary);
        using var after = await client.GetFromJsonAsync<JsonDocument>(detailUrl);
        Assert.Equal("Original agent brief.", after!.RootElement.GetProperty("promptMarkdown").GetString());
    }

    [Fact]
    public async Task Overlong_summary_is_rejected_before_create()
    {
        using var client = host.CreateClient();
        var title = "Invalid summary " + Guid.NewGuid().ToString("N");
        using var response = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest
        {
            Id = title, Title = title, WatchPath = host.WatchPath, Summary = new string(' ', 1001),
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = await ReadResponse(response);
        Assert.Equal("summary-too-long", body.RootElement.GetProperty("error").GetString());
        Assert.Null(host.Services.GetRequiredService<TaskScannerService>().FindJob(title, host.WatchPath));
    }

    [Fact]
    public async Task Short_version_is_independent_of_the_brief_and_survives_generation()
    {
        using var client = host.CreateClient();
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        var request = new CreateTaskRequest
        {
            Title = "Reader text", WatchPath = host.WatchPath, Summary = "First. Second.",
            PromptMarkdown = "Original brief.", ShortVersion = new string('s', 280),
        };
        using var invalid = await client.PostAsJsonAsync("/api/tasks", request with { ShortVersion = new string('s', 281) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await client.PostAsJsonAsync("/api/tasks", request);
        response.EnsureSuccessStatusCode();
        using var body = await ReadResponse(response);
        var id = body.RootElement.GetProperty("id").GetString()!;
        TaskInfo Read() => scanner.FindJob(id, host.WatchPath)!;
        Assert.Equal(request.ShortVersion, Read().ShortVersion);
        using var batch = await client.PostAsJsonAsync("/api/tasks/batch", new
        {
            cards = new[] { request with { Title = "Batch reader text", ShortVersion = "Make receipts easy to find." } },
        });
        batch.EnsureSuccessStatusCode();
        using var batchBody = await ReadResponse(batch);
        var bulkId = batchBody.RootElement.GetProperty("created")[0].GetProperty("card").GetProperty("id").GetString()!;
        Assert.Equal("Make receipts easy to find.", scanner.FindJob(bulkId, host.WatchPath)!.ShortVersion);
        using var core = await client.GetFromJsonAsync<JsonDocument>($"/api/tasks/{id}/core?project=mutations");
        Assert.Equal(request.ShortVersion, core!.RootElement.GetProperty("shortVersion").GetString());
        var url = host.Route(Read(), "short-version");
        using var missing = await client.PutAsJsonAsync(url, new { summary = "A different field." });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(request.ShortVersion, Read().ShortVersion);
        using var refused = await client.PutAsJsonAsync(url, new { shortVersion = "One. Two. Three. Four." });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var edited = await client.PutAsJsonAsync(url, new { shortVersion = "A person wrote this." });
        edited.EnsureSuccessStatusCode();
        Assert.Equal("A person wrote this.", Read().ShortVersion);
        var calls = 0;
        Task<ShortVersionAnswer> Model(TaskInfo card, string prompt, CancellationToken ct)
        {
            calls++;
            Assert.Contains("French", prompt);
            return Task.FromResult(new ShortVersionAnswer(ShortVersionOutcome.Generated, "Le texte est plus facile à lire."));
        }
        Task Refresh(TaskInfo card) => CardShortVersionWorker.RefreshAsync(card, "French", Model,
            host.Mutations.PublishShortVersion, CancellationToken.None);
        await Refresh(Read());
        Assert.Equal(0, calls);
        using var clear = await client.PutAsJsonAsync(url, new { shortVersion = "" });
        clear.EnsureSuccessStatusCode();
        var empty = Read();
        await CardShortVersionWorker.RefreshAsync(empty, "French", (_, _, _) => Task.FromResult(new ShortVersionAnswer(ShortVersionOutcome.Failed)),
            host.Mutations.PublishShortVersion, CancellationToken.None);
        Assert.Null(Read().ShortVersion);
        await Refresh(Read());
        Assert.True(Read().ShortVersionGenerated);
        await Refresh(Read());
        Assert.Equal(1, calls);
        File.WriteAllText(Path.Combine(empty.FolderPath, "prompt.md"), "Updated brief.");
        await Refresh(Read());
        Assert.Equal(2, calls);
        var resultPath = Path.Combine(empty.FolderPath, "status.md");
        File.WriteAllText(resultPath, "Build receipts are easy to find.");
        await CardShortVersionWorker.RefreshAsync(Read(), "French", (_, _, _) => Task.FromResult(new ShortVersionAnswer(ShortVersionOutcome.Failed)),
            host.Mutations.PublishShortVersion, CancellationToken.None);
        Assert.Null(Read().ShortVersion);
        Assert.Equal("First. Second.", Read().Summary);
        await Refresh(Read());
        await Refresh(Read());
        Assert.Equal(3, calls);
        var waiting = Read() with { WaitingReason = "Choose a receipt to review." };
        Assert.NotEqual(CardShortVersion.Digest(CardShortVersion.Input(waiting, "French")), Read().ShortVersionHash);
        Assert.NotEqual(CardShortVersion.Digest(CardShortVersion.Input(Read(), "German")), Read().ShortVersionHash);
        var generated = Read();
        using var replace = await client.PutAsJsonAsync(url, new { shortVersion = "My own words." });
        replace.EnsureSuccessStatusCode();
        host.Mutations.PublishShortVersion(generated, "French",
            CardShortVersion.Digest(CardShortVersion.Input(generated, "French")), "Overwritten.");
        Assert.Equal("My own words.", Read().ShortVersion);
        Assert.False(Read().ShortVersionGenerated);
        Assert.Equal(request.Summary, Read().Summary);
    }

    [Theory]
    [InlineData("One. Two. Three. Four.")]
    [InlineData("   ")]
    public async Task Rejected_short_version_waits_for_changed_input_before_calling_again(string answer)
    {
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest
        {
            Title = "Rejected answer", WatchPath = host.WatchPath, Summary = "First. Second.",
            PromptMarkdown = "Original brief.",
        });
        response.EnsureSuccessStatusCode();
        using var body = await ReadResponse(response);
        var id = body.RootElement.GetProperty("id").GetString()!;
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        TaskInfo Read() => scanner.FindJob(id, host.WatchPath)!;
        var calls = 0;
        Task Refresh(string result) => CardShortVersionWorker.RefreshAsync(Read(), "English", (_, _, _) =>
        {
            calls++;
            return Task.FromResult(new ShortVersionAnswer(ShortVersionOutcome.Generated, result));
        }, host.Mutations.PublishShortVersion, CancellationToken.None);

        await Refresh(answer);
        await Refresh(answer);
        Assert.Equal(1, calls);
        Assert.Null(Read().ShortVersion);
        Assert.False(Read().ShortVersionGenerated);
        Assert.Equal("First. Second.", Read().Summary);

        File.WriteAllText(Path.Combine(Read().FolderPath, "prompt.md"), "Updated brief.");
        await Refresh("People can now see the receipt.");
        await Refresh(answer);
        Assert.Equal(2, calls);
        Assert.True(Read().ShortVersionGenerated);

        File.WriteAllText(Path.Combine(Read().FolderPath, "status.md"), "Updated result.");
        await Refresh(answer);
        await Refresh(answer);
        Assert.Equal(3, calls);
        Assert.Null(Read().ShortVersion);
        Assert.False(Read().ShortVersionGenerated);
    }

    [Fact]
    public void Short_version_uses_installation_language_and_skips_terminal_cards()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.True(CardShortVersion.Valid("One. Two. Three."));
        Assert.False(CardShortVersion.Valid("Read the report.md file."));
        Assert.False(CardShortVersion.Valid("See ABC-100 for the next step."));
        Assert.Equal("English", CardShortVersion.Language(config));
        config["Cards:ReaderLanguage"] = "Spanish";
        Assert.Equal("Spanish", CardShortVersion.Language(config));
        Assert.False(CardShortVersion.Eligible(new TaskInfo { State = TaskStates.Completed }));
        Assert.False(CardShortVersion.Eligible(new TaskInfo { State = TaskStates.Archive }));
    }

    private static string? ReadField(string path, string field)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty(field).GetString();
    }

    private static async Task<JsonDocument> ReadResponse(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    public sealed class Host() : SharedTestHost("atp-task-mutation-tests-")
    {
        public string WatchPath => Path.Combine(Root, "projects", "mutations");
        internal WriterFault Writer { get; } = new();
        public TaskMutationService Mutations => Services.GetRequiredService<TaskMutationService>();

        protected override void ConfigureHost(IWebHostBuilder builder)
        {
            foreach (var lane in TaskStates.All)
                Directory.CreateDirectory(Path.Combine(WatchPath, lane));
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Root,
                    ["WatchPaths:0:Name"] = "mutations",
                    ["WatchPaths:0:Path"] = WatchPath,
                    ["WatchPaths:0:RootPath"] = WatchPath,
                }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<IAtomicJsonFileWriter>(Writer));
            });
        }

        public TaskInfo CreateCard()
        {
            var created = Mutations.CreateJob(new CreateTaskRequest
            {
                Id = $"edit-{Guid.NewGuid():N}",
                Title = "Original title",
                TaskType = "chore",
                TargetState = TaskStates.Backlog,
                WatchPath = WatchPath,
            });
            Assert.NotNull(created);
            return Services.GetRequiredService<TaskScannerService>().FindJob(created, WatchPath)!;
        }

        public HttpClient CreateClient()
        {
            var client = Factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            return client;
        }

        public string Route(TaskInfo card, string route)
            => $"/api/tasks/{card.Id}/{route}?watchPath={Uri.EscapeDataString(WatchPath)}";
    }

    internal sealed class WriterFault : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public Action<string, string>? Replace { get; set; }

        public void Write(string path, string content) => _inner.Write(path, content);

        public void ReplaceExisting(string path, string content)
        {
            Replace?.Invoke(path, content);
            _inner.ReplaceExisting(path, content);
        }
    }
}
