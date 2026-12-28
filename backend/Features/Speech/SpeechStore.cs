using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Speech;

/// <summary>A stored sound. <paramref name="KeepUntilUtc"/> is the latest time a caller asked to keep it for.</summary>
internal sealed record SpokenSound(int SchemaVersion, string Id, string Model, string Voice, double Seconds,
    IReadOnlyList<int> Levels, DateTime CreatedAtUtc, DateTime KeepUntilUtc)
{
    internal const int CurrentSchemaVersion = 1;
    internal string Url => SpeechEndpoints.SoundPrefix + Id;
}

/// <summary>
/// The spoken sounds under <c>.metadata/speech/sounds/</c> of the installation task repository: <c>&lt;id&gt;.wav</c>
/// and <c>&lt;id&gt;.json</c>. The id is the hash of text, voice, style and model. The JSON file is written last, so a
/// sound without it was interrupted and does not count. The files are runtime state; workspace commits exclude them.
/// </summary>
internal sealed partial class SpeechStore(IConfiguration configuration, TimeProvider clock, ILogger<SpeechStore> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan InterruptedWriteAge = TimeSpan.FromDays(1);
    private readonly string? _root = SpeechFolder(configuration) is { } folder ? Path.Combine(folder, "sounds") : null;
    private readonly object _gate = new();

    /// <summary>Null without an installation task repository.</summary>
    internal static string? SpeechFolder(IConfiguration configuration)
        => configuration["TaskRepository"] is { Length: > 0 } repository ? Path.Combine(repository, ".metadata", "speech") : null;

    internal bool Available => _root is not null;

    internal static string Id(SpeechRequest request, string model) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes<string[]>([request.Text, request.Voice, request.Style, model])));

    /// <summary>The sound of the request, from whichever model spoke it; null when it was never spoken.</summary>
    internal SpokenSound? Find(SpeechRequest request)
    {
        lock (_gate) return SpeechModels.All.Select(model => Load(Id(request, model))).FirstOrDefault(sound => sound is not null);
    }

    /// <summary>Finds the sound and keeps it at least until the given time.</summary>
    internal SpokenSound? FindAndKeep(SpeechRequest request, DateTime keepUntilUtc)
    {
        lock (_gate)
        {
            var sound = Find(request);
            if (sound is null || sound.KeepUntilUtc >= keepUntilUtc) return sound;
            sound = sound with { KeepUntilUtc = keepUntilUtc };
            DurableFile.WriteAllText(PathOf(sound.Id, "json"), JsonSerializer.Serialize(sound, Json));
            return sound;
        }
    }

    internal SpokenSound Write(SpeechRequest request, string model, SpeechAudio audio, DateTime keepUntilUtc)
    {
        var sound = new SpokenSound(SpokenSound.CurrentSchemaVersion, Id(request, model), model, request.Voice,
            Math.Round(audio.Seconds, 3), audio.Levels(), clock.GetUtcNow().UtcDateTime, keepUntilUtc);
        lock (_gate)
        {
            DurableFile.WriteAllBytes(PathOf(sound.Id, "wav"), audio.ToWav());
            DurableFile.WriteAllText(PathOf(sound.Id, "json"), JsonSerializer.Serialize(sound, Json));
        }
        return sound;
    }

    /// <summary>The WAV file of a stored sound; null for an unknown or malformed id.</summary>
    internal string? FileOf(string id)
    {
        if (_root is null || !SoundId().IsMatch(id)) return null;
        lock (_gate) return Load(id) is null ? null : PathOf(id, "wav");
    }

    /// <summary>Deletes every sound that no caller needs any more, and what an interrupted write left behind.</summary>
    internal void Prune()
    {
        if (_root is null || !Directory.Exists(_root)) return;
        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            lock (_gate)
            {
                foreach (var path in Directory.GetFiles(_root, "*.wav"))
                {
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (Load(id) is { } sound ? sound.KeepUntilUtc > now : File.GetLastWriteTimeUtc(path) > now - InterruptedWriteAge) continue;
                    File.Delete(PathOf(id, "json"));
                    File.Delete(path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next pass tries again; nothing depends on the deletion.
            logger.LogWarning(exception, "speech-prune-failed");
        }
    }

    private SpokenSound? Load(string id)
    {
        if (_root is null) return null;
        var path = PathOf(id, "json");
        if (!File.Exists(path) || !File.Exists(PathOf(id, "wav"))) return null;
        try
        {
            return JsonSerializer.Deserialize<SpokenSound>(File.ReadAllText(path), Json)
                is { SchemaVersion: SpokenSound.CurrentSchemaVersion, Levels: not null } sound && sound.Id == id ? sound : null;
        }
        catch (JsonException exception)
        {
            // An unreadable description is replaced when the text is spoken again.
            logger.LogWarning(exception, "speech-sound-unreadable id={Id}", id);
            return null;
        }
    }

    private string PathOf(string id, string extension) => Path.Combine(_root!, id + "." + extension);

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SoundId();
}
