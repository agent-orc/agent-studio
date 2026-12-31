using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5429: the row rule for registered list files, on the diff3 text of one conflict.</summary>
public sealed class RowListResolutionTests
{
    [Fact]
    public void AdditionsToASortedList_AreMergedInOrder()
    {
        var text = "a\t1\n" + Hunk(["c\t3"], [], ["b\t2"]) + "d\t4\n";

        var result = RowListResolution.Resolve("list.tsv", text, RowListOrder.Ordinal);

        AssertContent("a\t1\nb\t2\nc\t3\nd\t4\n", result);
        Assert.Equal(new UnionResolvedHunk("list.tsv", 2, 1, 1), Assert.Single(result.Hunks));
    }

    [Fact]
    public void AdditionsAroundSharedRows_AreMergedInOrder()
    {
        var text = Hunk(["a\t", "c\t", "d\t"], ["a\t", "d\t"], ["a\t", "b\t", "d\t"]);

        AssertContent("a\t\nb\t\nc\t\nd\t\n", RowListResolution.Resolve("list.tsv", text, RowListOrder.Ordinal));
    }

    [Fact]
    public void ChangeOfOneRowAndAdditionBesideIt_AreBothKept()
        => AssertContent("| x | new |\n| y | 2 |\n", RowListResolution.Resolve("list.md",
            Hunk(["| x | new |"], ["| x | old |"], ["| x | old |", "| y | 2 |"])));

    [Fact]
    public void ChangeByTheDeliveryAlone_TakesTheDelivery()
        => AssertContent("x | new\nz | 3\n", RowListResolution.Resolve("list.txt",
            Hunk(["x | old", "z | 3"], ["x | old"], ["x | new"])));

    [Theory]
    [InlineData("x\tours", "x\ttheirs")]
    [InlineData("y\t1", "x\ttheirs")]
    public void DifferentChangesOfOneRow_AreRefusedWithTheKey(string ours, string theirs)
    {
        var result = RowListResolution.Resolve("list.tsv", Hunk([ours], ["x\told"], [theirs]));

        AssertRefused("both sides changed \"x\"", result);
    }

    [Fact]
    public void SameChangeOnBothSides_IsKeptOnce()
        => AssertContent("x\tnew\na\t1\nb\t2\n", RowListResolution.Resolve("list.tsv",
            Hunk(["x\tnew", "a\t1"], ["x\told"], ["x\tnew", "b\t2"])));

    [Fact]
    public void RowRemovedByTheIntegration_StaysRemoved()
        => AssertContent("y\t2\n", RowListResolution.Resolve("list.tsv",
            Hunk([], ["x\t1"], ["x\t1", "y\t2"])));

    [Fact]
    public void RowRemovedByTheDelivery_StaysRemoved()
        => AssertContent("y\t2\n", RowListResolution.Resolve("list.tsv",
            Hunk(["x\t1", "y\t2"], ["x\t1"], [])));

    [Theory]
    [InlineData(RowListOrder.None, "c\t0\nb\t2\nb\t1\n")]
    [InlineData(RowListOrder.Ordinal, "b\t2\nb\t1\nc\t0\n")]
    public void TwoAddedLinesWithOneKey_StayNextToEachOther(RowListOrder order, string expected)
        => AssertContent(expected, RowListResolution.Resolve("list.tsv",
            Hunk(["c\t0"], [], ["b\t2", "b\t1"]), order));

    [Theory]
    [InlineData("A line of prose.")]
    [InlineData("")]
    [InlineData("\tindented text")]
    [InlineData("|  | continues the row above |")]
    public void LineThatIsNoRow_IsRefused(string line)
    {
        AssertRefused("is not a list row", RowListResolution.Resolve("list.md", Hunk(["a\t1", line], [], ["b\t2"])));
        AssertRefused("is not a list row", RowListResolution.Resolve("list.md", Hunk(["a\t1"], [], ["b\t2", line])));
        AssertRefused("is not a list row", RowListResolution.Resolve("list.md", Hunk(["a\t1"], [line], ["b\t2"])));
    }

    [Fact]
    public void VersionOutOfTheDeclaredOrder_IsRefused()
    {
        string[] unsorted = ["b\t1", "a\t1"];
        foreach (var text in new[]
                 {
                     Hunk(unsorted, [], ["c\t1"]),
                     Hunk(["c\t1"], [], unsorted),
                     Hunk(["a\t2", "b\t1"], unsorted, ["a\t1", "b\t1"]),
                 })
            AssertRefused("not in the registered order", RowListResolution.Resolve("list.tsv", text, RowListOrder.Ordinal));
    }

    [Fact]
    public void IgnoreCaseOrder_IgnoresTagsBackticksAndCase()
    {
        var text = Hunk(["| `Alpha` | 1 |", "| <code>Delta</code> | 4 |"], [], ["| beta | 2 |", "| `Gamma` | 3 |"]);

        AssertContent("| `Alpha` | 1 |\n| beta | 2 |\n| <code>Delta</code> | 4 |\n| `Gamma` | 3 |\n",
            RowListResolution.Resolve("list.md", text, RowListOrder.IgnoreCase));
    }

    [Fact]
    public void EscapedPipe_StaysInTheFirstColumn()
        => AssertContent("| a \\| b | 1 |\n| a \\| c | 2 |\n", RowListResolution.Resolve("list.md",
            Hunk(["| a \\| b | 1 |"], [], ["| a \\| c | 2 |"])));

    [Fact]
    public void WindowsLineEnds_AreKept()
        => AssertContent("a\t1\r\nb\t2\r\n", RowListResolution.Resolve("list.tsv",
            Hunk(["a\t1\r"], [], ["b\t2\r"])));

    private static void AssertContent(string expected, AddAddUnionResult result)
    {
        Assert.True(result.Resolved, result.Refusal);
        Assert.Equal(expected, result.Content);
    }

    private static void AssertRefused(string reason, AddAddUnionResult result)
    {
        Assert.False(result.Resolved);
        Assert.Null(result.Content);
        Assert.Contains(reason, result.Refusal);
    }

    internal static string Hunk(string[] ours, string[] baseLines, string[] theirs)
        => string.Join('\n', [
            Marker('<') + " integration", .. ours, Marker('|') + " merge-base", .. baseLines,
            Marker('='), .. theirs, Marker('>') + " delivery", ""]);

    private static string Marker(char character) => new(character, AddAddUnionResolution.MarkerSize);
}
