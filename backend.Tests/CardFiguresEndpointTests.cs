using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5867: <c>GET /api/tasks/{id}/figures</c> shows what the reads behind the tabs answer, and starts no Git.</summary>
public sealed class CardFiguresEndpointTests(CardTestsEndpointTests.Board board) : IClassFixture<CardTestsEndpointTests.Board>
{
    private const string Query = "?project=demo";

    [Fact]
    public async Task Each_figure_equals_the_one_on_its_tab()
    {
        var figures = await Read<CardFiguresResponse>("/api/tasks/AGT-1/figures" + Query);

        var change = await Read<JsonElement>("/api/tasks/AGT-1/commits/files" + Query);
        var files = change.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal((files.Count, files.Sum(file => file.GetProperty("added").GetInt32()), files.Sum(file => file.GetProperty("removed").GetInt32())),
            (figures.Code!.Files, figures.Code.Added, figures.Code.Removed));
        Assert.Equal([(CardFileKinds.Server, 2), (CardFileKinds.Tests, files.Count - 2)], figures.Code.Kinds.Select(kind => (kind.Kind, kind.Files)));

        var tests = await Read<CardTestsView>("/api/tasks/AGT-1/tests" + Query);
        Assert.Equal((5, tests.Totals.NewTests, tests.Totals.Tests), (figures.Tests!.NewTests!.Value, figures.Tests.NewTests.Value, figures.Tests.Tests));
        Assert.Equal(tests.Totals.NewTests, figures.Tests.Kinds.Sum(kind => kind.NewTests));
        Assert.Equal(new CardCheckFigure(tests.Develop.Result, "develop", null), figures.Tests.Check);
        Assert.Equal((tests.Totals.CoveredLines, tests.Totals.Lines, tests.Coverage.Files.Count),
            (figures.Coverage!.CoveredLines, figures.Coverage.Lines, figures.Coverage.Files));

        var delivery = (await Read<JsonElement>("/api/tasks/AGT-1/details/delivery" + Query)).GetProperty("data");
        Assert.Equal((delivery.GetProperty("integrationBranch").GetString(), delivery.GetProperty("document").GetBoolean(),
                delivery.GetProperty("deploys").ValueKind != JsonValueKind.Null),
            (figures.Delivery.Branch, figures.Delivery.Document, figures.Delivery.Deploys));
        Assert.Equal(delivery.GetProperty("merge").ValueKind != JsonValueKind.Null, figures.Delivery.State == CardDeliveryFigureStates.Merged);

        var cost = await Read<CardCostResponse>("/api/projects/demo/token-usage/analysis/cards/AGT-1/cost");
        Assert.True(cost.CostUsd > 0);
        Assert.Equal((cost.Started, cost.CostUsd), (figures.Cost!.Started, figures.Cost.CostUsd!.Value));
        Assert.Equal(2, figures.Cost.Runs.Count);
        Assert.Equal(cost.CostUsd, figures.Cost.Runs.Sum() + figures.Cost.OtherUsd);
        Assert.Equal(cost.Parts.Single(part => part.Part == CardCostParts.Reviews).CostUsd, figures.Cost.OtherUsd);

        var times = (await Read<JsonElement>("/api/projects/demo/cycle-time/tasks/AGT-1")).GetProperty("phases");
        // The card is open, so both reads count on.
        Assert.InRange(times.GetProperty("seconds").GetDouble() - figures.Time!.Seconds, 0, 120);
        Assert.True(figures.Time.Open);
        Assert.Equal(figures.Time.Seconds, figures.Time.Totals.Sum(total => total.Seconds), 3);
        Assert.Equal(7200, figures.Time.Totals.Single(total => total.Phase == CardPhases.Waiting).Seconds);
        board.AssertNoSpawns();
    }

    [Fact]
    public async Task A_card_before_its_first_run_has_no_figures()
    {
        var figures = await Read<CardFiguresResponse>("/api/tasks/AGT-3/figures" + Query);

        Assert.Null(figures.Code);
        Assert.Equal((CardTestDeliveryStates.None, (int?)null, (CardCheckFigure?)null), (figures.Tests!.Delivery, figures.Tests.NewTests, figures.Tests.Check));
        Assert.Equal((CardDeliveryFigureStates.None, (DateTimeOffset?)null), (figures.Delivery.State, figures.Delivery.Since));
        Assert.Equal((false, (decimal?)null), (figures.Cost!.Started, figures.Cost.CostUsd));
        Assert.Null(figures.Time);
    }

    [Fact]
    public async Task A_session_without_the_usage_gets_no_cost()
    {
        await Read<CardFiguresResponse>("/api/tasks/AGT-1/figures" + Query);
        var card = board.Services.GetRequiredService<TaskScannerService>().FindJob("AGT-1")!;

        var project = board.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>().FindByStorageLocation(card.WatchPath)!;
        var (figures, _, _) = board.Services.GetRequiredService<CardFiguresReader>().Read(card, project.Id, null, withCost: false);

        Assert.Null(figures.Cost);
        Assert.NotNull(figures.Code);
    }

    [Fact]
    public async Task An_unknown_card_is_not_found()
    {
        using var response = await board.Client.GetAsync("/api/tasks/AGT-404/figures");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("backend/Cart.cs", CardFileKinds.Server)]
    [InlineData("frontend/src/app/cart.ts", CardFileKinds.Interface)]
    [InlineData("frontend/src/app/cart.scss", CardFileKinds.Interface)]
    [InlineData("frontend/src/app/cart.spec.ts", CardFileKinds.Tests)]
    [InlineData("backend.Tests/CartTests.cs", CardFileKinds.Tests)]
    [InlineData("docs/start/example.html", CardFileKinds.Other)]
    [InlineData("README.md", CardFileKinds.Other)]
    public void A_path_has_one_kind(string path, string kind) => Assert.Equal(kind, CardFiguresPolicy.KindOf(path));

    [Fact]
    public void The_delivery_names_the_last_step_the_change_reached()
    {
        DateTimeOffset At(int hour) => new(2026, 12, 28, hour, 0, 0, TimeSpan.Zero);
        var stop = new CardDeliveryStop(At(9), null, null, null, null, 0);
        var delivered = new CardDeliveryResponse(false, "develop", At(8), "pending", null, null,
            [new("AGT-1", "Card", false, [], [], [stop, stop]), new("AGT-2", "Repair", true, [], [], [stop])], null);
        var merged = delivered with { Merge = new(At(10), "sha", null), Deploys = new(false, null, new(true, 1), []) };
        var live = merged with { Deploys = new(true, "7", null, [new("7", "7", At(11), At(12), "succeeded", 1, null, null, true)]) };

        Assert.Equal(new("none", "develop", null, false, false, false, 3), CardFiguresPolicy.Delivery(delivered with { DeliveredAt = null }));
        Assert.Equal(new("delivered", "develop", At(8), false, false, false, 3), CardFiguresPolicy.Delivery(delivered));
        Assert.Equal(new("merged", "develop", At(10), false, true, false, 3), CardFiguresPolicy.Delivery(merged));
        Assert.Equal(new("live", "develop", At(12), false, true, false, 3), CardFiguresPolicy.Delivery(live));
        Assert.Equal(new("merged", "develop", At(10), true, false, true, 3), CardFiguresPolicy.Delivery(merged with
            { Document = true, Deploys = null, IntegrationStatus = IntegrationStatuses.NotApplicable }));
    }

    [Fact]
    public void Missing_git_facts_leave_only_their_own_figures_empty()
    {
        var change = new TaskChangeFiles { Files = [new("M", "backend/Cart.cs", null, 3, 1, false, false)], Added = 3, Removed = 1 };
        var delivery = new CardDeliveryResponse(false, "develop", null, null, null, null, [], null);
        var cost = new CardCostFigure(true, 2m, true, [2m], 0m);
        var times = new CardPhaseTimes(DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1), false, 60, [new(CardPhases.Waiting, 60)], []);

        var partial = CardFiguresPolicy.Figures(null, null, delivery, cost, times);
        Assert.Equal((null, null, null), (partial.Code, partial.Tests, partial.Coverage));
        Assert.Equal((CardDeliveryFigureStates.None, cost, 60d), (partial.Delivery.State, partial.Cost, partial.Time!.Seconds));

        var full = CardFiguresPolicy.Figures(new(change), Tested(), delivery, cost, times);
        Assert.Equal((1, 3, 1, CardFileKinds.Server), (full.Code!.Files, full.Code.Added, full.Code.Removed, full.Code.Kinds.Single().Kind));
        Assert.NotNull(full.Tests);
        Assert.NotNull(full.Coverage);
        Assert.NotEqual(partial.Revision, full.Revision);
        Assert.Null(CardFiguresPolicy.Figures(new(null), null, delivery, null, null).Code);
    }

    [Fact]
    public void The_check_is_the_one_after_the_merge_else_the_latest_round()
    {
        CardTestRound Round(int number, string result) => new(number, "rev", result, 1, 0, null, null, DateTimeOffset.UnixEpoch, []);
        var rounds = Tested() with { Rounds = [Round(1, CardCheckResults.TestFailed), Round(2, CardCheckResults.Passed)] };
        var merged = rounds with { Develop = new(CardDevelopStates.Checked, "develop", null, CardCheckResults.RedElsewhere) };

        Assert.Null(CardFiguresPolicy.Tests(Tested()).Check);
        Assert.Equal(new CardCheckFigure(CardCheckResults.Passed, null, 2), CardFiguresPolicy.Tests(rounds).Check);
        Assert.Equal(new CardCheckFigure(CardCheckResults.RedElsewhere, "develop", null), CardFiguresPolicy.Tests(merged).Check);
        Assert.Equal((CardTestDeliveryStates.Unavailable, (int?)null),
            (CardFiguresPolicy.Tests(rounds with { Delivery = CardTestDeliveryStates.Unavailable }).Delivery,
                CardFiguresPolicy.Tests(rounds with { Delivery = CardTestDeliveryStates.Unavailable }).NewTests));
    }

    private static CardTestsView Tested() => new(CardTestDeliveryStates.Ready, "sha", new(0, 0, 0, 0, 0, 0), [], [],
        new(CardDevelopStates.NotIntegrated, "develop", null), new(false, null, null, false, []));

    [Fact]
    public void The_revision_follows_the_shown_values_and_not_each_second()
    {
        CardFiguresResponse View(double seconds, int files) => CardFiguresPolicy.WithRevision(new("", new(files, 1, 0, []), null, null,
            new("none", "develop", null, false, false, false, 0), null, new(seconds, true, [new(CardPhases.Waiting, seconds)])));

        Assert.Equal(View(61, 2).Revision, View(75, 2).Revision);
        Assert.NotEqual(View(61, 2).Revision, View(121, 2).Revision);
        Assert.NotEqual(View(61, 2).Revision, View(61, 3).Revision);
    }

    /// <summary>The answer once the producer stored every missing Git fact.</summary>
    private async Task<T> Read<T>(string path)
    {
        for (var attempt = 0; attempt < 2400; attempt++)
        {
            using var response = await board.Client.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, path + ": " + await response.Content.ReadAsStringAsync());
            if (response.StatusCode == HttpStatusCode.OK) return (await response.Content.ReadFromJsonAsync<T>())!;
            await Task.Delay(25);
        }
        throw new TimeoutException(path + " stayed warming");
    }
}
