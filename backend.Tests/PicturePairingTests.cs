using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5597: matching before and after pictures by name, and the file that carries their marks.</summary>
public sealed class PicturePairingTests
{
    private const string Before = "results/board/before-1440-light.png";
    private const string After = "results/board/after-1440-light.png";

    [Theory]
    [InlineData("results/board/before-1440-light.png", "results/board/after-1440-light.png", "board")]
    [InlineData("results/board-before-1440-light--real.png", "results/board-1440-light--mocked.png", "board")]
    [InlineData("results/before/task-detail_1440_light.webp", "results/after/task-detail_1440_light.png", "task-detail")]
    [InlineData("results/before-1440x900-light.png", "results/after-1440px-light.png", "page")]
    public void A_full_pair_shares_view_width_and_theme(string before, string after, string view)
    {
        var pair = Assert.Single(Pair(before, after));

        Assert.Equal((view, 1440, "light", before, after), (pair.View, pair.Width, pair.Theme, pair.Before, pair.After));
        Assert.Empty(pair.Marks);
    }

    [Theory]
    [InlineData("results/board/after-390-light.png")]
    [InlineData("results/board/after-1440-dark.png")]
    [InlineData("results/board/after-1440.png")]
    [InlineData("results/header/after-1440-light.png")]
    public void A_different_width_theme_or_view_does_not_pair(string after)
        => Assert.Empty(Pair(Before, after));

    [Fact]
    public void A_picture_without_a_partner_stays_single()
    {
        var pair = Assert.Single(Pair(Before, After, "results/board/after-390-light.png",
            "results/header/before-1440-light.png", "results/before-after-1440-light--composite-real-mocked.png"));

        Assert.Equal((Before, After), (pair.Before, pair.After));
    }

    [Fact]
    public void The_picture_width_decides_when_the_name_has_none()
    {
        Assert.Equal(800, Assert.Single(PicturePairing.Pair(
            [new("results/before-menu.png", 800), new("results/after-menu.png", 800)])).Width);
        Assert.Empty(PicturePairing.Pair([new("results/before-menu.png", 800), new("results/after-menu.png", 390)]));
        Assert.Empty(PicturePairing.Pair([new("results/before-menu.png", null), new("results/after-menu.png", null)]));
    }

    [Fact]
    public void A_picture_named_after_wins_over_an_unmarked_one()
        => Assert.Equal(After, Assert.Single(Pair(Before, "results/board/1440-light.png", After)).After);

    [Fact]
    [Trait("Category", "Guard")]
    public void A_valid_file_keeps_its_pairs_and_orders_the_marks()
    {
        var file = File();
        var marks = (JsonArray)file["pairs"]![0]!["marks"]!;
        marks.Insert(0, Mark(2, 50, 50, 50, 50, new string('a', 80)));

        var result = Parse(file);

        Assert.Empty(result.Issues);
        var pair = Assert.Single(result.Pairs);
        Assert.Equal(("Board", 1440, "light", Before, After), (pair.View, pair.Width, pair.Theme, pair.Before, pair.After));
        Assert.Equal([1, 2], pair.Marks.Select(mark => mark.Number));
        Assert.Equal(new PictureMarkRect(10, 20, 30, 5), pair.Marks[0].Rect);
        Assert.Equal(("Hidden", "Visible"), (pair.Marks[0].Before, pair.Marks[0].After));
        Assert.Empty(SchemaErrors(file));
    }

    public static TheoryData<string, string, bool> Refusals => new()
    {
        { "five-marks", "pair 1 has 5 marks, the limit is 4", true },
        { "outside-picture", "pair 1, mark 1: the rectangle is outside the picture", false },
        { "negative-rect", "pair 1, mark 1: the rectangle is outside the picture", true },
        { "long-text", "pair 1, mark 1: the after text must have 1 to 80 characters", true },
        { "outside-results", "pair 1: the before path is outside results/", true },
        { "traversal", "pair 1: the before path is outside results/", true },
        { "not-delivered", "pair 1: the after path names no delivered picture", false },
        { "swapped", "pair 1: the before path names an after picture", false },
        { "repeated-number", "pair 1, mark 2: number must be 1 to 4 and used once", false },
        { "repeated-pair", "pair 2 repeats the view, width and theme of an earlier pair", false },
        { "theme", "pair 1: theme must be light or dark", true },
        { "unknown-property", "it does not match the schema", true },
        { "no-pairs", "it has no pairs list", true },
    };

    [Theory]
    [Trait("Category", "Guard")]
    [MemberData(nameof(Refusals))]
    public void An_invalid_entry_refuses_the_file(string change, string reason, bool schemaSeesIt)
    {
        var file = File();
        var pair = (JsonObject)file["pairs"]![0]!;
        var marks = (JsonArray)pair["marks"]!;
        switch (change)
        {
            case "five-marks": for (var number = 2; number <= 5; number++) marks.Add(Mark(number, 0, 0, 5, 5)); break;
            case "outside-picture": marks[0]!["rect"]!["x"] = 80; break;
            case "negative-rect": marks[0]!["rect"]!["y"] = -1; break;
            case "long-text": marks[0]!["after"] = new string('a', 81); break;
            case "outside-results": pair["before"] = "attachments/before-1440-light.png"; break;
            case "traversal": pair["before"] = "results/../before-1440-light.png"; break;
            case "not-delivered": pair["after"] = "results/board/after-1440-light-2.png"; break;
            case "swapped": (pair["before"], pair["after"]) = (After, Before); break;
            case "repeated-number": marks.Add(Mark(1, 0, 0, 5, 5)); break;
            case "repeated-pair": ((JsonArray)file["pairs"]!).Add(pair.DeepClone()); break;
            case "theme": pair["theme"] = "blue"; break;
            case "unknown-property": pair["mark"] = new JsonArray(); break;
            case "no-pairs": file.Remove("pairs"); break;
        }

        var result = Parse(file);

        Assert.Empty(result.Pairs);
        Assert.Contains(result.Issues, issue => issue.StartsWith(reason, StringComparison.Ordinal));
        Assert.Equal(schemaSeesIt, SchemaErrors(file).Count > 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{ \"pairs\": [null] }")]
    [InlineData("{ \"pairs\": [ { \"marks\": [null] } ] }")]
    public void A_file_that_is_no_pair_list_is_refused_without_an_exception(string json)
        => Assert.False(PicturePairFile.Parse(json, []).IsValid);

    /// <summary>The example a coding run copies must be a file the server accepts.</summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void The_example_in_the_coding_instruction_is_valid()
    {
        var prompt = System.IO.File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "prompts", "runtime", "mode-framing-picture-pairs.md"));
        var start = prompt.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        var example = prompt[start..prompt.IndexOf("```", start, StringComparison.Ordinal)];

        var result = PicturePairFile.Parse(example, [Before, After]);

        Assert.Empty(result.Issues);
        Assert.Single(Assert.Single(result.Pairs).Marks);
    }

    private static IReadOnlyList<PicturePair> Pair(params string[] paths)
        => PicturePairing.Pair(paths.Select(path => new DeliveredPicture(path, 1000)));

    private static PicturePairFileResult Parse(JsonObject file)
        => PicturePairFile.Parse(file.ToJsonString(), [Before, After]);

    private static JsonObject File() => new()
    {
        ["pairs"] = new JsonArray(new JsonObject
        {
            ["view"] = "Board", ["width"] = 1440, ["theme"] = "light", ["before"] = Before, ["after"] = After,
            ["marks"] = new JsonArray(Mark(1, 10, 20, 30, 5)),
        }),
    };

    private static JsonObject Mark(int number, double x, double y, double width, double height, string after = "Visible") => new()
    {
        ["number"] = number,
        ["rect"] = new JsonObject { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height },
        ["before"] = "Hidden", ["after"] = after,
    };

    private static IReadOnlyList<string> SchemaErrors(JsonObject file)
    {
        using var schema = JsonDocument.Parse(System.IO.File.ReadAllText(
            Path.Combine(RepositoryRoot.Find(), "docs", "app", "schemas", "picture-pairs.schema.json")));
        using var instance = JsonDocument.Parse(file.ToJsonString());
        return JsonSchemaSubsetValidator.Validate(schema.RootElement, instance.RootElement);
    }
}
