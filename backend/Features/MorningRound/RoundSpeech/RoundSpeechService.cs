using System.Collections.Concurrent;
using AgentStudio.Speech;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>
/// The answer of <c>GET /api/projects/{projectName}/morning-round/speech</c> for the newest round.
/// A part appears when its sound is stored; its text is the text that was spoken.
/// </summary>
internal sealed record RoundSpeechResponse(string State, IReadOnlyList<RoundSpeechMember> Members);

internal sealed record RoundSpeechMember(string InstanceId, string RoleId, string Voice, double Rate, int? FixedParts,
    IReadOnlyList<RoundSpeechPart> Parts);

internal sealed record RoundSpeechPart(string Text, double Seconds, IReadOnlyList<int> Levels, string Url);

/// <summary>
/// The sound of the morning rounds. What is still to do follows from the stored rounds and sounds, so nothing is
/// queued: a pass after a restart, a new key or a new month continues where the last one stopped.
/// </summary>
internal sealed class RoundSpeechService(MorningRoundService rounds, SpeechService speech, ProjectSettingsService settings,
    ProjectRegistry projects, TaskScannerService scanner, ITeamMemberPresentations presentations, ILogger<RoundSpeechService> logger)
{
    /// <summary>A sound is kept for a round of this many local days, the day of the round included.</summary>
    internal const int RetentionDays = 7;

    /// <summary>
    /// Sounds whose tries are used up. They are tried again after a restart or when the Owner switches the setting
    /// on, so a text that Google cannot speak does not cost money with every pass.
    /// </summary>
    private readonly ConcurrentDictionary<SpeechRequest, bool> _failed = new();

    private sealed record Member(RoundMember Entry, RoundVoice Voice, IReadOnlyList<SpeechRequest> Parts);
    private sealed record Round(DateOnly Date, IReadOnlyList<Member> Members);

    /// <summary>The sound of the newest round; null for an unknown project.</summary>
    internal async Task<RoundSpeechResponse?> ReadAsync(string projectName, CancellationToken ct)
    {
        if (rounds.FindProject(projectName) is not { } project) return null;
        if (!Enabled(project)) return new(RoundSpeechState.Off, []);
        var members = Newest(project)?.Members ?? [];
        var answer = members.Select(member => new RoundSpeechMember(member.Entry.InstanceId!, member.Entry.RoleId,
            member.Voice.Voice, member.Voice.Rate, member.Voice.FixedParts,
            [.. member.Parts.Select(part => (part.Text, Sound: speech.Find(part))).Where(part => part.Sound is not null)
                .Select(part => new RoundSpeechPart(part.Text, part.Sound!.Seconds, part.Sound.Levels, part.Sound.Url))])).ToArray();
        return new(RoundSpeechState.Of(true, speech.Budget().Reached, await speech.HasKeyAsync(ct),
            members.Sum(member => member.Parts.Count), answer.Sum(member => member.Parts.Count),
            members.Sum(member => member.Parts.Count(_failed.ContainsKey))), answer);
    }

    /// <summary>
    /// One pass: speaks what is missing of the newest round of every project with the setting on, one sound after
    /// the other, then deletes the sounds no round needs any more.
    /// </summary>
    internal async Task PrepareAsync(CancellationToken ct)
    {
        foreach (var project in projects.List().Where(project => !project.Archived))
        {
            try
            {
                if (Enabled(project) && Newest(project) is { } round) await PrepareAsync(project, round, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // The round is stored and stays readable; the next pass tries again.
                logger.LogError(exception, "morning-round-speech-failed project={ProjectId}", project.Id);
            }
        }
        speech.Prune();
    }

    private async Task PrepareAsync(ProjectRecord project, Round round, CancellationToken ct)
    {
        // Midnight UTC after the last of the seven local days has ended in every time zone.
        var keepUntil = round.Date.AddDays(RetentionDays + 1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        foreach (var part in round.Members.SelectMany(member => member.Parts))
        {
            if (_failed.ContainsKey(part)) continue;
            var result = await speech.SpeakAsync(part, keepUntil, mayWait: true, () => Enabled(project), ct);
            if (result.Outcome == SpeechOutcome.Failed) _failed[part] = true;
            if (result.Outcome == SpeechOutcome.Withdrawn) return;
        }
    }

    internal bool Enabled(ProjectRecord project) => settings.Get(SettingName(project)).ReadMorningRoundAloud;

    internal void SetEnabled(ProjectRecord project, bool enabled)
    {
        settings.SetReadMorningRoundAloud(SettingName(project), enabled);
        if (enabled) _failed.Clear();
    }

    /// <summary>Project settings are stored under the name of the watch path.</summary>
    internal string SettingName(ProjectRecord project) => scanner.GetWatchPaths()
        .FirstOrDefault(path => projects.FindByStorageLocation(path.Path)?.Id == project.Id)?.Name ?? project.DisplayName;

    private Round? Newest(ProjectRecord project)
    {
        if (rounds.Read(project, null) is not { } day || day.Date <= rounds.Today(project).AddDays(-RetentionDays)) return null;
        var team = presentations.For(project.WorkspaceId, project.Id);
        return new(day.Date, [.. day.Members.Where(member => member is { Text: not null, InstanceId: not null }).Select(member =>
        {
            var (name, rate, parts) = team.Speech(member.InstanceId!);
            var voice = RoundVoice.Of(member.RoleId, name, rate, parts);
            return new Member(member, voice, [.. RoundSpokenText.Parts(member.Text!).Select(text => new SpeechRequest(text, voice.Voice, voice.Style))]);
        })]);
    }
}
