using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5785: <c>GET /api/projects/{project}/impacted-tests/cards</c> and
/// <c>.../cards/{cardKey}</c> read only a card's already-stored selection audit: no replanning,
/// no git process. Structured (<see cref="ImpactedTestSelectionAudit"/>), legacy (free-text
/// "fast .NET review:" reasons from before this field existed) and no-match modes are covered,
/// along with the 60-day missed-fault correlation and the two routes' permission.
/// </summary>
public sealed class ImpactedTestsEndpointsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "impacted-tests-endpoint-" + Guid.NewGuid().ToString("N"));

    private string Tasks => Path.Combine(_root, ".orchestrator", "jobs");

    public ImpactedTestsEndpointsTests() => Directory.CreateDirectory(Tasks);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Both_routes_use_the_same_permission_as_the_review_report()
    {
        Assert.Equal(IamPermissions.ProjectRead,
            RoutePermissionCatalog.Resolve("GET", "/api/projects/{}/impacted-tests/cards")?.Permission);
        Assert.Equal(IamPermissions.ProjectRead,
            RoutePermissionCatalog.Resolve("GET", "/api/projects/{}/impacted-tests/cards/{}")?.Permission);
    }

    [Fact]
    public async Task Structured_mode_reports_the_stored_rows_and_replays_the_cut_at_every_limit()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Add pricing rule");
        var audit = new TestSelectionAudit
        {
            ImpactedTests = new ImpactedTestSelectionAudit
            {
                TimeLimitMinutes = 10,
                TotalMatchedFiles = 3,
                Files =
                [
                    new() { Path = "backend.Tests/PricingTests.cs", Project = "backend.Tests", Order = 0, PartOfChange = true, EstimatedSeconds = 1.0m, Cases = 2, Classes = ["Demo.PricingTests"] },
                    new() { Path = "backend.Tests/CheapTests.cs", Project = "backend.Tests", Order = 1, PartOfChange = false, EstimatedSeconds = 30.0m, Cases = 5, Classes = ["Demo.CheapTests"] },
                    new() { Path = "backend.Tests/ExpensiveTests.cs", Project = "backend.Tests", Order = 2, PartOfChange = false, EstimatedSeconds = 900.0m, Cases = 40, Classes = ["Demo.ExpensiveTests"] },
                ],
            },
        };
        WriteGate(card.Folder, 1, "gate-1", Now.AddHours(-1), audit);

        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        Assert.Equal((card.Identity, "Add pricing rule", "structured"),
            (payload.GetProperty("cardKey").GetString(), payload.GetProperty("title").GetString(), payload.GetProperty("mode").GetString()));
        var files = payload.GetProperty("audit").GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(3, files.Length);
        Assert.Equal("backend.Tests/PricingTests.cs", files[0].GetProperty("path").GetString());

        var limits = payload.GetProperty("limits").EnumerateArray()
            .ToDictionary(row => row.GetProperty("limitMinutes").GetInt32());
        Assert.Equal([2, 5, 10, 20], limits.Keys.Order());
        Assert.True(limits[10].GetProperty("isReviewLimit").GetBoolean());
        Assert.False(limits[2].GetProperty("isReviewLimit").GetBoolean());

        // The mandatory file plus the cheap optional one (31 s) fit every limit; the expensive
        // one (900 s) needs the full 1200 s budget of the 20-minute limit once the cheap file's
        // own cost is spent. DotNetReviewCut.Selected is the single function both the planner
        // and this endpoint call, so this also proves they agree.
        foreach (var limit in new[] { 2, 5, 10 })
            Assert.Equal((2, 1, 31.0m), (limits[limit].GetProperty("filesRun").GetInt32(),
                limits[limit].GetProperty("filesWaiting").GetInt32(), limits[limit].GetProperty("runSeconds").GetDecimal()));
        Assert.Equal((3, 0, 931.0m), (limits[20].GetProperty("filesRun").GetInt32(),
            limits[20].GetProperty("filesWaiting").GetInt32(), limits[20].GetProperty("runSeconds").GetDecimal()));
        Assert.All(limits.Values, row => Assert.Equal(3, row.GetProperty("filesMatched").GetInt32()));
    }

    [Fact]
    public async Task Exact_two_minute_group_returns_the_same_paths_and_totals_on_the_wire()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Exact fit");
        var files = new[] { 119.4m, 0.1m, 0.2m, 0.3m }.Select((cost, index) =>
            new ImpactedTestFileAudit
            {
                Path = $"Tests/Part{index}.cs", Order = index == 0 ? 1 : 2, EstimatedSeconds = cost,
                MatchedTypes = [new("Store", 4)],
            }).ToArray();
        WriteGate(card.Folder, 1, "gate-fit", Now, new TestSelectionAudit
        {
            ImpactedTests = new() { Files = files, TotalMatchedFiles = files.Length },
        });
        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        var result = payload.GetProperty("limits").EnumerateArray().Single(row => row.GetProperty("limitMinutes").GetInt32() == 2);
        Assert.Equal(120m, result.GetProperty("runSeconds").GetDecimal());
        Assert.Equal(4, result.GetProperty("filesRun").GetInt32());
        Assert.Equal(DotNetReviewCut.Selected(files, 2).Order(StringComparer.Ordinal),
            result.GetProperty("selectedPaths").EnumerateArray().Select(entry => entry.GetString()).Order(StringComparer.Ordinal));
        var row = payload.GetProperty("audit").GetProperty("files")[0];
        Assert.Equal(119.4m, row.GetProperty("estimatedSeconds").GetDecimal());
        Assert.False(row.GetProperty("partOfChange").GetBoolean());
        Assert.Equal(4, row.GetProperty("matchedTypes")[0].GetProperty("testFileCount").GetInt32());
    }

    [Fact]
    public async Task Incomplete_reasons_preserve_known_shadow_decisions_and_replay_only_missing_rows()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Partially recorded review");
        WriteGate(card.Folder, 1, "gate-partial", Now, new TestSelectionAudit
        {
            ImpactedTests = new()
            {
                TotalMatchedFiles = 3,
                Files =
                [
                    new() { Path = "Selected.cs", Order = 1, EstimatedSeconds = 710m },
                    new() { Path = "Deferred.cs", Order = 2, EstimatedSeconds = 1m, Selected = false },
                    new() { Path = "Unknown.cs", Order = 3, EstimatedSeconds = 10m },
                ],
            },
            Reasons = ["fast .NET review: selected Selected.cs (estimated 710.0 s)",
                "fast .NET review: deferred Unknown.cs (estimated invalid s)"],
        });

        var result = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        var actual = result.GetProperty("limits").EnumerateArray().Single(limit => limit.GetProperty("isReviewLimit").GetBoolean());
        Assert.Equal(["Selected.cs", "Unknown.cs"], actual.GetProperty("selectedPaths").EnumerateArray()
            .Select(path => path.GetString()!).ToArray());
        Assert.Equal(720m, actual.GetProperty("runSeconds").GetDecimal());
    }

    [Fact]
    public async Task Legacy_mode_recovers_path_and_seconds_from_free_text_reasons_when_impacted_tests_is_null()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Old review");
        var audit = new TestSelectionAudit
        {
            Reasons =
            [
                "fast .NET review: time budget selected 1 optional files (estimated 2.5 s), 1 deferred to the post-merge routine suite (estimated 4.0 s), limit 600 s.",
                "fast .NET review: selected backend.Tests/OldTests.cs (estimated 2.5 s)",
                "fast .NET review: deferred backend.Tests/OtherTests.cs (estimated 4.0 s)",
            ],
        };
        WriteGate(card.Folder, 1, "gate-2", Now.AddHours(-1), audit);

        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");

        Assert.Equal("legacy", payload.GetProperty("mode").GetString());
        var files = payload.GetProperty("audit").GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(["backend.Tests/OldTests.cs", "backend.Tests/OtherTests.cs"], files.Select(f => f.GetProperty("path").GetString()));
        Assert.Equal([2.5m, 4.0m], files.Select(f => f.GetProperty("estimatedSeconds").GetDecimal()));
        Assert.Equal([false, false], files.Select(f => f.GetProperty("partOfChange").GetBoolean()));
    }

    [Fact]
    public async Task No_match_mode_is_reported_when_no_reasons_describe_a_matched_file()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "No .NET match");
        WriteGate(card.Folder, 1, "gate-3", Now.AddHours(-1), new TestSelectionAudit
        {
            Reasons = ["fast .NET review: time budget selected 0 optional files (estimated 0.0 s), 0 deferred to the post-merge routine suite (estimated 0.0 s), limit 600 s."],
        });

        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");

        Assert.Equal("noMatch", payload.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("audit").ValueKind);
        Assert.Empty(payload.GetProperty("limits").EnumerateArray());

        using var missing = await client.GetAsync($"/api/projects/{project.Id}/impacted-tests/cards/nope-does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var noProject = await client.GetAsync($"/api/projects/Nowhere/impacted-tests/cards/{card.Identity}");
        Assert.Equal(HttpStatusCode.NotFound, noProject.StatusCode);
    }

    [Fact]
    public async Task List_returns_only_cards_with_a_reviewed_dotnet_change_newest_first_and_filters_by_search()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var hasStructured = SeedCard(factory, "Has a dotnet review");
        WriteGate(hasStructured.Folder, 1, "gate-10", Now.AddHours(-3), new TestSelectionAudit
        {
            ImpactedTests = new ImpactedTestSelectionAudit
            {
                TotalMatchedFiles = 1,
                Files = [new() { Path = "backend.Tests/A.cs", Order = 1, EstimatedSeconds = 1.0m, Classes = ["Demo.A"] }],
            },
        });
        var hasLegacy = SeedCard(factory, "Has only a legacy dotnet review");
        WriteGate(hasLegacy.Folder, 1, "gate-11", Now.AddHours(-1), new TestSelectionAudit
        {
            Reasons = ["fast .NET review: selected backend.Tests/B.cs (estimated 1.0 s)"],
        });
        var hasNone = SeedCard(factory, "No dotnet review at all");
        WriteGate(hasNone.Folder, 1, "gate-12", Now.AddHours(-2), new TestSelectionAudit { Reasons = ["frontend: ran the Angular suite"] });

        var all = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards");
        var keys = all.GetProperty("cards").EnumerateArray().Select(row => row.GetProperty("cardKey").GetString()).ToArray();
        Assert.Equal([hasLegacy.Identity, hasStructured.Identity], keys);

        var filtered = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards?search={hasStructured.Identity.ToLowerInvariant()}");
        Assert.Equal([hasStructured.Identity], filtered.GetProperty("cards").EnumerateArray().Select(row => row.GetProperty("cardKey").GetString()));
    }

    [Fact]
    public async Task Earlier_red_tests_within_60_days_are_matched_to_their_file_and_counted_per_limit()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Earlier red test fixture");
        var other = SeedCard(factory, "A different card");
        WriteGate(card.Folder, 1, "gate-20", Now.AddHours(-1), new TestSelectionAudit
        {
            ImpactedTests = new ImpactedTestSelectionAudit
            {
                TimeLimitMinutes = 10,
                TotalMatchedFiles = 2,
                Files =
                [
                    new() { Path = "backend.Tests/CheapTests.cs", Order = 1, EstimatedSeconds = 1.0m, Classes = ["Demo.CheapTests"] },
                    new() { Path = "backend.Tests/ExpensiveTests.cs", Order = 2, EstimatedSeconds = 900.0m, Classes = ["Demo.ExpensiveTests"] },
                ],
            },
        });
        // The figure judges the chosen time limit itself, not only the card on screen: a fault
        // another card caused is still eligible, matched against that other card's own stored
        // selection — here a cheap file that fits every limit.
        WriteGate(other.Folder, 1, "gate-21", Now.AddHours(-1), new TestSelectionAudit
        {
            ImpactedTests = new ImpactedTestSelectionAudit
            {
                TimeLimitMinutes = 10,
                TotalMatchedFiles = 1,
                Files = [new() { Path = "backend.Tests/OtherCheapTests.cs", Order = 1, EstimatedSeconds = 1.0m, Classes = ["Demo.CheapTests"] }],
            },
        });
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        store.UpdateIncidents(project.Id, _ =>
        [
            Fault("Demo.CheapTests.Case_fails", card.Identity, "run-1", Now.AddDays(-5)),
            Fault("Demo.ExpensiveTests.Case_fails", card.Identity, "run-2", Now.AddDays(-10)),
            // Older than 60 days: excluded.
            Fault("Demo.CheapTests.Old_case", card.Identity, "run-3", Now.AddDays(-61)),
            // A different card's fault: still included, matched against that card's own audit.
            Fault("Demo.CheapTests.Other_card", other.Identity, "run-4", Now.AddDays(-5)),
        ]);

        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");

        var redTests = payload.GetProperty("redTests").EnumerateArray().ToArray();
        Assert.Equal(2, redTests.Length);
        Assert.Equal(2, redTests.Select(row => row.GetProperty("incidentId").GetString()).Distinct().Count());
        Assert.DoesNotContain(redTests, row => row.GetProperty("testName").GetString() == "Demo.CheapTests.Other_card");
        var cheap = Assert.Single(redTests, row => row.GetProperty("testName").GetString() == "Demo.CheapTests.Case_fails");
        Assert.Equal("backend.Tests/CheapTests.cs", cheap.GetProperty("matchedFilePath").GetString());
        Assert.True(cheap.GetProperty("limits").EnumerateArray().All(row => row.GetProperty("found").GetBoolean()));
        var expensive = Assert.Single(redTests, row => row.GetProperty("testName").GetString() == "Demo.ExpensiveTests.Case_fails");
        var expensiveLimits = expensive.GetProperty("limits").EnumerateArray()
            .ToDictionary(row => row.GetProperty("limitMinutes").GetInt32(), row => row.GetProperty("found").GetBoolean());
        Assert.Equal((false, true), (expensiveLimits[10], expensiveLimits[20]));
        Assert.Equal(3, payload.GetProperty("earlierRedMatched").GetInt32());
        var limits = payload.GetProperty("limits").EnumerateArray()
            .ToDictionary(row => row.GetProperty("limitMinutes").GetInt32(), row => row.GetProperty("earlierRedCaught").GetInt32());
        Assert.Equal((2, 3), (limits[10], limits[20]));

        var clean = SeedCard(factory, "No faults on this card");
        WriteGate(clean.Folder, 1, "gate-22", Now, new TestSelectionAudit
        {
            ImpactedTests = new() { TotalMatchedFiles = 1, Files =
                [new() { Path = "CleanTests.cs", Order = 1, Classes = ["Demo.CheapTests"] }] },
        });
        var cleanPayload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{clean.Identity}");
        Assert.Empty(cleanPayload.GetProperty("redTests").EnumerateArray());
        Assert.Equal(3, cleanPayload.GetProperty("earlierRedMatched").GetInt32());
        Assert.Equal(2, cleanPayload.GetProperty("limits").EnumerateArray().Single(row =>
            row.GetProperty("isReviewLimit").GetBoolean()).GetProperty("earlierRedCaught").GetInt32());

        static PostMergeIncident Fault(string test, string card, string run, DateTimeOffset red)
            => new("fp-" + run, "repair", "FixForward", red, null, "merge", [test], [], OriginalTaskId: card)
            {
                TestId = test,
                MissedFault = new(PostMergeMissedFaultReasons.NotSelected, test, card, run == "run-4" ? "gate-21" : "gate-20", null, run, "merge", red),
            };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shadow_selection_keeps_over_budget_files_and_small_deferrals_as_recorded(bool structured)
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Shadow decisions");
        WriteGate(card.Folder, 1, "gate-shadow", Now, new TestSelectionAudit
        {
            ImpactedTests = structured ? new()
            {
                TotalMatchedFiles = 2,
                Files = [new() { Path = "A.cs", Order = 1, EstimatedSeconds = 701m },
                    new() { Path = "B.cs", Order = 2, EstimatedSeconds = 1m }],
            } : null,
            Reasons =
            [
                "fast .NET review: time budget selected 1 optional files (estimated 701.0 s), 1 deferred to the post-merge routine suite (estimated 1.0 s), limit 600 s.",
                "fast .NET review: selected A.cs (estimated 701.0 s)",
                "fast .NET review: deferred B.cs (estimated 1.0 s)",
            ],
        });
        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        var actual = payload.GetProperty("limits").EnumerateArray().Single(row => row.GetProperty("isReviewLimit").GetBoolean());
        Assert.Equal(701m, actual.GetProperty("runSeconds").GetDecimal());
        Assert.Equal("A.cs", Assert.Single(actual.GetProperty("selectedPaths").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Capped_audit_prioritises_selected_files_and_keeps_real_totals()
    {
        var optional = Enumerable.Range(1, 502).Select(i =>
            new DotNetReviewFile("Tests", $"{i}.cs", [$"T{i}"], [], i == 1 ? 800000 : 1000)
            { Order = i }).ToArray();
        var budget = new DotNetReviewBudget(optional[1..], optional[..1]) { Ranked = optional };
        DotNetFastReviewCandidates projectFiles = new("Tests", [], new Dictionary<string, string[]>(), [],
            new Dictionary<string, string[]>(), optional, new Dictionary<string, int>());
        var audit = PerCardVerifyPlanner.BuildImpactedTestsAudit([projectFiles], budget,
            budget.Selected.SelectMany(file => file.Classes.Select(name => (file.Project, name))).ToHashSet(), [])!;
        Assert.Equal(500, audit.Files.Count);
        Assert.DoesNotContain(audit.Files, file => file.Path == "1.cs");
        Assert.Equal(502, audit.TotalMatchedFiles);
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Large review");
        WriteGate(card.Folder, 1, "gate-cap", Now, new TestSelectionAudit { ImpactedTests = audit });
        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        var limits = payload.GetProperty("limits").EnumerateArray().ToDictionary(row => row.GetProperty("limitMinutes").GetInt32());
        Assert.Equal(501, limits[10].GetProperty("filesRun").GetInt32());
        Assert.Equal(1, limits[10].GetProperty("filesWaiting").GetInt32());
        Assert.Equal(501m, limits[10].GetProperty("runSeconds").GetDecimal());
        Assert.Equal(1301m, limits[10].GetProperty("totalSeconds").GetDecimal());
        Assert.Equal(500, limits[2].GetProperty("filesMatched").GetInt32());
        Assert.Equal(500m, limits[2].GetProperty("totalSeconds").GetDecimal());
        Assert.Equal(120, limits[2].GetProperty("selectedPaths").GetArrayLength());
    }

    [Fact]
    public async Task Legacy_mode_preserves_the_recorded_selected_and_deferred_decision_at_the_review_limit()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Legacy partial-class deferral");
        WriteGate(card.Folder, 1, "gate-40", Now.AddHours(-1), new TestSelectionAudit
        {
            Reasons =
            [
                "fast .NET review: time budget selected 1 optional files (estimated 100.0 s), 2 deferred to the post-merge routine suite (estimated 800.0 s), limit 600 s.",
                "fast .NET review: selected backend.Tests/CheapTests.cs (estimated 100.0 s)",
                // Two parts of one partial class the review deferred together (combined 800 s
                // exceeds the 500 s left after the selected file): the free-text reasons record
                // each part on its own line with no shared group, so naively replaying them one
                // file at a time would wrongly let the first 400 s part fit in the 500 s left over.
                "fast .NET review: deferred backend.Tests/BigTests.Part1.cs (estimated 400.0 s)",
                "fast .NET review: deferred backend.Tests/BigTests.Part2.cs (estimated 400.0 s)",
            ],
        });

        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");

        Assert.Equal("legacy", payload.GetProperty("mode").GetString());
        var limits = payload.GetProperty("limits").EnumerateArray()
            .ToDictionary(row => row.GetProperty("limitMinutes").GetInt32());
        Assert.True(limits[10].GetProperty("isReviewLimit").GetBoolean());
        Assert.Equal((1, 2, 100.0m), (limits[10].GetProperty("filesRun").GetInt32(),
            limits[10].GetProperty("filesWaiting").GetInt32(), limits[10].GetProperty("runSeconds").GetDecimal()));
        Assert.Equal(900.0m, limits[10].GetProperty("totalSeconds").GetDecimal());
    }

    [Fact]
    public void LegacyAudit_keeps_decisions_without_inventing_a_rank()
    {
        var audit = new TestSelectionAudit
        {
            Reasons =
            [
                "fast .NET review: time budget selected 1 optional files (estimated 100.0 s), 2 deferred to the post-merge routine suite (estimated 800.0 s), limit 600 s.",
                "fast .NET review: selected backend.Tests/CheapTests.cs (estimated 100.0 s)",
                "fast .NET review: deferred backend.Tests/BigTests.Part1.cs (estimated 400.0 s)",
                "fast .NET review: deferred backend.Tests/BigTests.Part2.cs (estimated 400.0 s)",
            ],
        };

        var result = ImpactedTestsPolicy.LegacyAudit(audit);

        Assert.NotNull(result);
        Assert.Equal(3, result!.TotalMatchedFiles);
        Assert.Equal(900.0m, result.TotalSeconds);
        var byPath = result.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        Assert.True(byPath["backend.Tests/CheapTests.cs"].Selected);
        Assert.False(byPath["backend.Tests/BigTests.Part1.cs"].Selected);
        Assert.False(byPath["backend.Tests/BigTests.Part2.cs"].Selected);
    }

    [Fact]
    public void LegacyAudit_is_null_when_no_reason_describes_a_matched_file()
    {
        var audit = new TestSelectionAudit
        {
            Reasons = ["fast .NET review: time budget selected 0 optional files (estimated 0.0 s), 0 deferred to the post-merge routine suite (estimated 0.0 s), limit 600 s."],
        };

        Assert.Null(ImpactedTestsPolicy.LegacyAudit(audit));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Five_hundred_stored_files_answer_well_under_the_latency_budget()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var project = Project(factory);
        var card = SeedCard(factory, "Large audit");
        var files = Enumerable.Range(1, 500)
            .Select(index => new ImpactedTestFileAudit
            {
                Path = $"backend.Tests/Gen{index:D3}Tests.cs", Order = index, EstimatedSeconds = 1.0m, Cases = 1,
                Classes = [$"Demo.Gen{index:D3}Tests"],
                MatchedTypes = [new("Common", 500)],
            })
            .ToArray();
        WriteGate(card.Folder, 1, "gate-30", Now.AddHours(-1),
            new TestSelectionAudit { ImpactedTests = new() { TotalMatchedFiles = 500, Files = files } });

        // One cold call to page in the JIT and the file, then measure a warm one.
        await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards");
        var watch = Stopwatch.StartNew();
        var payload = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards/{card.Identity}");
        var list = await Get(client, $"/api/projects/{project.Id}/impacted-tests/cards");
        Assert.Single(list.GetProperty("cards").EnumerateArray());
        watch.Stop();

        Assert.Equal(500, payload.GetProperty("audit").GetProperty("files").GetArrayLength());
        Assert.True(watch.ElapsedMilliseconds < 250, $"Took {watch.ElapsedMilliseconds} ms.");
    }

    private static async Task<JsonElement> Get(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static ProjectRecord Project(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!;

    /// <summary>
    /// A completed card created through the real mutation path, so the scanner's index resolves
    /// it immediately (a hand-written task.json never bumps the index's mutation generation).
    /// </summary>
    private (string Identity, string Folder) SeedCard(WebApplicationFactory<Program> factory, string title)
    {
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        var id = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Title = title, WatchPath = Tasks, Agent = "claude", TargetState = TaskStates.Completed,
            RequiresIntegration = false,
        });
        Assert.NotNull(id);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(id!, Tasks);
        Assert.NotNull(card);
        return (card!.Key ?? card.Id, card.FolderPath);
    }

    /// <summary>The receipt that a local auto review writes to the card folder (AGT-5584 format).</summary>
    private void WriteGate(string folder, int index, string id, DateTimeOffset completed, TestSelectionAudit audit)
    {
        var steps = Path.Combine(folder, "post-steps");
        Directory.CreateDirectory(steps);
        File.WriteAllText(Path.Combine(steps, $"build-test-gate-{index}.log"),
            "verdict=Ok exit=0 signal=n/a durationMs=10\n"
            + "gateId=gate failureKind=None failureFingerprint=n/a\n"
            + $"gateRunId={id} startedAtUtc=n/a completedAtUtc={completed:O} verdictSource=Executed\n"
            + "--- test-selection.json ---\n"
            + JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true }) + "\n"
            + "--- process-evidence.json ---\n[]\n--- last-300-lines ---\n");
    }

    private WebApplicationFactory<Program> Factory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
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
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Tasks, "Project", DefaultWorkspace.Id);
        return factory;
    }
}
