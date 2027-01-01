using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class HoldScopePolicyTests
{
    [Fact]
    public void Active_hold_facts_exclude_report_only_lifted_and_expired_entries_and_preserve_exemptions()
    {
        // clock-independent: lifecycle admission uses the supplied fixed observation.
        var now = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var held = new ProjectTestQuarantine("quarantine-one", "Product.Tests.Isolated", "repair", DateOnly.MaxValue,
            null, "confirmed twice", "held", "system:post-merge", now, now.AddHours(24), "fingerprint", [],
            ["backend/Features/Pipeline/PostMerge"])
        { TestFile = "backend.Tests/IsolatedTests.cs", ConfirmedSuspectPaths = ["contracts/Suspect.cs"],
            AttributedRevertCardId = "revert", OwnerExemptCardIds = ["exempt"] };
        var facts = HoldScopePolicy.ActiveHolds([held, held with { Id = "report", Kind = "report-only" },
            held with { Id = "expired", ExpiresAtUtc = now }, held with { Id = "lifted", LiftedAtUtc = now }], now);
        var fact = Assert.Single(facts);
        Assert.Equal("quarantine-one", fact.QuarantineId);
        Assert.Equal(held.ExpiresAtUtc, fact.ExpiresAtUtc);
        Assert.Contains("backend.Tests/IsolatedTests.cs", fact.Files);
        Assert.Contains("quarantine-one", HoldScopePolicy.IntegrationBlock(["backend/Features/Pipeline/PostMerge/A.cs"], facts, "ordinary"));
        Assert.Null(HoldScopePolicy.IntegrationBlock(["frontend/A.ts"], facts, "ordinary"));
        foreach (var card in new[] { "repair", "revert", "exempt" })
            Assert.Null(HoldScopePolicy.IntegrationBlock(["backend/Features/Pipeline/PostMerge/A.cs"], facts, card));
        Assert.NotNull(HoldScopePolicy.IntegrationBlock(["contracts/Suspect.cs"], facts, "ordinary"));
    }

    [Theory]
    [InlineData("backend/Feature/A.cs", false)]
    [InlineData("backend/Feature/Sub/A.cs", true)]
    [InlineData("backend/FeatureOther/A.cs", true)]
    [InlineData("backend.Tests/FailingTests.cs", false)]
    [InlineData("contracts/Suspect.cs", false)]
    [InlineData("contracts/Other.cs", true)]
    public void Hold_covers_exact_directories_test_file_and_confirmed_suspect_files(string path, bool allowed)
    {
        var scope = HoldScopePolicy.Create("backend.Tests/FailingTests.cs", ["backend/Feature"],
            ["contracts/Suspect.cs"]);
        Assert.False(scope.Fallback);
        Assert.Equal(allowed, HoldScopePolicy.MayIntegrate([path], [new(scope, "repair")], "card"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(12, false)]
    [InlineData(13, true)]
    public void Empty_or_more_than_twelve_covering_folders_hold_only_the_test_folder(int count, bool fallback)
    {
        var folders = Enumerable.Range(0, count).Select(i => $"backend/Folder{i}").ToArray();
        var scope = HoldScopePolicy.Create("backend.Tests/Area/Test.cs", folders, ["contracts/Suspect.cs"]);
        Assert.Equal(fallback, scope.Fallback);
        Assert.Equal(fallback ? new[] { "backend.Tests/Area" } : folders, scope.CoveringFolders.ToArray());
        Assert.Equal(fallback, HoldScopePolicy.MayIntegrate(["backend/Folder0/A.cs"], [new(scope, "repair")], "card"));
        Assert.Equal(!fallback, HoldScopePolicy.MayIntegrate(["backend.Tests/Area/Neighbour.cs"], [new(scope, "repair")], "card"));
        Assert.True(HoldScopePolicy.MayIntegrate(["backend/Other/Nested/A.cs"], [new(scope, "repair")], "card"));
        Assert.False(HoldScopePolicy.MayIntegrate(["backend.Tests/Area/Test.cs"], [new(scope, "repair")], "card"));
        Assert.False(HoldScopePolicy.MayIntegrate(["contracts/Suspect.cs"], [new(scope, "repair")], "card"));
    }

    [Theory]
    // The test names no type.
    [InlineData(0, "backend/Features/Goals/GoalService.cs", true)]
    [InlineData(0, "backend.Tests/Other/OtherTests.cs", true)]
    [InlineData(0, "backend.Tests/Area/Sub/NestedTests.cs", true)]
    [InlineData(0, "backend.Tests/Area/FailingTests.cs", false)]
    [InlineData(0, "backend.Tests/Area/NeighbourTests.cs", false)]
    [InlineData(0, "contracts/Wire/Suspect.cs", false)]
    [InlineData(0, "contracts/Wire/Other.cs", true)]
    // The test names types in more folders than allowed.
    [InlineData(13, "backend/Folder3/A.cs", true)]
    [InlineData(13, "backend.Tests/Other/OtherTests.cs", true)]
    [InlineData(13, "backend.Tests/Area/FailingTests.cs", false)]
    [InlineData(13, "backend.Tests/Area/NeighbourTests.cs", false)]
    [InlineData(13, "contracts/Wire/Suspect.cs", false)]
    public void Fallback_hold_covers_test_file_its_folder_and_confirmed_suspects_only(int folders, string path, bool allowed)
    {
        var quarantine = Quarantine("backend.Tests/Area/FailingTests.cs",
            Enumerable.Range(0, folders).Select(i => $"backend/Folder{i}").ToArray(), ["contracts/Wire/Suspect.cs"]);
        var holds = HoldScopePolicy.ActiveHolds([quarantine], At);
        Assert.True(Assert.Single(holds).FallbackScope);
        Assert.Equal(allowed, HoldScopePolicy.IntegrationBlock([path], holds, "ordinary") is null);
    }

    [Fact]
    public void A_quarantine_stored_with_suite_areas_gets_the_narrow_scope_at_the_next_evaluation()
    {
        // Replays the PromptCoverageGuardTests quarantine of 21 December 2026, whose
        // suite-area fallback held backend, backend.Tests and docs for more than a day.
        var stored = Quarantine("backend.Tests/Architecture/PromptCoverageGuardTests.cs", [], [])
            with { SuiteAreas = ["backend", "backend.Tests", "docs"] };
        var holds = HoldScopePolicy.ActiveHolds([stored], At);

        var hold = Assert.Single(holds);
        Assert.Empty(hold.SuiteAreas);
        Assert.Equal(new[] { "backend.Tests/Architecture" }, hold.CoveringFolders);
        Assert.Null(HoldScopePolicy.IntegrationBlock(["backend/Features/Goals/GoalEndpoints.cs"], holds, "ordinary"));
        Assert.Null(HoldScopePolicy.IntegrationBlock(["docs/start/README.md"], holds, "ordinary"));
        Assert.Null(HoldScopePolicy.IntegrationBlock(["backend.Tests/GoalTests.cs"], holds, "ordinary"));
        Assert.Equal("Quarantine quarantine-one: AgentStudio.Tests.Guard holds backend.Tests/Architecture; repair repair.",
            HoldScopePolicy.IntegrationBlock(["backend.Tests/Architecture/OtherGuardTests.cs"], holds, "ordinary"));
        Assert.Equal("Quarantine quarantine-one: AgentStudio.Tests.Guard holds backend.Tests/Architecture/PromptCoverageGuardTests.cs; repair repair.",
            HoldScopePolicy.IntegrationBlock(["backend.Tests/Architecture/PromptCoverageGuardTests.cs"], holds, "ordinary"));
        Assert.Null(HoldScopePolicy.IntegrationBlock(["backend.Tests/Architecture/OtherGuardTests.cs"], holds, "repair"));
    }

    [Fact]
    public void A_fallback_quarantine_without_a_known_test_file_holds_only_its_suspects()
    {
        var holds = HoldScopePolicy.ActiveHolds([Quarantine(null, [], ["contracts/Suspect.cs"])
            with { SuiteAreas = [""] }], At);
        Assert.Empty(Assert.Single(holds).CoveringFolders);
        Assert.Equal(new[] { "contracts/Suspect.cs" }, holds[0].Files);
        Assert.Null(HoldScopePolicy.IntegrationBlock(["README.md"], holds, "ordinary"));
        Assert.Contains("holds contracts/Suspect.cs;", HoldScopePolicy.IntegrationBlock(["contracts/Suspect.cs"], holds, "ordinary"));
    }

    [Fact]
    public void Reason_names_a_held_covering_folder_or_the_repository_root()
    {
        var holds = HoldScopePolicy.ActiveHolds([Quarantine("RootTests.cs", ["backend/Feature"], [])], At);
        Assert.Equal("Quarantine quarantine-one: AgentStudio.Tests.Guard holds backend/Feature; repair repair.",
            HoldScopePolicy.IntegrationBlock(["backend/Feature/A.cs"], holds, "ordinary"));
        var root = HoldScopePolicy.ActiveHolds([Quarantine("RootTests.cs", [], [])], At);
        Assert.Contains("holds repository root;", HoldScopePolicy.IntegrationBlock(["Directory.Build.props"], root, "ordinary"));
    }

    [Fact]
    public void Only_fallback_quarantines_are_listed_as_not_proving_a_passing_delivery()
    {
        var holds = HoldScopePolicy.ActiveHolds([
            Quarantine("backend.Tests/Architecture/PromptCoverageGuardTests.cs", [], []),
            Quarantine("backend.Tests/ClearTests.cs", ["backend/Feature"], []) with { Id = "clear", Test = "Clear" },
        ], At);
        Assert.False(holds.Single(hold => hold.QuarantineId == "clear").FallbackScope);
        Assert.Equal(new[] { "AgentStudio.Tests.Guard@quarantine-one" }, HoldScopePolicy.UnprovenByFallback(holds));
        Assert.Empty(HoldScopePolicy.UnprovenByFallback([]));
    }

    private static readonly DateTimeOffset At = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private static ProjectTestQuarantine Quarantine(string? testFile, string[] coveringFolders, string[] suspects)
        => new("quarantine-one", "AgentStudio.Tests.Guard", "repair", DateOnly.MaxValue, null, "confirmed twice",
            "held", "system:post-merge", At, At.AddHours(24), "fingerprint", [], coveringFolders)
        { TestFile = testFile, ConfirmedSuspectPaths = suspects };

    [Theory]
    [InlineData("repair", true)]
    [InlineData("revert", true)]
    [InlineData("owner-exempt", true)]
    [InlineData("ordinary", false)]
    public void Exempt_cards_pass_their_hold(string card, bool allowed)
    {
        var scope = HoldScopePolicy.Create("tests/Test.cs", ["source"], []);
        Assert.Equal(allowed, HoldScopePolicy.MayIntegrate(["source/A.cs"],
            [new(scope, "repair", "revert", ["owner-exempt"])], card));
    }

    [Fact]
    public void An_exemption_from_one_hold_does_not_exempt_another()
    {
        var scope = HoldScopePolicy.Create("tests/Test.cs", ["source"], []);
        Assert.False(HoldScopePolicy.MayIntegrate(["source/A.cs"],
            [new(scope, "repair"), new(scope, "other-repair")], "repair"));
        Assert.True(HoldScopePolicy.MayIntegrate(["source/A.cs"], [], "ordinary"));
    }

    [Fact]
    public void Normalized_distinct_folders_determine_the_fallback_bound()
    {
        var scope = HoldScopePolicy.Create("tests\\Test.cs", Enumerable.Repeat("source\\Feature/", 13).ToArray(), []);
        Assert.False(scope.Fallback);
        Assert.False(HoldScopePolicy.MayIntegrate(["source/Feature/A.cs"], [new(scope, "repair")], "ordinary"));
        Assert.False(HoldScopePolicy.MayIntegrate(["tests/Test.cs"], [new(scope, "repair")], "ordinary"));
    }

    [Theory]
    [InlineData("source/A.cs", true)]
    [InlineData("source/B.cs", false)]
    [InlineData("source/A.cs/sub", false)]
    public void Later_first_parent_merge_is_coupled_only_by_file_overlap(string laterPath, bool coupled)
        => Assert.Equal(coupled, HoldScopePolicy.LaterMergeIsCoupled(["source/A.cs"], [laterPath]));

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(12, false)]
    [InlineData(13, true)]
    public void Runner_fallback_flag_matches_the_hold_scope_bound(int folders, bool fallback)
    {
        // RT-3: the runner records coveringFallback with the same rule Create applies.
        var covering = Enumerable.Range(0, folders).Select(i => $"source/F{i}").ToArray();
        Assert.Equal(fallback, HoldScopePolicy.UsesSuiteAreaFallback(covering));
        Assert.Equal(fallback, HoldScopePolicy.Create("tests/T.cs", covering, []).Fallback);
    }
}
