using AgentStudio.CodeQuality;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Git;
using AgentStudio.Review;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5862: the pure parts behind the structure of a card: parts, links and new things.</summary>
public sealed class CardStructureReadTests
{
    private const string Board = "server/backend/Board";
    private const string Runner = "server/backend/Runner";
    private static readonly DateTimeOffset At = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Parts_group_the_product_files_of_each_area_and_leave_out_tests_and_documents()
    {
        var view = CardParts.Build(
        [
            Changed("M", "backend/Features/Board/Lane.cs", 10, 2), Changed("A", "backend/Features/Board/Limit.cs", 30, 0),
            Changed("D", "backend/Features/Board/Old.cs", 0, 40), Changed("M", "frontend/src/app/features/board/board.ts", 5, 1),
            Changed("M", "frontend/src/app/features/board/board.html", 3, 0), Changed("M", "backend.Tests/LaneTests.cs", 9, 0),
            Changed("M", "frontend/src/app/features/board/board.spec.ts", 9, 0), Changed("M", "docs/board.md", 1, 0),
        ], Measured(Metrics("backend/Features/Board/Lane.cs"), Metrics("backend/Features/Board/Old.cs")),
            Covered(("backend/Features/Board/Lane.cs", 7, 10), ("backend/Features/Board/Old.cs", 1, 50)));

        Assert.Equal(
        [
            new CardPart("interface/frontend/board", "Board", CardPartAreas.Interface, 2, 8, 1, null, null),
            new CardPart(Board, "Board", CardPartAreas.Server, 3, 40, 42, 7, 10),
        ], view.Parts);
        Assert.Equal(3, view.OtherFiles);
        Assert.Equal(5, view.Files.Count);
        // The deleted file was measured before it went away; nothing of that is told.
        Assert.Equal(new CardPartFile("backend/Features/Board/Old.cs", Board, true, true, null, null, null, null, null),
            view.Files.Single(file => file.Deleted));
        Assert.Equal(new CardPartFile("backend/Features/Board/Lane.cs", Board, false, true, 7, 10, 4, 2, 0), view.Files[0]);
        Assert.Null(view.Files.Single(file => file.Path.EndsWith("Limit.cs", StringComparison.Ordinal)).Branches);
    }

    [Fact]
    public void Each_link_is_the_sum_of_the_uses_between_the_product_files_of_both_parts()
    {
        FileMetrics[] files =
        [
            Metrics("backend/Features/Board/Lane.cs", "backend/Features/Runner/Run.cs", "backend/Features/Board/Limit.cs"),
            Metrics("backend/Features/Board/Limit.cs", "backend/Features/Runner/Run.cs", "backend/Features/Runner/Host.cs"),
            Metrics("backend/Features/Runner/Run.cs", "backend/Features/Board/Lane.cs", "backend/Features/Git/Ref.cs"),
            Metrics("backend/Features/Runner/Host.cs"), Metrics("backend/Features/Git/Ref.cs", "backend/Features/Board/Lane.cs"),
            Metrics("backend/Features/Board/Tests/LaneTests.cs", "backend/Features/Runner/Run.cs") with { IsTestFile = true },
        ];
        var view = CardParts.Build([Changed("M", "backend/Features/Board/Lane.cs", 1, 0), Changed("M", "backend/Features/Runner/Host.cs", 1, 0)],
            Measured(files), null);

        Assert.Equal([new CardPartLink(Board, Runner, 3), new CardPartLink(Runner, Board, 1)], view.Links);
        foreach (var link in view.Links)
            Assert.Equal(files.Where(file => !file.IsTestFile && In(link.From, file.Path)).Sum(file => file.Uses.Count(used => In(link.To, used))), link.Uses);
        static bool In(string part, string path) => path.StartsWith($"backend/Features/{part.Split('/')[2]}/", StringComparison.Ordinal);
    }

    [Fact]
    public void Two_features_with_one_name_say_their_top_folder_and_nothing_measured_stays_unknown()
    {
        var view = CardParts.Build([Changed("M", "backend/Features/Runner/Run.cs", 1, 0), Changed("M", "runner/Program.cs", 1, 0)], null, null);

        Assert.Equal(["Runner (backend)", "Runner (runner)"], view.Parts.Select(part => part.Name));
        Assert.Null(view.Measurement);
        Assert.Null(view.Coverage);
        Assert.Empty(view.Links);
        Assert.All(view.Files, file => Assert.Null(file.UsedBy));
    }

    [Fact]
    public void Added_lines_name_new_addresses_settings_and_public_types_of_the_server()
    {
        var things = Read("backend/Features/Cart/Cart.cs", """
            +var cart = app.MapGroup("/api/cart");
            +cart.MapGet("/{id}", Read);
            +cart.MapPost(
            +    "items", Add);
            +app.MapDelete("/api/old/{id}", Drop);
            +tasks.MapGet("/{jobId}/cart", Of);
            +app.MapPut(root + "/all", All);
            +// app.MapGet("/api/comment", Not);
            +var limit = configuration.GetValue<int?>("Cart:Limit", 5);
            +var name = Configuration["Cart:Name"];
            +configuration["Cart:Written"] = "x";
            +if (section["Kind"] == "a") return;
            +var token = Environment.GetEnvironmentVariable("CART_TOKEN");
            +[Flags] public enum CartStates { Open }
            +public sealed record CartLine(string Name);
            +public readonly record struct CartId(int Value);
            +public delegate Task<int> CartRead(string id);
            +public static partial class Cart { }
            +public static partial class CartStore { }
            +internal sealed class Hidden { }
            +/// <summary>A public class Comment.</summary>
            """);

        Assert.Equal(
        [
            ("address", "GET /api/cart/{id}", 2), ("address", "POST /api/cart/items", 3), ("address", "DELETE /api/old/{id}", 5),
            ("address", "GET …/{jobId}/cart", 6), ("address", "PUT …/all", 7),
            ("setting", "Cart:Limit", 9), ("setting", "Cart:Name", 10), ("setting", "…:Kind", 12), ("setting", "CART_TOKEN", 13),
            ("type", "CartStates", 14), ("type", "CartLine", 15), ("type", "CartId", 16), ("type", "CartRead", 17), ("type", "Cart", 18),
        ], things.Select(thing => (thing.Kind, thing.Name, thing.Line)));
    }

    [Fact]
    public void Added_lines_name_new_selectors_and_exported_types_of_the_interface()
    {
        var things = Read("frontend/src/app/features/cart/cart.ts", """
            +export type CartMode = 'open' | 'closed';
            +@Component({
            +  selector: 'app-cart',
            +})
            +export class CartComponent {}
            +export const enum CartSize { Small }
            +export { Other } from './other';
            +class Local {}
            """);

        Assert.Equal([("selector", "app-cart", 3), ("type", "CartMode", 1), ("type", "CartComponent", 5), ("type", "CartSize", 6)],
            things.Select(thing => (thing.Kind, thing.Name, thing.Line)));
    }

    [Fact]
    public void A_moved_or_edited_name_is_not_new_and_tests_declare_nothing()
    {
        var lines = new CardAddedLines();
        lines.Apply(Fact("D", "backend/Features/Cart/Old.cs"), "@@ -1,1 +0,0 @@\n-public class Moved { }\n");
        lines.Apply(Fact("A", "backend/Features/Cart/Moved.cs"), "@@ -0,0 +1,1 @@\n+public sealed class Moved { }\n");
        lines.Apply(Fact("M", "backend/Features/Cart/Kept.cs"), "@@ -4,1 +4,2 @@\n-public class Kept { }\n+public class Kept : Base { }\n+public class Fresh { }\n");
        lines.Apply(Fact("A", "backend.Tests/CartTests.cs"), "@@ -0,0 +1,1 @@\n+public class CartTests { }\n");

        Assert.Equal([new CardNewThing(CardNewThingKinds.Type, "Fresh", "backend/Features/Cart/Kept.cs", 5)], NewThings.Read(lines));
    }

    [Fact]
    public void A_cut_off_or_absent_patch_leaves_the_lines_of_a_file_incomplete()
    {
        var cut = new GitPatchFile("a.cs", "@@ -0,0 +1,2 @@\n+public class Shown { }\n", true);
        var whole = cut with { Truncated = false };
        Assert.False(After("A", 1, cut).HasEveryLine("a.cs"));
        Assert.Empty(NewThings.Read(After("A", 1, cut)));
        Assert.False(After("M", 1).HasEveryLine("a.cs"));
        Assert.True(After("A", 1, whole).HasEveryLine("a.cs"));
        // A pure rename has no patch section and no changed lines.
        Assert.True(After("R", 0).HasEveryLine("a.cs"));

        static CardAddedLines After(string status, int added, params GitPatchFile[] patches)
        {
            var lines = new CardAddedLines();
            lines.ApplyPatches(new GitCommitFileFact(status, "a.cs", null, added, 0, false), patches);
            return lines;
        }
    }

    [Theory]
    [InlineData("AAAA", false)]
    [InlineData("bbbb", true)]
    public void Before_the_integration_only_a_measurement_of_the_last_commit_contains_the_change(string measured, bool older)
    {
        var misses = new List<GitFactWork>();
        // No stored fact is needed to decide this.
        Assert.Equal(older, CardIntegrationReader.IsOlder(null!, measured, new CardIntegration("develop", false, null, null), "aaaa", misses));
        Assert.Empty(misses);
    }

    private static IReadOnlyList<CardNewThing> Read(string path, string added)
    {
        var lines = new CardAddedLines();
        lines.Apply(Fact("A", path), $"@@ -0,0 +1,{added.Split('\n').Length} @@\n{added}\n");
        return NewThings.Read(lines);
    }

    private static GitCommitFileFact Fact(string status, string path) => new(status, path, null, 1, 1, false);
    private static TaskChangeFile Changed(string status, string path, int added, int removed)
        => new(status, path, null, added, removed, false, false);

    internal static FileMetrics Metrics(string path, params string[] uses)
        => new(path, "Backend", RepositoryFiles.FeatureOf(path), false, 20, 4, 5, 2, 1, 0, uses, [], [], 2, 0, FileStatus.Unchanged);

    private static CodeQualityRecord Measured(params FileMetrics[] files) => new("demo", At, Measurement(new string('a', 40), files), files.Length);

    internal static MeasurementResult Measurement(string commit, IReadOnlyList<FileMetrics> files)
        => new(SchemaVersions.Measurement, commit, null, null, RepositoryState.Measured, new("measure", "cpu", 1, 1, null),
            [], files, [], [], [], [], [], new(0, 0, 0), [], [], []);

    private static CoverageUpload Covered(params (string Path, int Covered, int Total)[] files)
        => new(new string('a', 40), At, null, null, [], files.Select(file => new CoverageFile(file.Path, "Backend", "Board", 0, false,
            new(new(file.Covered, file.Total), new(0, 0), new(0, 0), null))).ToList());
}
