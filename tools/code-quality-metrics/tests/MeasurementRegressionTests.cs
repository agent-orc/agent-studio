using Xunit;

namespace AgentStudio.CodeQualityMetrics.Tests;

public sealed class MeasurementRegressionTests
{
    private static MeasurementResult Measure(GitFixture fixture, string tip, string? baseline = null) =>
        MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, tip, baseline, null, SkipTrendBackfill: true));

    [Fact]
    public void Trend_preserves_legacy_points_and_attaches_each_measured_commit_to_its_bucket()
    {
        var today = new DateOnly(2026, 6, 1);
        var slots = Trend.BucketStarts(today);
        var legacy = new TrendPoint(slots[0], 80, 40, 4, 16, 1, 0);
        var current = new Trend.QuickTotals(100, 50, 5, 20, 1, 1, new string('1', 40));
        var backfill = current with { Commit = new string('2', 40) };

        var trend = Trend.Build(today, current, [legacy], date => date == slots[1] ? backfill : null);

        Assert.Collection(trend,
            point => Assert.Equal(legacy, point),
            point => Assert.Equal(backfill.Commit, point.Commit),
            point => Assert.Equal(current.Commit, point.Commit));
    }

    [Fact]
    public void Findings_without_a_deploy_are_current_only()
    {
        using var repo = new GitFixture();
        var result = Measure(repo, repo.Commit("large", ("app/A.cs", string.Concat(Enumerable.Repeat("if (x) return;\n", 81)))));
        Assert.All(result.Findings, finding => Assert.False(finding.IsNew || finding.IsFixed));
        Assert.Contains(result.Findings, finding => finding.Rule == RuleFindings.TooComplex);
    }

    [Fact]
    public void A_failed_git_diff_aborts_the_comparison()
    {
        using var repo = new GitFixture();
        var tip = repo.Commit("start", ("app/A.cs", "class A {}"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            MeasurementRunner.DiffPaths(repo.Reader(), new string('0', 40), tip));
        Assert.Contains("git diff", error.Message);
    }

    [Fact]
    public void Test_files_do_not_change_scores_and_tied_product_files_count_half()
    {
        using var repo = new GitFixture();
        repo.Commit("start", ("app/A.cs", "class A {}"), ("app/B.cs", "class B {}"),
            ("app/C.cs", "class C {}"), ("app/AuditTests.cs", "class T {}\nint i;"));
        var tip = repo.Commit("fix A", ("app/A.cs", "class A { int i; }"));
        var result = Measure(repo, tip);
        Assert.Equal(50, result.PointsToTrouble.Single(s => s.Metric == "lines").Score);
        Assert.Equal(100, result.PointsToTrouble.Single(s => s.Metric == "changes").Score);
    }

    [Fact]
    public void Heavy_links_keep_the_ring_connected_when_a_candidate_is_cut()
    {
        var ring = Rings.Compute("A", new Dictionary<string, List<(string, int)>>
        {
            ["X"] = [("Y", 15), ("Z", 1)],
            ["Y"] = [("Z", 16)],
            ["Z"] = [("X", 17)]
        });
        Assert.Empty(ring!.LinksToCut);
    }

    [Fact]
    public void Duplicate_windows_mark_both_copies_without_double_counting_overlap()
    {
        var lines = Enumerable.Range(1, 11).Select(i => $"Do({i});").ToArray();
        Assert.Equal(22, LineCounter.CountDuplicateLines([.. lines, "break;", .. lines.Select(s => " " + s)]));
        Assert.Equal(0, LineCounter.CountDuplicateLines([.. lines.Take(9), "break;", .. lines.Take(9)]));
    }

    [Fact]
    public void Method_complexity_includes_the_entry_path()
    {
        var body = string.Concat(Enumerable.Repeat("if (ready) return;", 15));
        var result = MethodAnalyzer.Analyze("public void Run() {" + body + "}");
        Assert.Equal(16, result.MostBranchesInMethod);
        Assert.Equal(1, result.MethodsOver15Branches);
    }

    [Fact]
    public void Only_applicable_aliases_resolve_and_test_imports_count_once()
    {
        using var repo = new GitFixture();
        const string config = """{"compilerOptions":{"paths":{"@shared/*":["src/*"]}}}""";
        var tip = repo.Commit("two apps",
            ("tsconfig.json", config), ("src/a.ts", "export class First {}"),
            ("app/tsconfig.json", config), ("app/src/a.ts", "export class Second {}"),
            ("app/tests.spec.ts", "import { Second } from '@shared/a'; import './src/a';"),
            ("other/tsconfig.json", "{}"),
            ("other/src/a.ts", "export class Third {}"),
            ("other/b.ts", "import '@shared/a'; // import './src/a';"));
        var result = Measure(repo, tip);
        Assert.Equal(["app/src/a.ts"], result.Files.Single(f => f.Path == "app/tests.spec.ts").Uses);
        Assert.Equal(["app/tests.spec.ts"], result.Files.Single(f => f.Path == "app/src/a.ts").TestFilesNamingIt);
        Assert.Empty(result.Files.Single(f => f.Path == "other/b.ts").Uses);
    }

    [Theory]
    [InlineData(SourceLanguage.TypeScript)]
    [InlineData(SourceLanguage.CSharp)]
    public void Branch_pattern_keeps_backticks_and_excludes_quotes_and_comments(SourceLanguage language)
    {
        Assert.Equal(1, LineCounter.CountBranches(string.Join('\n',
            LineCounter.Strip("don't\nif (x) return;\ndon't", language).Lines)));
        var code = LineCounter.Strip("if/*x*/when 'if' \"if\" // if\n`while` a?b:c a?.x a?[i] x??y x?:y && || catch case", language);
        Assert.Equal(9, LineCounter.CountBranches(string.Join('\n', code.Lines)));
    }

    [Fact]
    public void Test_links_use_visible_top_level_types_and_ignore_filename_matches()
    {
        using var repo = new GitFixture();
        var body = string.Concat(Enumerable.Repeat("if (true) return;\n", 81));
        var tip = repo.Commit("types",
            ("app/A/Something.cs", "namespace App;\npublic class Parent {\n public class Nested {}\n}"),
            ("app/B/Unrelated.cs", "namespace Lib;\npublic delegate void Handler();"),
            ("app/C/Shadow.cs", "namespace Elsewhere;\npublic class Shadow {}"),
            ("app/D/Global.cs", "global using Lib;"),
            ("app/D/Consumer.cs", "namespace App.Child;\npublic class Consumer { Parent p; Handler h; Nested n; }"),
            ("app.Tests/OtherTests.cs", "namespace App.Tests;\nclass Test { Parent p; Handler h; Nested n; }"),
            ("app.Tests/LocalTests.cs", "using Elsewhere;\nclass Shadow {}"),
            ("app/B/Name.cs", "namespace Lib;\npublic class Actual {\n" + body + "}"),
            ("app.Tests/NameTests.cs", "using Lib;\nclass Check { Name n; }"));
        var result = Measure(repo, tip);
        FileMetrics At(string path) => result.Files.Single(f => f.Path == path);
        Assert.Equal(["app/A/Something.cs", "app/B/Unrelated.cs"], At("app/D/Consumer.cs").Uses.Order());
        Assert.Equal(["app.Tests/OtherTests.cs"], At("app/A/Something.cs").TestFilesNamingIt);
        Assert.Empty(At("app/B/Unrelated.cs").TestFilesNamingIt);
        Assert.Empty(At("app/C/Shadow.cs").TestFilesNamingIt);
        Assert.Contains(result.Findings, f => f.Path == "app/B/Name.cs" && f.Rule == RuleFindings.NoDirectTest);
    }

    [Fact]
    public void Summary_includes_large_commits_but_file_changes_do_not()
    {
        var files = Enumerable.Range(0, 41).Select(i => $"{i}.cs").ToArray();
        var summary = ChangeHistory.Analyze([new GitLogEntry("a", default, "[api] hotfix: large", files)],
            files.ToHashSet(), _ => "part", _ => "feature");
        Assert.Equal(1, summary.Summary.Commits);
        Assert.Equal(1, summary.Summary.Repairs);
        Assert.Empty(summary.ChangesByFile);
        Assert.True(ChangeHistory.IsRepair("[api] revert migration"));
        Assert.False(ChangeHistory.IsRepair("prevent errors"));
    }

    [Fact]
    public void History_counts_removed_products_and_excludes_test_only_commits()
    {
        using var repo = new GitFixture();
        repo.Commit("repair old", ("app/Old.cs", "class Old {}"));
        repo.CommitRemoving("drop", "app/Old.cs");
        repo.Commit("tests", ("app/OnlyTests.cs", "class T {}"));
        var result = Measure(repo, repo.Commit("new", ("app/New.cs", "class Fresh {}")));
        Assert.Equal(new CommitHistorySummary(3, 1, 0), result.History);
    }

    [Fact]
    public void Feature_weights_count_distinct_importing_product_files()
    {
        using var repo = new GitFixture();
        var result = Measure(repo, repo.Commit("features",
            ("web/a/first.ts", "import '../b/one'; import '../b/two';"),
            ("web/a/test.spec.ts", "import '../b/one';"),
            ("web/b/one.ts", "import '../a/first';"),
            ("web/b/two.ts", "export class Two {}"),
            ("web/root.ts", "export class Root {}")));
        var ring = Assert.Single(result.Rings);
        Assert.Equal(1, Assert.Single(ring.LinksToCut).FileCount);
        Assert.Equal("web", result.Files.Single(f => f.Path == "web/root.ts").Feature);
    }
}
