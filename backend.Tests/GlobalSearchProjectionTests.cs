using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Search;
using AgentStudio.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class GlobalSearchProjectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("task-search-shadow-").FullName;

    [Fact]
    public async Task Shadow_matches_authorized_ordinary_and_streamed_task_results()
    {
        Seed("Alpha", "same", "AGT-42", "First alias", TaskStates.Ready,
            "  Café notes  ", "rare-tail");
        var archived = Seed("Alpha", "archive", "AGT-42", "Second alias", TaskStates.Archive,
            "rare-tail");
        Seed("Alpha", "substring", "AGT-420", "Newer substring", TaskStates.Ready, "xq");
        Seed("Beta", "same", "AGT-42", "Hidden exact", TaskStates.Ready, "rare-tail");
        Seed("Alpha", "fixture", "AGT-42", "Excluded fixture", TaskStates.Ready, "rare-tail", fixture: true);
        Seed("Alpha", "plain", "AGT-15", "Cafe bracket", TaskStates.Ready, "ABC z\"/x on a separate line");
        var files = new SearchFixture(_root, "Alpha", "Beta");
        var cards = Snapshot();
        using var projection = new TaskSearchProjectionPrototype(Path.Combine(_root, "shadow.db"), cards, files.Indexes);
        Assert.Equal(5, cards.Count);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(files.Registry);
        builder.Services.AddSingleton(files.Service);
        await using var app = builder.Build();
        var alpha = files.Registry.FindByIdOrDisplayName("Alpha")!;
        var user = new StudioUser
        {
            Id = "search-viewer", Username = "viewer", DisplayName = "Viewer", Role = StudioRoles.Viewer,
            PasswordHash = "unused", Projects = [alpha.Id], CreatedAt = Stamp(1), PasswordChangedAt = Stamp(1),
        };
        var session = new StudioSession
        {
            Id = "search-session", UserId = user.Id, TokenHash = "unused", CsrfHash = "unused",
            CreatedAt = Stamp(1), LastSeenAt = Stamp(1), ExpiresAt = Stamp(30), AbsoluteExpiresAt = Stamp(30),
        };
        var allowedContext = new DefaultHttpContext();
        var principal = new HumanPrincipal(user, session);
        allowedContext.Items[AccessSecurityMiddleware.HumanPrincipalItem] = principal;
        var allowed = GlobalSearchEndpoints.AccessFilter(allowedContext, files.Registry)!;
        app.Use(async (context, next) =>
        {
            context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = principal;
            await next();
        });
        app.MapGlobalSearchEndpoints();
        await app.StartAsync(CancellationToken.None);
        using var client = app.GetTestClient();

        var exact = await Compare("AGT-42", cards, expectedFts: true);
        Assert.Equal(["First alias", "Second alias", "Newer substring"], exact.Select(item => item.Title));
        Assert.Equal(exact, await Compare("agt 42", cards, expectedFts: true));
        Assert.Equal(TaskStates.Archive, exact[1].Lane);
        Assert.All(exact, item => Assert.Equal(alpha.Id, item.ProjectId));

        var rare = await Compare("are-tail", cards, expectedFts: true);
        Assert.Equal(2, rare.Count);
        Assert.All(rare, item => Assert.Equal("rare-tail", item.Subtitle));
        Assert.Equal("Café notes", Assert.Single(
            await Compare("CAFÉ", cards, expectedFts: false)).Subtitle);
        Assert.Equal("Cafe bracket", Assert.Single(await Compare("CAFE", cards, expectedFts: true)).Title);
        Assert.Single(await Compare("xq", cards, expectedFts: false));
        Assert.Single(await Compare("z\"/", cards, expectedFts: false));
        var punctuation = await Compare("\"/x", cards, expectedFts: false);
        Assert.Single(punctuation);
        Assert.Single(await Compare("z\"/x", cards, expectedFts: false));
        Assert.Single(await Compare("z\"/x on", cards, expectedFts: true));

        // New text is visible through fallback while the projection has the old snapshot.
        File.WriteAllText(Path.Combine(archived, "prompt.md"), "  newly-written prompt  ");
        File.WriteAllText(Path.Combine(archived, "status.md"), "  revised status  ");
        File.SetLastWriteTimeUtc(Path.Combine(archived, "task.json"), Stamp(4));
        var fresh = Snapshot();
        Assert.Equal("newly-written prompt", Assert.Single(
            await Compare("newly-written", fresh, expectedFts: false)).Subtitle);
        var ordinal = cards.FindIndex(card => card.FolderPath == archived);
        Assert.Equal(cards.Select(card => card.TaskKey), fresh.Select(card => card.TaskKey));
        var updated = projection.Replace(ordinal, fresh[ordinal], files.Indexes);
        Assert.Equal("revised status", Assert.Single(
            await Compare("revised", updated, expectedFts: true)).Subtitle);
        Assert.Single(await Compare("rare-tail", updated, expectedFts: true));

        // Authorization in both endpoints runs after the global limit.
        Assert.Empty(await Compare("AGT-42", updated, expectedFts: true, limit: 1));

        ImmutableList<TaskInfo> Snapshot() => files.Scanner.ScanAllAutomationJobsWithArchive().ToImmutableList();

        async Task<List<GlobalSearchItem>> Compare(
            string term, ImmutableList<TaskInfo> current, bool expectedFts, int limit = 20)
        {
            var candidates = projection.Candidates(current, term);
            Assert.Equal(expectedFts, candidates is not null);
            var expected = files.Service.MatchTaskCards(candidates ?? (IEnumerable<TaskInfo>)current,
                term, limit, files.Colors).Where(allowed).ToList();

            var parameters = $"?domains=tasks&limit={limit}&q={Uri.EscapeDataString(term)}";
            var ct = CancellationToken.None;
            var ordinary = await client.GetFromJsonAsync<GlobalSearchResponse>("/api/search" + parameters, ct);
            Assert.NotNull(ordinary);
            Assert.Empty(ordinary.Errors);
            Assert.Equal(expected, ordinary.Tasks.ToList());

            var stream = await client.GetStringAsync("/api/search/stream" + parameters, ct);
            var frame = Assert.Single(stream.Split("\n\n").Where(frame => frame.StartsWith("event: tasks\n", StringComparison.Ordinal)));
            var tasks = JsonSerializer.Deserialize<GlobalSearchTasksFrame>(
                frame[(frame.IndexOf("data: ", StringComparison.Ordinal) + "data: ".Length)..], JsonSerializerOptions.Web);
            Assert.NotNull(tasks);
            Assert.Null(tasks.Error);
            Assert.Equal(expected, tasks.Items.ToList());
            return expected;
        }
    }

    [Fact]
    public void Locked_prompt_does_not_hide_other_cards_or_stay_cached_after_release()
    {
        var folder = Seed("Alpha", "busy", "AGT-7", "Busy card", TaskStates.Ready, "needle");
        File.WriteAllText(Path.Combine(folder, "status.md"), "available status");
        Seed("Alpha", "other", "AGT-8", "Other card", TaskStates.Ready, "needle");
        var files = new SearchFixture(_root, "Alpha");
        var cards = files.Scanner.ScanAllAutomationJobsWithArchive();

        using (File.Open(Path.Combine(folder, "prompt.md"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var matches = files.Service.MatchTaskCards(cards, "needle", 20, files.Colors);
            Assert.Equal("Other card", Assert.Single(matches).Title);
            Assert.Equal("Busy card", Assert.Single(files.Service.MatchTaskCards(cards, "available status", 20, files.Colors)).Title);
        }

        Assert.Equal(2, files.Service.MatchTaskCards(cards, "needle", 20, files.Colors).Count);
    }

    [Fact]
    public void Large_snapshot_handles_long_literal_queries_and_ranks_the_exact_card_first()
    {
        var files = new SearchFixture(_root, "Alpha");
        var cards = Enumerable.Range(1, 5000).Select(i => new TaskInfo
        {
            Key = $"AGT-{i}", TaskKey = $"Alpha/{i}", ProjectName = "Alpha",
            Title = $"Über \"Plan\" {i}", FolderPath = Path.Combine(_root, i.ToString()),
            LastActivity = Stamp(1).AddMinutes(i),
        }).ToArray();

        Assert.Empty(files.Service.MatchTaskCards([], "AGT-42", 20, files.Colors));
        Assert.Empty(files.Service.MatchTaskCards(cards, new string('x', 8192), 20, files.Colors));
        var titles = files.Service.MatchTaskCards(cards, "über \"plan\"", 20, files.Colors);
        Assert.Equal(20, titles.Count);
        Assert.Equal("AGT-42", Assert.Single(files.Service.MatchTaskCards(cards, "agt42", 1, files.Colors)).ReferenceKey);
    }

    [Fact]
    public void Candidate_budget_falls_back_and_verification_preserves_snapshot_order()
    {
        for (var i = 0; i < 12; i++)
            Seed("Alpha", $"common-{i}", $"AGT-{i}", $"Common {i}", TaskStates.Ready,
                i < 2 ? "Stable sparse phrase" : "Generic text");
        Seed("Alpha", "false-positive", "AGT-55", "Ordinary title", TaskStates.Ready, "needle");

        var files = new SearchFixture(_root, "Alpha");
        var cards = files.Scanner.ScanAllAutomationJobsWithArchive().ToImmutableList();
        using var projection = new TaskSearchProjectionPrototype(Path.Combine(_root, "shadow.db"), cards, files.Indexes);
        Assert.Equal(13, cards.Count);

        Assert.Null(projection.Candidates(cards, "omm"));
        var sparse = Assert.IsType<List<TaskInfo>>(projection.Candidates(cards, "sparse"));
        Assert.Equal(2, sparse.Count);
        Assert.Equal(files.Service.MatchTaskCards(cards, "sparse", 20, files.Colors),
            files.Service.MatchTaskCards(sparse, "sparse", 20, files.Colors));

        // The extra normalized phrase can hit text even though only keys get
        // normalized by the production verifier.
        var falsePositive = Assert.IsType<List<TaskInfo>>(projection.Candidates(cards, "need-le"));
        Assert.Equal("false-positive", Assert.Single(falsePositive).Id);
        Assert.Empty(files.Service.MatchTaskCards(falsePositive, "need-le", 20, files.Colors));
    }

    private string Seed(string project, string id, string key, string title, string state, string prompt,
        string status = "", bool fixture = false)
    {
        var folder = Path.Combine(_root, project, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title, state, fixture, ownerClientId = "local-default",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), prompt);
        File.WriteAllText(Path.Combine(folder, "status.md"), status);
        var stamp = Stamp(project == "Beta" ? 9 : id == "same" ? 8 : id == "substring" ? 10 : 1);
        foreach (var path in Directory.EnumerateFiles(folder)) File.SetLastWriteTimeUtc(path, stamp);
        Directory.SetLastWriteTimeUtc(folder, stamp);
        return folder;
    }

    private static DateTime Stamp(int day) => new(2026, 11, day, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    internal sealed class SearchFixture
    {
        public SearchFixture(string root, params string[] projects)
        {
            var settings = new Dictionary<string, string?> { ["TaskRepository"] = root };
            for (var i = 0; i < projects.Length; i++)
            {
                settings[$"WatchPaths:{i}:Name"] = projects[i];
                settings[$"WatchPaths:{i}:Path"] = Path.Combine(root, projects[i]);
            }
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            Registry = new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance);
            foreach (var name in projects)
                Registry.EnsureProjectForStorage(Path.Combine(root, name), name, DefaultWorkspace.Id);
            var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration);
            Scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance, summary);
            var git = new GitService(NullLogger<GitService>.Instance, Scanner, configuration);
            Indexes = new GlobalSearchIndexes(configuration, git, NullLogger<GlobalSearchIndexes>.Instance);
            var docs = new ProjectDocsService(Scanner, Registry, NullLogger<ProjectDocsService>.Instance, git);
            Service = new GlobalSearchService(Scanner, Indexes, Registry, docs, NullLogger<GlobalSearchService>.Instance);
            Colors = projects.ToDictionary(name => name, _ => "#6e6e6e", StringComparer.OrdinalIgnoreCase);
        }

        public ProjectRegistry Registry { get; }
        public TaskScannerService Scanner { get; }
        public GlobalSearchIndexes Indexes { get; }
        public GlobalSearchService Service { get; }
        public IReadOnlyDictionary<string, string> Colors { get; }
    }
}
