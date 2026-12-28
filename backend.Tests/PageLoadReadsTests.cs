using System.Net;
using System.Text;
using System.Text.Json;

using AgentStudio.Docs;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The small answers a page reads while it loads (AGT-5641): they say the same
/// as the full ones, and a person sees only the projects they may read.
/// </summary>
public sealed class PageLoadReadsTests(PageLoadReadsTests.ReadsHost host) : IClassFixture<PageLoadReadsTests.ReadsHost>
{
    private const string Mine = "Alpha";
    private const string Foreign = "Beta";
    private const string ScopeHeader = "X-Test-Only-Project";
    private const string Board = "/api/v1/studio/board?includeLegacyReviewLane=false";

    [Fact]
    public async Task Dossier_index_names_and_counts_like_the_full_overview_in_a_fraction_of_its_size()
    {
        var (fullBody, full) = await Read("/api/workbenches");
        var (indexBody, index) = await Read("/api/workbenches?view=index");

        Assert.Equal(["count", "items"], index.EnumerateObject().Select(property => property.Name));
        Assert.Equal(full.GetProperty("count").GetInt32(), index.GetProperty("count").GetInt32());
        var expected = full.GetProperty("items").EnumerateArray().Select(row =>
        {
            var workbench = row.GetProperty("workbench");
            return row.GetProperty("projectName").GetString() + "|" + string.Join('|', SharedDossierFields.Select(name => Text(workbench, name)));
        }).ToList();
        var actual = index.GetProperty("items").EnumerateArray().Select(row =>
            row.GetProperty("projectName").GetString() + "|" + string.Join('|', SharedDossierFields.Select(name => Text(row, name)))).ToList();
        Assert.Equal(2 * ReadsHost.DossiersPerProject, actual.Count);
        Assert.Equal(expected, actual);
        Assert.Contains(index.GetProperty("items").EnumerateArray(), row => row.GetProperty("openDecisionCount").GetInt32() == 1);
        Assert.True(indexBody.Length * 3 < fullBody.Length, $"index {indexBody.Length} bytes, full {fullBody.Length} bytes");
    }

    [Fact]
    public async Task Brief_board_keeps_totals_order_and_run_facts_and_leaves_out_the_card_faces()
    {
        var (pagedBody, paged) = await Read(Board);
        var (briefBody, brief) = await Read(Board + "&view=brief");

        Assert.Equal(paged.GetProperty("laneTotals").GetRawText(), brief.GetProperty("laneTotals").GetRawText());
        Assert.True(paged.TryGetProperty("laneReferences", out _));
        Assert.False(brief.TryGetProperty("laneReferences", out _));
        foreach (var lane in new[] { "ready", "humanReview", "completed" })
        {
            var cards = paged.GetProperty(lane).EnumerateArray().ToList();
            var small = brief.GetProperty(lane).EnumerateArray().ToList();
            Assert.NotEmpty(small);
            Assert.Equal(cards.Select(card => Text(card, "key")), small.Select(card => Text(card, "key")));
            foreach (var (card, picked) in cards.Zip(small))
                Assert.All(picked.EnumerateObject(), field => Assert.Equal(card.GetProperty(field.Name).GetRawText(), field.Value.GetRawText()));
        }
        // A card that waits for a person carries what its Decisions row reads.
        Assert.Equal("Short", Text(brief.GetProperty("humanReview")[0], "shortVersion"));
        Assert.False(brief.GetProperty("ready")[0].TryGetProperty("shortVersion", out _));
        Assert.True(briefBody.Length * 2 < pagedBody.Length, $"brief {briefBody.Length} bytes, paged {pagedBody.Length} bytes");
    }

    [Fact]
    public async Task Brief_board_has_its_own_validator_and_refuses_paging_and_unknown_views()
    {
        using var client = host.Factory.CreateClient();
        var paged = await BoardConditionalReadTests.GetAsync(client, Board);
        var brief = await BoardConditionalReadTests.GetAsync(client, Board + "&view=brief", paged.ETag);
        Assert.Equal(HttpStatusCode.OK, brief.Status);
        Assert.Equal(HttpStatusCode.NotModified, (await BoardConditionalReadTests.GetAsync(client, Board + "&view=brief", brief.ETag)).Status);
        foreach (var query in new[] { "&view=other", "&view=brief&full=true", "&view=brief&expand=completed:1", "&view=brief&card=Alpha%3A%3AX-1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await BoardConditionalReadTests.GetAsync(client, Board + query)).Status);
    }

    [Fact]
    public async Task Settings_of_one_project_and_of_the_board_repeat_the_full_answer()
    {
        var (_, all) = await Read("/api/projects/settings");
        var id = host.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Mine)!.Id;
        foreach (var address in new[] { Mine, "alpha", id })
        {
            var (_, one) = await Read("/api/projects/settings?project=" + address);
            var entry = Assert.Single(one.EnumerateObject());
            Assert.Equal(Mine, entry.Name);
            Assert.Equal(all.GetProperty(Mine).GetRawText(), entry.Value.GetRawText());
        }
        Assert.Empty((await Read("/api/projects/settings?project=Unknown")).Json.EnumerateObject());

        var (_, board) = await Read("/api/projects/settings?view=board");
        Assert.Equal(all.EnumerateObject().Select(entry => entry.Name), board.EnumerateObject().Select(entry => entry.Name));
        foreach (var entry in board.EnumerateObject())
        {
            Assert.Equal(["pickupMode", "laneSortStrategies"], entry.Value.EnumerateObject().Select(field => field.Name));
            Assert.All(entry.Value.EnumerateObject(), field =>
                Assert.Equal(all.GetProperty(entry.Name).GetProperty(field.Name).GetRawText(), field.Value.GetRawText()));
        }
    }

    [Fact]
    public async Task Git_inventory_answers_a_branch_picker_with_the_names_only()
    {
        Assert.Equal(["branches"], (await Read("/api/git/inventory?project=Alpha&view=branches")).Json.EnumerateObject().Select(field => field.Name));
        Assert.True((await Read("/api/git/inventory?project=Alpha")).Json.TryGetProperty("worktrees", out _));
    }

    [Theory]
    [InlineData("/api/projects/settings?view=")]
    [InlineData("/api/git/inventory?project=Alpha&view=")]
    public async Task An_unknown_view_is_refused_and_an_empty_one_is_the_full_answer(string url)
    {
        using var client = host.Factory.CreateClient();
        using var unknown = await client.GetAsync(url + "other");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var empty = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
    }

    [Theory]
    [InlineData("/api/workbenches?view=index")]
    [InlineData(Board + "&view=brief")]
    [InlineData("/api/projects/settings?view=board")]
    [InlineData("/api/projects/settings?project=" + Mine)]
    [InlineData("/api/projects/settings?project=" + Foreign)]
    public async Task A_person_with_one_project_sees_nothing_of_another(string url)
    {
        var (open, _) = await Read(url);
        var (scoped, json) = await Read(url, Mine);

        // Every generated name, key and path carries its project's name.
        Assert.DoesNotContain(Foreign, scoped, StringComparison.OrdinalIgnoreCase);
        if (url.EndsWith(Foreign, StringComparison.Ordinal))
        {
            Assert.Contains(Foreign, open);
            Assert.Empty(json.EnumerateObject());
            return;
        }
        Assert.Contains(Mine, scoped);
        if (json.TryGetProperty("laneTotals", out var totals))
            Assert.Equal(ReadsHost.CompletedPerProject, totals.GetProperty("completed").GetInt32());
        if (json.TryGetProperty("count", out var count))
            Assert.Equal(ReadsHost.DossiersPerProject, count.GetInt32());
    }

    private static readonly string[] SharedDossierFields =
        ["id", "key", "title", "status", "stateLabel", "column", "phase", "pattern", "valid", "entryPath", "updatedAtUtc", "openDecisionCount"];

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private async Task<(string Body, JsonElement Json)> Read(string url, string? onlyProject = null)
    {
        using var client = host.Factory.CreateClient();
        if (onlyProject is not null) client.DefaultRequestHeaders.Add(ScopeHeader, onlyProject);
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return (body, JsonSerializer.Deserialize<JsonElement>(body));
    }

    public sealed class ReadsHost() : BoardTestHost("page-load-reads-", Mine, Foreign)
    {
        public const int CompletedPerProject = 40;
        public const int DossiersPerProject = 6;

        protected override IEnumerable<KeyValuePair<string, string?>> Settings() => BoardConditionalReadTests.ClockSettings;

        public override async Task InitializeAsync()
        {
            foreach (var project in new[] { Mine, Foreign })
                for (var index = 0; index < DossiersPerProject; index++) WriteDossier(project, index);
            await base.InitializeAsync();
            var settings = Services.GetRequiredService<ProjectSettingsService>();
            foreach (var project in new[] { Mine, Foreign })
            {
                settings.SetMaxParallelism(project, 2);
                Services.GetRequiredService<WikiContentCache>().Preload(project);
            }
        }

        protected override void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<IStartupFilter>(new OneProjectPerson());
            services.AddSingleton(provider => new TaskIndexCache(
                provider.GetRequiredService<TaskScannerService>(),
                provider.GetRequiredService<ILogger<TaskIndexCache>>(),
                provider.GetRequiredService<IConfiguration>(),
                () => [.. Cards(Mine), .. Cards(Foreign)],
                timeProvider: provider.GetRequiredService<TimeProvider>()));
        }

        private IEnumerable<TaskInfo> Cards(string project) =>
        [
            .. Lane(project, TaskStates.Ready, 3),
            .. Lane(project, TaskStates.HumanReview, 2),
            .. Lane(project, TaskStates.Completed, CompletedPerProject),
        ];

        private IEnumerable<TaskInfo> Lane(string project, string state, int count)
        {
            var watchPath = WatchPath(project);
            var baseline = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            return Enumerable.Range(0, count).Select(index =>
            {
                var id = $"{project}-{state}-{index:D3}";
                var at = baseline.AddMinutes(index);
                return new TaskInfo
                {
                    Id = id, TaskKey = $"{watchPath}::{id}", Key = id, Title = $"Card {id}", State = state, Order = index,
                    ShortVersion = "Short", Agent = "codex", CreatedAt = baseline, EnteredLaneAt = at, LastActivity = at,
                    WatchPath = watchPath, ProjectName = project, FolderPath = Path.Combine(watchPath, state, id),
                };
            });
        }

        private void WriteDossier(string project, int index)
        {
            var id = $"{project.ToLowerInvariant()}-document-{index}";
            var folder = Directory.CreateDirectory(Path.Combine(WatchPath(project), "docs", id)).FullName;
            File.WriteAllText(Path.Combine(folder, "workbench.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id, title = $"{project} document {index}",
                summary = string.Join(' ', Enumerable.Repeat("The summary belongs to the page that shows it.", 20)),
                status = index % 2 == 0 ? "decision-pending" : "documented", phase = index % 2 == 0 ? "decision-ready" : null,
                updatedAt = $"2026-12-{10 + index}T09:00:00Z", entrypoint = "index.html", sourceTaskKeys = Array.Empty<string>(),
                openDecisions = new[] { new { id = "D1", title = "Question", question = "Which way?",
                    options = new Dictionary<string, string> { ["A"] = "One", ["B"] = "Two" }, recommended = "A", rationale = "Because." } },
            }));
            File.WriteAllText(Path.Combine(folder, "index.html"), "<!doctype html><html><head><title>Page</title></head><body><h1>Page</h1></body></html>");
        }

        /// <summary>Signs a request in as a person who may read only the named project.</summary>
        private sealed class OneProjectPerson : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, proceed) =>
                {
                    if (context.Request.Headers[ScopeHeader].ToString() is { Length: > 0 } name)
                    {
                        var project = context.RequestServices.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(name)!;
                        context.Items[AccessSecurityMiddleware.HumanPrincipalItem] =
                            GateEconomicsAccessTests.Principal(StudioRoles.Viewer, [project.Id]);
                    }
                    await proceed();
                });
                next(app);
            };
        }
    }
}
