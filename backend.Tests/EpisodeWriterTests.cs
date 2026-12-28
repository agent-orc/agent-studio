using AgentStudio.DailyUpdate;
using AgentStudio.Operator;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every episode gets its facts and its own "now"; the dates never meet the wall clock.
/// <summary>AGT-5594: the scripts of the daily update, their numbers and their length.</summary>
public sealed class EpisodeWriterTests
{
    // 06:45 in Berlin, a Monday.
    private static readonly DateTime Now = new(2026, 12, 28, 5, 45, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly EpisodeWords English = EpisodeWords.For("English");

    [Fact]
    public void A_normal_day_has_four_chapters_whose_numbers_carry_their_source()
    {
        var update = EpisodeWriter.Write(Day(), English)[0];
        Assert.Equal([ChapterKinds.Situation, ChapterKinds.News, ChapterKinds.Question, ChapterKinds.Running], update.Chapters.Select(chapter => chapter.Kind));
        Assert.Equal(["The situation", "Version 96 is live", "When do the websites go live?", "What runs without you"], update.Chapters.Select(chapter => chapter.Title));
        Assert.Equal("Hello. This is your update for Monday. Everything runs. Yesterday 14 cards were finished. "
            + "In your projects 2 decisions wait for you. 3 cards cannot go on without your answers.", update.Chapters[0].Text);
        Assert.Equal("Version 96 is live since yesterday. A step of the goal “Websites for clients” is finished: “First draft”. "
            + "The fleet operator recorded 2 decisions in the last night brief. The most important one that is done: “Raised the limit to 4”.", update.Chapters[1].Text);
        Assert.Equal("This is the most important question: “When do the websites go live?” The texts are ready. 3 cards wait for your answer. "
            + "The answer is due today. You can choose “This week” or “In January”. The recommendation is “This week”. What do you choose?", update.Chapters[2].Text);
        Assert.Equal("card:sites", update.Chapters[2].Question!.OccurrenceId);
        Assert.Equal("At the time of this update 5 cards are in work. The newest ones are “New menu” and “Faster start”. "
            + "Of your 6 running goals, 5 are on track. That is all for now. You can leave the rest to us.", update.Chapters[3].Text);
        Assert.Equal(["Noa", "Rowan", null, null], update.Chapters.Select(chapter => chapter.Name));
        Assert.All(update.Chapters.SelectMany(chapter => chapter.Sentences).Where(sentence => sentence.Text.Any(char.IsDigit)),
            sentence => Assert.NotEmpty(sentence.Sources));
        Assert.Contains(update.Chapters[0].Sentences, sentence => sentence.Sources is [{ Kind: "figure", Ref: "now.days.2026-12-27", Value: "14" }]);
    }

    [Fact]
    public void A_day_without_news_says_so_and_asks_two_questions_instead()
    {
        var quiet = Day() with { Version = null, Steps = [], Night = null };
        var update = EpisodeWriter.Write(quiet, English)[0];
        Assert.Equal([ChapterKinds.Situation, ChapterKinds.Question, ChapterKinds.Question, ChapterKinds.Running], update.Chapters.Select(chapter => chapter.Kind));
        Assert.EndsWith("There is no other news since the last update.", update.Chapters[0].Text);

        // Without a question there is no second episode, and the update has nothing to answer.
        var nothing = Assert.Single(EpisodeWriter.Write(quiet with { Decisions = [] }, English));
        Assert.Equal([ChapterKinds.Situation, ChapterKinds.Running], nothing.Chapters.Select(chapter => chapter.Kind));
        Assert.Contains("Your projects have no open question for you.", nothing.Chapters[0].Text);
    }

    [Fact]
    public void What_was_not_read_is_named_and_never_counted_as_zero()
    {
        var update = EpisodeWriter.Write(new EpisodeFacts(Now, Berlin) { DecisionsIncomplete = true }, English)[0];
        var text = string.Join(' ', update.Chapters.Select(chapter => chapter.Text));
        Assert.Contains("I cannot say whether everything runs.", text);
        Assert.Contains("How many cards were finished yesterday was not measured.", text);
        Assert.Contains("Some documents could not be read, so a question may be missing.", text);
        Assert.Contains("How many cards are in work was not measured.", text);
        Assert.DoesNotContain("goals", text);
    }

    [Fact]
    public void A_sentence_with_a_wrong_number_is_removed_and_the_others_stay()
    {
        var day = Day();
        // An agent wrote 5, and 4 is recorded.
        var wrong = day with { Night = day.Night! with { Applied = day.Night.Applied! with { Text = "Raised the limit to 5" } } };
        var news = EpisodeWriter.Write(wrong, English)[0].Chapters[1];
        Assert.DoesNotContain("limit", news.Text);
        Assert.EndsWith("The fleet operator recorded 2 decisions in the last night brief.", news.Text);
    }

    [Theory]
    [InlineData("4 cards wait.", "4", true)]
    [InlineData("4 cards wait.", "14", false)]
    [InlineData("Version 3.2 is live.", "3.2", true)]
    [InlineData("Version 3.2 is live.", "3 and 2", false)]
    [InlineData("No number at all.", null, true)]
    [InlineData("1 number without a source.", null, false)]
    public void Numbers_are_compared_as_a_whole(string text, string? source, bool holds)
        => Assert.Equal(holds, EpisodeNumbers.Hold(text, source is null ? [] : [new EpisodeSource(EpisodeSource.Figure, "figure", source)]));

    [Fact]
    public void A_chapter_title_with_a_wrong_number_gives_way_and_an_empty_chapter_goes()
    {
        EpisodeSentence Say(string text, string value) => new(text, [new(EpisodeSource.Figure, "figure", value)]);
        var episode = new Episode(EpisodeKinds.Update,
        [
            new(ChapterKinds.News, "Version 97 is live", "release-manager", null, [Say("Version 96 is live.", "96")]),
            new(ChapterKinds.Running, "Later", "deployment-hosting", null, [Say("2 cards.", "3")]),
        ]);
        var chapter = Assert.Single(EpisodeNumbers.Checked(episode, _ => "What is new").Chapters);
        Assert.Equal(("What is new", "Version 96 is live."), (chapter.Title, chapter.Text));
    }

    [Fact]
    public void The_second_episode_reads_the_five_most_important_questions_in_at_most_400_words()
    {
        var waiting = Enumerable.Range(0, 9).Select(index => Question("card:" + index, "Question " + (char)('A' + index), held: index)
            with { ShortText = string.Join(' ', Enumerable.Repeat("word", 80)) + "." }).ToArray();
        var facts = Day() with { Decisions = EpisodeOrder.MostImportant(waiting, Now, Berlin) };
        var episodes = EpisodeWriter.Write(facts, English);
        Assert.Equal([EpisodeKinds.Update, EpisodeKinds.Decisions], episodes.Select(episode => episode.Kind));
        Assert.Equal(["Question I", "Question H", "Question G", "Question F", "Question E"], episodes[1].Chapters.Select(chapter => chapter.Title));
        Assert.All(episodes, episode => Assert.InRange(episode.Chapters.Sum(chapter => EpisodeWriter.Words(chapter.Text)), 1, EpisodeWriter.MostWords));
        // What had to go are the long explanations; every question still names its choices.
        Assert.All(episodes[1].Chapters, chapter => Assert.Contains("You can choose “This week” or “In January”.", chapter.Text));
        Assert.Equal(3, episodes[1].Chapters.Select(chapter => chapter.RoleId).Distinct().Count());
    }

    [Fact]
    public void A_close_date_comes_before_the_cards_that_wait()
    {
        var order = EpisodeOrder.MostImportant([Question("card:held", "Held", held: 9), Question("card:due", "Due", held: 0) with { DueAt = Now.Date },
            Question("card:later", "Later", held: 0) with { DueAt = Now.AddDays(5) }], Now, Berlin);
        Assert.Equal(["card:due", "card:held", "card:later"], order.Select(item => item.OccurrenceId));
    }

    [Theory]
    [InlineData("German", "de", "Hallo. Das ist dein Update für Montag. Alles läuft. Gestern wurden 14 Karten fertig.")]
    [InlineData("Deutsch", "de", "Hallo. Das ist dein Update für Montag.")]
    [InlineData("English", "en", "Hello. This is your update for Monday.")]
    [InlineData("French", "en", "Hello. This is your update for Monday.")]
    public void The_script_speaks_the_language_of_the_readers(string language, string code, string start)
    {
        var words = EpisodeWords.For(language);
        Assert.Equal(code, words.Language);
        Assert.StartsWith(start, EpisodeWriter.Write(Day(), words)[0].Chapters[0].Text);
    }

    [Theory]
    // 06:44 and 06:45 in Berlin.
    [InlineData("2026-12-28T05:44:00Z", false, "2026-12-28T05:45:00Z")]
    [InlineData("2026-12-28T05:45:00Z", true, "2026-12-29T05:45:00Z")]
    // Summer time starts in the night before the next update.
    [InlineData("2026-03-28T22:00:00Z", true, "2026-03-29T04:45:00Z")]
    public void The_time_is_local_wall_time(string now, bool due, string next)
    {
        var at = DateTime.Parse(now, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var time = new TimeOnly(6, 45);
        Assert.Equal(due, EpisodeSchedule.Due(at, Berlin, time));
        Assert.Equal(DateTime.Parse(next, null, System.Globalization.DateTimeStyles.AdjustToUniversal), EpisodeSchedule.Next(at, Berlin, time));
    }

    private static DecisionBriefItem Question(string occurrence, string title, int held)
        => new(occurrence, "card", occurrence, DecisionBriefGroups.Questions, title, "The texts are ready.", Now.AddDays(-1))
        {
            Project = "harbor", HeldCards = held, Choices = 2, ChoiceLabels = ["This week", "In January"], Recommended = "This week",
        };

    private static EpisodeFacts Day()
    {
        static EpisodeText Text(string text, string kind) => new(text, new(kind, "ref", text));
        return new(Now, Berlin)
        {
            Health = NowHealthStates.Good,
            FinishedYesterday = new("now.days.2026-12-27", 14),
            Running = new("now.counts.running", 5),
            RunningCards = [Text("New menu", EpisodeSource.Card), Text("Faster start", EpisodeSource.Card)],
            Version = new(Text("96", EpisodeSource.Version), Now.AddHours(-20), true),
            Steps = [new(Text("First draft", EpisodeSource.Goal), Text("Websites for clients", EpisodeSource.Goal))],
            Goals = new("goals.running", 6),
            GoalsOnTrack = new("goals.on-track", 5),
            Night = new(new("report:one:decisions", 2), new("Raised the limit to 4", new(EpisodeSource.OperatorBrief, "one/limit", "3 → 4"))),
            Decisions = [Question("card:sites", "When do the websites go live?", 3) with { DueAt = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc) },
                Question("card:colour", "Which colour does the menu get?", 0)],
            Names = new Dictionary<string, string> { ["chief-of-staff"] = "Noa", ["release-manager"] = "Rowan" },
        };
    }
}
