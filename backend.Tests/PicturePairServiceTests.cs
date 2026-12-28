using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5597: the pairs of a card as its results folder holds them, and the log entry of a refused file.</summary>
public sealed class PicturePairServiceTests : IDisposable
{
    private readonly TaskArtifactFixture _files = new();
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);

    public void Dispose()
    {
        _timeline.Dispose();
        _files.Dispose();
    }

    [Fact]
    public void Without_a_file_the_pictures_are_paired_without_marks()
    {
        WritePictures();
        Picture("results/header/after-1440-light.png");

        var pair = Assert.Single(Read().Pairs);

        Assert.Equal(("board", 1440, "light"), (pair.View, pair.Width, pair.Theme));
        Assert.Equal(("results/board/before-1440-light.png", (int?)1440, (int?)900), (pair.Before.Path, pair.Before.Width, pair.Before.Height));
        Assert.Contains("/screenshot?path=board%2Fafter-1440-light.png", pair.After.Url);
        Assert.Empty(pair.Marks);
    }

    [Fact]
    public void A_valid_file_gives_its_marks_and_leaves_no_log_entry()
    {
        WritePictures();
        WriteFile("Now visible");

        Service().CheckDelivery(Task());

        var pair = Assert.Single(Read().Pairs);
        Assert.Equal("Board", pair.View);
        Assert.Equal("Now visible", Assert.Single(pair.Marks).After);
        Assert.Empty(Ignored());
    }

    [Fact]
    public void An_invalid_file_is_ignored_and_named_once_in_the_log()
    {
        WritePictures();
        WriteFile(new string('a', 81));

        Service().CheckDelivery(Task());
        Service().CheckDelivery(Task());

        Assert.Empty(Assert.Single(Read().Pairs).Marks);
        var entry = Assert.Single(Ignored());
        Assert.Equal("results/picture-pairs.json was ignored: pair 1, mark 1: the after text must have 1 to 80 characters.", entry.Summary);
        Assert.Equal("results/picture-pairs.json", entry.Details?["path"]);

        WriteFile(new string('b', 82));
        Service().CheckDelivery(Task());
        Assert.Equal(2, Ignored().Count);
    }

    [Fact]
    public void A_file_above_the_size_limit_is_ignored()
    {
        WritePictures();
        File.WriteAllText(_files.Write("results/picture-pairs.json"), new string(' ', PicturePairFile.MaximumBytes + 1));

        Service().CheckDelivery(Task());

        Assert.Contains("the limit is", Assert.Single(Ignored()).Summary);
        Assert.Single(Read().Pairs);
    }

    [Fact]
    public void An_unknown_card_has_no_answer_and_a_card_without_pictures_has_no_pair()
    {
        Assert.Null(Service().Read("ARTIFACT-404", _files.Watch));
        Assert.Empty(Read().Pairs);
    }

    private void WritePictures()
    {
        Picture("results/board/before-1440-light.png");
        Picture("results/board/after-1440-light.png");
    }

    private void Picture(string path) => File.WriteAllBytes(_files.Write(path), PngFixture.Create(1440, 900));

    private void WriteFile(string after) => File.WriteAllText(_files.Write("results/picture-pairs.json"), $$"""
        { "pairs": [ { "view": "Board", "width": 1440, "theme": "light",
          "before": "results/board/before-1440-light.png", "after": "results/board/after-1440-light.png",
          "marks": [ { "number": 1, "rect": { "x": 1, "y": 2, "width": 3, "height": 4 }, "before": "Hidden", "after": "{{after}}" } ] } ] }
        """);

    private TaskInfo Task() => _files.Scanner.FindJob(TaskArtifactFixture.Id, _files.Watch)!;

    private PicturePairsResponse Read() => Service().Read(TaskArtifactFixture.Id, _files.Watch)!;

    private List<TimelineEvent> Ignored()
        => _timeline.ReadAll(_files.Job).Where(entry => entry.Kind == TimelineEventKinds.PicturePairsIgnored).ToList();

    private PicturePairService Service() => new(
        new ScreenshotIndexService(_files.Scanner, NullLogger<ScreenshotIndexService>.Instance),
        _files.Scanner, _timeline, NullLogger<PicturePairService>.Instance);
}
