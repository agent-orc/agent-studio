using System.Collections.Concurrent;
using AgentStudio.MorningRound;
using AgentStudio.Security;
using AgentStudio.Speech;

namespace AgentStudio.DailyUpdate;

/// <summary>
/// Writes, speaks and reads the daily update. What is still to do follows from the stored days and sounds, so nothing
/// is queued: a pass after a restart, a new key or a new month continues where the last one stopped.
/// </summary>
internal sealed class DailyUpdateService(EpisodeFactReader reader, EpisodeStore store, SpeechService speech, RoundSpeechService rounds,
    ProjectSettingsService settings, ProjectRegistry projects, IConfiguration configuration, TimeProvider clock, ILogger<DailyUpdateService> logger)
{
    /// <summary>Texts Google could not speak. They are tried again after a restart or when the Owner switches a project on.</summary>
    private readonly ConcurrentDictionary<SpeechRequest, bool> _failed = new();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---- The job ------------------------------------------------------------

    /// <summary>One pass: writes the episodes of today once their time has come, then speaks what is missing of the newest day.</summary>
    internal async Task PrepareAsync(CancellationToken ct)
    {
        if (!store.Available) return;
        var today = EpisodeSchedule.Today(Now, reader.Zone);
        if (EpisodeSchedule.Due(Now, reader.Zone, store.Settings().Time) && !store.Has(today)) await WriteAsync(today, ct);
        if (store.Days(today).FirstOrDefault() is { } newest) await SpeakAsync(newest, ct);
        speech.Prune();
    }

    private async Task WriteAsync(DateOnly today, CancellationToken ct)
    {
        var scope = Scope();
        if (scope.Count == 0) return;
        var since = EpisodeSchedule.Since(Now, store.Days(today).FirstOrDefault()?.WrittenAtUtc);
        // Null means that the board is not loaded yet; the next pass writes the day.
        if (await reader.ReadAsync(scope, since, ct) is not { } facts) return;
        var words = EpisodeWords.For(RoundGrounds.LanguageOf(configuration));
        store.Write(new(EpisodeDay.CurrentSchemaVersion, today, facts.NowUtc, words.Language,
            [.. scope.Select(project => project.Id)], EpisodeWriter.Write(facts, words)));
    }

    /// <summary>
    /// The projects that are switched on. While none is, the update covers every project as text only: no project
    /// has allowed that its script goes to Google.
    /// </summary>
    private IReadOnlyList<ProjectRecord> Scope()
    {
        var open = projects.List().Where(project => !project.Archived).ToArray();
        return open.Where(Enabled).ToArray() is { Length: > 0 } enabled ? enabled : open;
    }

    private async Task SpeakAsync(EpisodeDay day, CancellationToken ct)
    {
        // Midnight UTC after the last of the kept local days has ended in every time zone.
        var keepUntil = day.Date.AddDays(EpisodeStore.RetentionDays + 1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        foreach (var request in day.Episodes.SelectMany(episode => episode.Chapters).Select(chapter => Request(day, chapter)))
        {
            if (_failed.ContainsKey(request)) continue;
            var result = await speech.SpeakAsync(request, keepUntil, mayWait: true, () => Allowed(day), ct);
            if (result.Outcome == SpeechOutcome.Failed) _failed[request] = true;
            if (result.Outcome is SpeechOutcome.Withdrawn or SpeechOutcome.Limit or SpeechOutcome.NoKey) return;
        }
    }

    private static SpeechRequest Request(EpisodeDay day, EpisodeChapter chapter)
    {
        var voice = RoundVoice.Of(chapter.RoleId);
        // The signs are written out in English words, so only an English text gets them.
        return new(day.Language == EnglishEpisodeWords.Code ? RoundSpokenText.Speakable(chapter.Text, []) : chapter.Text, voice.Voice, voice.Style);
    }

    // ---- The switch of a project --------------------------------------------

    internal bool Enabled(ProjectRecord project) => settings.Get(rounds.SettingName(project)).DailyUpdateAloud;

    internal void SetEnabled(ProjectRecord project, bool enabled)
    {
        settings.SetDailyUpdateAloud(rounds.SettingName(project), enabled);
        if (enabled) _failed.Clear();
    }

    /// <summary>Whether every project the script draws from is switched on. Sound of a project that was switched off is not played either.</summary>
    private bool Allowed(EpisodeDay day) => day.Projects.All(id => projects.FindByIdOrDisplayName(id) is { } project && Enabled(project));

    // ---- The answers --------------------------------------------------------

    /// <summary>The time of the job with the zone it is meant in.</summary>
    internal (TimeOnly Time, TimeZoneInfo Zone) Time() => (store.Settings().Time, reader.Zone);

    /// <inheritdoc cref="EpisodeStore.SetTime"/>
    internal void SetTime(TimeOnly time) => store.SetTime(time);

    /// <summary>The kept episodes this person may read, the newest first.</summary>
    internal async Task<EpisodeListResponse> ListAsync(AccessViewer viewer, CancellationToken ct)
    {
        var (time, zone) = Time();
        var facts = await SoundAsync(ct);
        var days = Days(viewer).ToArray();
        return new([.. days.SelectMany(day => day.Episodes.Select(episode => Summary(day, episode, facts, day.Date == days[0].Date)))],
            EpisodeSchedule.Next(Now, zone, time));
    }

    /// <summary>One episode; null when it does not exist or this person may not read it.</summary>
    internal async Task<EpisodeResponse?> ReadAsync(AccessViewer viewer, string id, CancellationToken ct)
    {
        if (Find(viewer, id) is not var (day, episode, newest)) return null;
        var allowed = Allowed(day);
        return new(Summary(day, episode, await SoundAsync(ct), newest), [.. episode.Chapters.Select((chapter, index) =>
        {
            var sound = allowed ? speech.Find(Request(day, chapter)) : null;
            return new EpisodeChapterResponse(chapter.Kind, chapter.Title, new(chapter.RoleId, chapter.Name), chapter.Text, sound?.Seconds,
                sound is null ? null : DailyUpdateEndpoints.SoundUrl(id, index), chapter.Question?.OccurrenceId);
        })]);
    }

    /// <summary>The stored sound of a chapter; null when there is none or this person may not hear it.</summary>
    internal SpokenSound? Sound(AccessViewer viewer, string id, int chapter)
        => Find(viewer, id) is var (day, episode, _) && chapter >= 0 && chapter < episode.Chapters.Count && Allowed(day)
            ? speech.Find(Request(day, episode.Chapters[chapter])) : null;

    private (EpisodeDay Day, Episode Episode, bool Newest)? Find(AccessViewer viewer, string id)
    {
        var days = Days(viewer).ToArray();
        foreach (var day in days)
            if (day.Episodes.FirstOrDefault(episode => EpisodeSchedule.Id(day.Date, episode.Kind) == id) is { } episode) return (day, episode, day.Date == days[0].Date);
        return null;
    }

    /// <summary>The days whose every project this person may read.</summary>
    private IEnumerable<EpisodeDay> Days(AccessViewer viewer) => store.Days(EpisodeSchedule.Today(Now, reader.Zone))
        .Where(day => ProjectAccessAuthorization.AllowsTasks(viewer, day.Projects, IamPermissions.ProjectRead, projects));

    private sealed record SoundFacts(bool? LimitReached, bool HasKey);

    private async Task<SoundFacts> SoundAsync(CancellationToken ct)
    {
        bool? reached = null;
        // The texts do not depend on the budget, so they are served without it.
        try { reached = speech.Budget().Reached; }
        catch (Exception exception) when (SpeechEndpoints.Unreadable(exception)) { logger.LogError(exception, "speech-budget-unreadable"); }
        return new(reached, await speech.HasKeyAsync(ct));
    }

    private EpisodeSummary Summary(EpisodeDay day, Episode episode, SoundFacts facts, bool newest)
    {
        var allowed = Allowed(day);
        var requests = episode.Chapters.Select(chapter => Request(day, chapter)).ToArray();
        var sounds = allowed ? requests.Select(speech.Find).OfType<SpokenSound>().ToArray() : [];
        var missing = requests.Length - sounds.Length;
        // Only the newest day is still spoken, and nothing is spoken without a readable budget.
        var pending = newest && facts.LimitReached is not null;
        var state = RoundSpeechState.Of(allowed, pending && missing > 0 && facts.LimitReached == true, facts.HasKey || !pending,
            requests.Length, sounds.Length, pending ? requests.Count(_failed.ContainsKey) : missing);
        return new(EpisodeSchedule.Id(day.Date, episode.Kind), episode.Kind, day.Date, day.WrittenAtUtc,
            missing == 0 && sounds.Length > 0 ? Math.Round(sounds.Sum(sound => sound.Seconds), 1) : null,
            episode.Chapters.Count(chapter => chapter.Question is not null), [.. episode.Chapters.Select(chapter => chapter.Kind)],
            [.. episode.Chapters.Select(chapter => new EpisodeSpeaker(chapter.RoleId, chapter.Name)).DistinctBy(speaker => speaker.Role)], state);
    }
}
