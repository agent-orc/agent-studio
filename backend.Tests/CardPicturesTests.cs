using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: picture, attempt and review times are only compared with each other, never with "now".

/// <summary>AGT-5869: the pictures of a card grouped into scenes, and what the read says about each picture.</summary>
public sealed class CardPicturesTests(TaskResultEndpointTests.ArtifactHost host) : IClassFixture<TaskResultEndpointTests.ArtifactHost>
{
    private static readonly DateTime Noon = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Complete_partial_and_single_views_are_one_scene_each()
    {
        var complete = from stage in new[] { "before", "after" } from width in new[] { 1440, 390 } from theme in new[] { "light", "dark" }
            select $"results/board/{stage}-{width}-{theme}.png";

        var scenes = Scenes([.. complete, "results/header/after-390-dark.png", "results/team/before-1440-light--mocked.png"]);

        Assert.Equal(["Board", "Header", "Team"], scenes.Select(scene => scene.Title));
        Assert.Equal(["board", "header", "team"], scenes.Select(scene => scene.Id));
        Assert.Equal(8, scenes[0].Pictures.Select(picture => (picture.Stage, picture.Device, picture.Theme)).Distinct().Count());
        var phone = Assert.Single(scenes[1].Pictures);
        Assert.Equal(("after", "phone", 390, "dark"), (phone.Stage, phone.Device, phone.ViewWidth, phone.Theme));
        var before = Assert.Single(scenes[2].Pictures);
        Assert.Equal(("before", "desktop", "mocked"), (before.Stage, before.Device, before.Source));
    }

    [Fact]
    public void A_picture_without_a_view_in_its_name_is_a_scene_of_its_own()
    {
        var scenes = Scenes(["results/after-390-dark.png", "results/after-1440-light.png", "results/Ünïcode.png"], width: null);

        Assert.Equal(["After 1440 light", "After 390 dark", "Ünïcode"], scenes.Select(scene => scene.Title));
        Assert.All(scenes, scene => Assert.Single(scene.Pictures));
        Assert.Equal(3, scenes.Select(scene => scene.Id).Distinct().Count());
        Assert.Equal((null, null), (scenes[2].Pictures[0].Theme, scenes[2].Pictures[0].ViewWidth));
    }

    [Fact]
    public void Ids_stay_unique_when_two_views_have_the_same_letters()
        => Assert.Equal(["board-list", "board-list-2"], Scenes(["results/board/list.png", "results/board-list.png"]).Select(scene => scene.Id));

    [Fact]
    public void The_latest_attempt_is_first_and_the_earlier_picture_stays()
    {
        (int, DateTime)[] attempts = [(1, Noon), (2, Noon.AddHours(2))];
        var files = new[]
        {
            File("results/board/after-1440-light.png", Noon.AddHours(1)),
            File("results/board/1440-light.png", Noon.AddHours(3)),
            File("results/board/after-390-light.png", Noon.AddHours(-1)),
        };

        var scene = Assert.Single(CardPictureScenes.Group(files, [], [], attempts));

        Assert.Equal([(2, "results/board/1440-light.png"), (1, "results/board/after-1440-light.png"), (null, "results/board/after-390-light.png")],
            scene.Pictures.Select(picture => (picture.Attempt, picture.Path)));
    }

    [Fact]
    public void The_first_scene_has_the_pair_with_the_largest_marked_change()
    {
        PicturePair Pair(string view, params PictureMark[] marks)
            => new(view, 1440, "light", $"results/{view}/before-1440-light.png", $"results/{view}/after-1440-light.png", marks);
        PictureMark Mark(int number, double size, string after) => new(number, new(0, 0, size, size), "Old", after);
        string[] paths = [.. new[] { "alpha", "beta", "gamma" }.SelectMany(view => new[] { $"results/{view}/before-1440-light.png", $"results/{view}/after-1440-light.png" }), "results/able.png"];

        var scenes = Scenes(paths, [Pair("alpha"), Pair("beta", Mark(1, 10, "Small")), Pair("gamma", Mark(1, 20, "The filter is visible"), Mark(2, 5, "Each lane has a count."))]);

        Assert.Equal(["Gamma", "Able", "Alpha", "Beta"], scenes.Select(scene => scene.Title));
        Assert.Equal("The filter is visible. Each lane has a count.", scenes[0].Description);
        Assert.Null(scenes[2].Description);
        Assert.All(scenes[0].Pictures, picture => Assert.Equal(2, picture.Marks.Count));
        Assert.Equal("Alpha", Scenes(paths, [Pair("alpha")])[0].Title);
        Assert.Equal("Able", Scenes(paths)[0].Title);
    }

    [Fact]
    public void A_single_picture_joins_the_view_the_delivery_names()
    {
        var scenes = Scenes(["results/board/before-1440-light.png", "results/board/after-1440-light.png", "results/board/after-390-dark.png"],
            [new("The board of a project", 1440, "light", "results/board/before-1440-light.png", "results/board/after-1440-light.png", [])]);

        Assert.Equal(("The board of a project", 3), (Assert.Single(scenes).Title, scenes[0].Pictures.Count));
    }

    public static TheoryData<string, int, string[]?, string?> Reviews => new()
    {
        { PictureReviewStates.Yes, 1, ["results/board/after.png"], null },
        { PictureReviewStates.Yes, 1, ["board/after.png"], null },
        { PictureReviewStates.No, 1, ["results/board/other.png"], "results/board/after.png" },
        { PictureReviewStates.No, 1, [], null },
        // The picture was taken again after this review.
        { PictureReviewStates.No, -1, ["results/board/after.png"], null },
        { PictureReviewStates.Yes, 1, null, "Opened board/after.png: footer" },
        { PictureReviewStates.NotRecorded, 1, null, "Opened old-board/after.png and board/after.png2" },
        { PictureReviewStates.NotRecorded, 1, null, null },
    };

    [Theory]
    [MemberData(nameof(Reviews))]
    public void A_picture_is_seen_only_when_a_later_review_judged_it(string expected, int hours, string[]? judged, string? evidence)
        => Assert.Equal(expected, CardPictureScenes.Seen("results/board/after.png", Noon, [new(Noon.AddHours(hours), judged, evidence)]));

    [Fact]
    public void Without_a_review_nobody_has_seen_the_picture()
        => Assert.Equal(PictureReviewStates.No, CardPictureScenes.Seen("results/board/after.png", Noon, []));

    [Fact]
    public async Task The_route_joins_pictures_attempts_and_reviews()
    {
        var files = host.NewCard();
        Directory.CreateDirectory(Path.Combine(files.Job, "logs"));
        await System.IO.File.WriteAllLinesAsync(Path.Combine(files.Job, "logs", "session-events.jsonl"), [
            JsonSerializer.Serialize(new { ts = Noon, kind = "started", sessionId = "s1" }),
            JsonSerializer.Serialize(new { ts = Noon.AddMinutes(30), kind = "completed", sessionId = "s1" })]);
        Picture("results/board/before-1440-light.png");
        Picture("results/board/after-1440-light.png");
        Picture("results/header.png");
        await System.IO.File.WriteAllTextAsync(Path.Combine(files.Job, "aspect-visual-review.json"), AspectVerdictParsing.RenderJson(
            new AspectVerdict("visual-review", AspectStatus.Pass, "Clean.", "", null) { Pictures = ["results/board/after-1440-light.png"] },
            null, Noon.AddHours(1)));

        using var client = host.Factory.CreateClient();
        var url = $"/api/tasks/{files.TaskId}/pictures?watchPath={Uri.EscapeDataString(files.Watch)}";
        var answer = await client.GetFromJsonAsync<CardPicturesResponse>(url);

        Assert.Equal(["Board", "Header"], answer!.Scenes.Select(scene => scene.Title));
        Assert.Equal([("after", "yes"), ("before", "no")], answer.Scenes[0].Pictures.Select(picture => (picture.Stage, picture.Seen)));
        var after = answer.Scenes[0].Pictures[0];
        Assert.Equal((1440, 900, (int?)1, Noon.AddMinutes(20)), (after.Width!.Value, after.Height!.Value, after.Attempt, after.TakenAt));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(after.Url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/tasks/ARTIFACT-404/pictures")).StatusCode);

        void Picture(string path)
        {
            var full = files.Write(path);
            System.IO.File.WriteAllBytes(full, PngFixture.Create(1440, 900));
            System.IO.File.SetLastWriteTimeUtc(full, Noon.AddMinutes(20));
        }
    }

    [Theory]
    [InlineData("{ \"aspect\": \"visual-review\", \"pictures\": [", PictureReviewStates.No)]
    [InlineData("{ \"aspect\": \"visual-review\", \"status\": \"pass\", \"createdAt\": \"2026-12-28T13:00:00Z\" }", PictureReviewStates.NotRecorded)]
    public async Task A_broken_or_older_verdict_does_not_hide_the_pictures(string verdict, string seen)
    {
        var files = Delivered("results/board/after-1440-light.png");
        await System.IO.File.WriteAllTextAsync(Path.Combine(files.Job, "aspect-visual-review.json"), verdict);

        Assert.Equal(seen, Assert.Single(Assert.Single((await Answer(files)).Scenes).Pictures).Seen);
    }

    [Fact]
    public async Task A_remote_grade_and_a_local_verdict_both_count()
    {
        var files = Delivered("results/board/after-1440-light.png", "results/board/after-390-light.png", "results/board/before-1440-light.png");
        var report = RemoteReviewReportEvidenceTests.Request(new string('a', 40), []) with
        {
            Verdicts = [new("visual-review", "pass", "review", "Clean.") { Pictures = ["results/board/after-1440-light.png"] }],
        };
        await RemoteReviewReportEvidence.WriteAsync(files.Job, "pictures", "subject", report, new string('c', 64), Noon.AddHours(1), default);
        await System.IO.File.WriteAllTextAsync(Path.Combine(files.Job, "aspect-visual-review.json"), AspectVerdictParsing.RenderJson(
            new AspectVerdict("visual-review", AspectStatus.Pass, "Clean.", "", null) { Pictures = ["results/board/after-390-light.png"] },
            null, Noon.AddHours(2)));

        var pictures = Assert.Single((await Answer(files)).Scenes).Pictures;

        Assert.Equal([("after-1440-light.png", "yes"), ("after-390-light.png", "yes"), ("before-1440-light.png", "no")],
            pictures.Select(picture => (Path.GetFileName(picture.Path), picture.Seen)).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_carried_verdict_counts_only_for_the_pictures_it_was_given_for(bool reviewerAlsoRan)
    {
        const string kept = "results/board/after-1440-light.png", retaken = "results/board/after-390-light.png";
        var files = Delivered(kept, retaken);
        var verdict = new ReviewVerdictDto("visual-review", "pass", "review", "Clean.", $"{kept}, {retaken}") { Pictures = [kept, retaken] };
        await Review("review-1", verdict, ran: true, Noon.AddHours(1));
        Assert.Equal([("after-1440-light.png", "yes"), ("after-390-light.png", "yes")], await Seen());

        System.IO.File.SetLastWriteTimeUtc(Path.Combine(files.Job, retaken), Noon.AddHours(2));
        await Review("review-2", verdict with { Classification = "carried-over", CarriedOverFrom = "review-1" }, reviewerAlsoRan, Noon.AddHours(3));

        Assert.Equal([("after-1440-light.png", "yes"), ("after-390-light.png", "no")], await Seen());

        async Task Review(string attempt, ReviewVerdictDto given, bool ran, DateTime at)
        {
            var head = new string('a', 40);
            var command = new ReviewCommandEvidenceDto("aspect-visual-review", "visual-review", "claude", [], head, head, new string('b', 40),
                at.AddMinutes(-5), at, 0, null, new string('1', 64), new string('2', 64), ExecutionKind: ReviewCommandKinds.AgentAspect);
            var report = RemoteReviewReportEvidenceTests.Request(head, ran ? [command] : []) with { Verdicts = [given] };
            var grade = await RemoteReviewReportEvidence.WriteAsync(files.Job, attempt, "subject", report, new string('c', 64), at, default);
            var card = new TaskInfo { Id = files.TaskId, TaskKey = files.TaskId, State = TaskStates.Ready, ProjectName = "test", WatchPath = files.Watch, FolderPath = files.Job };
            var review = new AgentStudio.Shared.ReviewAttemptDto(attempt, files.TaskId, "repository", "run-1", null,
                new AgentStudio.Shared.ReviewSubjectDto("subject", "repository", head, "run-1", new string('d', 64), "policy-v1", [], at),
                AttemptLifecycleState.Leased, null, 1, 0, at, null, null, null, null, null, []);
            host.Factory.Services.GetRequiredService<RemotePipelineReviewEvidenceProjector>().Project(card, review, report, grade, at);
        }

        async Task<IEnumerable<(string, string)>> Seen()
            => Assert.Single((await Answer(files)).Scenes).Pictures.Select(picture => (Path.GetFileName(picture.Path), picture.Seen)).Order();
    }

    private TaskArtifactFixture Delivered(params string[] paths)
    {
        var files = host.NewCard();
        foreach (var path in paths)
        {
            var full = files.Write(path);
            System.IO.File.WriteAllBytes(full, PngFixture.Create(1440, 900));
            System.IO.File.SetLastWriteTimeUtc(full, Noon.AddMinutes(20));
        }
        return files;
    }

    private async Task<CardPicturesResponse> Answer(TaskArtifactFixture files)
    {
        using var client = host.Factory.CreateClient();
        return (await client.GetFromJsonAsync<CardPicturesResponse>(
            $"/api/tasks/{files.TaskId}/pictures?watchPath={Uri.EscapeDataString(files.Watch)}"))!;
    }

    private static IReadOnlyList<CardScene> Scenes(IEnumerable<string> paths, IReadOnlyList<PicturePair>? pairs = null, int? width = 1440)
        => CardPictureScenes.Group([.. paths.Select(path => File(path, Noon, width))], pairs ?? [], [], []);

    private static TaskScreenshot File(string path, DateTime taken, int? width = 1440) => new()
    {
        RelativePath = path, FileName = Path.GetFileName(path), Url = "/" + path, TimestampUtc = taken, Width = width, Height = 900,
        Source = ScreenshotSourceParser.Parse(Path.GetFileName(path)).Source,
    };
}
