using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.MorningRound;

/// <summary>
/// The rounds of the last 90 days (AGT-5543), one file per project and local day under
/// <c>.metadata/morning-rounds/&lt;workspace&gt;/&lt;project&gt;/&lt;date&gt;.json</c> of the installation
/// task repository. The only way to store a text runs <see cref="RoundTextValidator"/> first.
/// The files are runtime state; workspace commits exclude them.
/// </summary>
internal sealed partial class MorningRoundStore(IConfiguration configuration, ILogger<MorningRoundStore> logger, TimeProvider? clock = null)
{
    /// <summary>A round is kept for this many local days, its own day included.</summary>
    internal const int RetentionDays = 90;
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string? _root = RootOf(configuration);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();

    /// <summary>
    /// Checks the text and stores it as written, with the time, the digest of the facts and the values it uses.
    /// Returns the refusals; a refused text is not stored.
    /// </summary>
    internal IReadOnlyList<RoundTextRefusal> WriteText(string workspaceId, string projectId, RoundTextV1 text,
        IReadOnlyList<RoundFact> sessionFacts, DateOnly today)
    {
        var check = RoundTextValidator.Check(text, sessionFacts);
        if (check.Refusals.Count > 0) return check.Refusals;
        var now = _clock.GetUtcNow().UtcDateTime;
        var stored = text with { WrittenAtUtc = now, FactsDigest = RoundFact.Digest(sessionFacts), Facts = check.UsedFacts };
        var member = new RoundMember(text.RoleId, text.InstanceId, RoundMemberStates.Written, now, Text: stored);
        Change(workspaceId, projectId, text.Date, today, day => RoundMemberPolicy.WithText(day, member));
        return [];
    }

    /// <summary>
    /// Stores what a member objects to in its text of the day, or with null that it has no objection. The words of
    /// the text stay as they are. Returns the refusals; a refused objection is not stored.
    /// </summary>
    internal IReadOnlyList<RoundTextRefusal> WriteObjection(string workspaceId, string projectId, DateOnly date, string instanceId,
        RoundObjection? objection, IReadOnlyList<RoundFact> sessionFacts, DateOnly today)
    {
        IReadOnlyList<RoundTextRefusal> refusals = [];
        Change(workspaceId, projectId, date, today, day =>
        {
            if (!day.Members.Any(member => member.InstanceId == instanceId && member.Text is not null)) return null;
            var stored = objection;
            if (objection is not null)
            {
                var authors = day.Members.Where(member => member.Text is not null).Select(member => member.InstanceId!).ToArray();
                var check = RoundTextValidator.CheckObjection(objection, instanceId, authors, sessionFacts);
                refusals = check.Refusals;
                if (refusals.Count > 0) return null;
                stored = objection with { Facts = check.UsedFacts };
            }
            return day with
            {
                Members = day.Members.Select(member => member.InstanceId == instanceId
                    ? member with { Text = member.Text! with { Objection = stored } } : member).ToArray(),
            };
        });
        return refusals;
    }

    /// <summary>Stores what asking for objections led to. An objection of an earlier run of the day still counts.</summary>
    internal void WriteObjections(string workspaceId, string projectId, DateOnly date, RoundObjections objections, DateOnly today)
        => Change(workspaceId, projectId, date, today, day => day with
        {
            Objections = RoundMemberPolicy.HasObjection(day.Members) ? new(RoundObjectionStates.Raised) : objections,
        });

    /// <summary>Stores a state without a text. Returns false when the member's text of the day already stands.</summary>
    internal bool WriteState(string workspaceId, string projectId, DateOnly date, string roleId, string? instanceId,
        string state, string? reason, DateOnly today)
    {
        var member = new RoundMember(roleId, instanceId, state, _clock.GetUtcNow().UtcDateTime,
            state == RoundMemberStates.Failed ? reason : null);
        if (RoundMemberPolicy.Invalid(member) is { } invalid) throw new ArgumentException(invalid);
        return Change(workspaceId, projectId, date, today, day =>
            RoundMemberPolicy.Apply(day.Members, member) is { } members ? day with { Members = members } : null);
    }

    /// <summary>The round of a day, or the newest one; null when none is stored or it is past its retention.</summary>
    /// <exception cref="InvalidDataException">The file of the round cannot be read as a round.</exception>
    internal RoundDay? Read(string workspaceId, string projectId, DateOnly? date, DateOnly today)
    {
        if (_root is null) return null;
        var folder = Folder(workspaceId, projectId);
        var day = date ?? (Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").Select(DateOf).Where(found => found is { } known && Keeps(known, today)).Max()
            : null);
        return day is { } wanted && Keeps(wanted, today) ? Load(PathFor(folder, wanted)) : null;
    }

    /// <summary>Replaces the round of a day; false when <paramref name="change"/> leaves it as it is.</summary>
    private bool Change(string workspaceId, string projectId, DateOnly date, DateOnly today, Func<RoundDay, RoundDay?> change)
    {
        if (_root is null) throw new InvalidOperationException("A morning round requires the installation task repository.");
        if (date > today || !Keeps(date, today))
            throw new ArgumentOutOfRangeException(nameof(date), date, $"A round is stored for a day of the last {RetentionDays} days.");
        var path = PathFor(Folder(workspaceId, projectId), date);
        lock (_gate)
        {
            // An unreadable file throws here: replacing it would drop the texts of the other members.
            if (change(Load(path) ?? new RoundDay(RoundDay.CurrentSchemaVersion, workspaceId, projectId, date, [])) is not { } day) return false;
            DurableFile.WriteAllText(path, JsonSerializer.Serialize(day, Json));
            Prune();
        }
        return true;
    }

    private static RoundDay? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RoundDay>(File.ReadAllText(path), Json)
                is { SchemaVersion: RoundDay.CurrentSchemaVersion, Members: not null } day
                ? day : throw new InvalidDataException($"The morning round {path} has an unknown format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The morning round {path} is not valid JSON.", exception);
        }
    }

    /// <summary>
    /// Deletes the expired rounds of every project, so a project that writes no more rounds loses its old ones too.
    /// The UTC day can be one behind a local day; a round goes only when it is expired in every time zone.
    /// </summary>
    private void Prune()
    {
        var lastExpired = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime).AddDays(-RetentionDays - 1);
        try
        {
            foreach (var path in Directory.EnumerateFiles(_root!, "*.json", SearchOption.AllDirectories).ToArray())
                if (DateOf(path) is { } date && date <= lastExpired) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The round itself is stored; the next write tries again, and an expired round is not served.
            logger.LogWarning(exception, "morning-round-prune-failed");
        }
    }

    private static bool Keeps(DateOnly date, DateOnly today) => date > today.AddDays(-RetentionDays);

    private static DateOnly? DateOf(string path) => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), DateFormat,
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string PathFor(string folder, DateOnly date) =>
        Path.Combine(folder, date.ToString(DateFormat, CultureInfo.InvariantCulture) + ".json");

    /// <summary>False without an installation task repository; nothing can be stored then.</summary>
    internal bool Available => _root is not null;

    /// <summary>The folder of a project's rounds; <see cref="RoundRunStore"/> keeps its files there too.</summary>
    internal string Folder(string workspaceId, string projectId) => ProjectFolder(_root!, workspaceId, projectId);

    /// <summary>The folder of the stored rounds; null without an installation task repository.</summary>
    internal static string? RootOf(IConfiguration configuration) => configuration["TaskRepository"] is { Length: > 0 } repository
        ? Path.Combine(repository, ".metadata", "morning-rounds") : null;

    /// <summary>The place of a project below a folder of the morning round; ids that are no plain name are refused.</summary>
    internal static string ProjectFolder(string root, string workspaceId, string projectId)
    {
        if (!Segment().IsMatch(workspaceId) || !Segment().IsMatch(projectId))
            throw new ArgumentException("A morning round names a workspace id and a project id.");
        return Path.Combine(root, workspaceId, projectId);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();
}
