using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AgentStudio.Speech;

/// <summary>Sound as 16-bit little-endian samples. Pure: reads and writes WAV and measures length and loudness.</summary>
internal sealed record SpeechAudio(int Rate, int Channels, byte[] Samples)
{
    internal const int LevelsPerSecond = 12;
    private const int DefaultRate = 24_000;
    private const int HeaderLength = 44;
    /// <summary>The quietest loudness shown above 0, in decibels below full scale.</summary>
    private const double QuietestDecibels = 50;

    private int FrameLength => Channels * sizeof(short);
    private int Frames => Samples.Length / FrameLength;
    internal double Seconds => (double)Frames / Rate;

    /// <summary>
    /// Reads a WAV file, or raw samples whose type names the rate (<c>audio/L16;rate=24000</c>).
    /// Null for another format and for sound without a sample.
    /// </summary>
    internal static SpeechAudio? Read(string? mimeType, byte[] data)
    {
        var audio = IsWav(data) ? ReadWav(data) : ReadRaw(mimeType, data);
        return audio is { Frames: > 0 } ? audio : null;
    }

    /// <summary>One sound from the pieces of an answer; null when there is none or their formats differ.</summary>
    internal static SpeechAudio? Join(IReadOnlyList<SpeechAudio> pieces)
        => pieces.Count == 0 || pieces.Any(piece => (piece.Rate, piece.Channels) != (pieces[0].Rate, pieces[0].Channels))
            ? null : pieces[0] with { Samples = pieces.SelectMany(piece => piece.Samples).ToArray() };

    internal byte[] ToWav()
    {
        var wav = new byte[HeaderLength + Samples.Length];
        var header = wav.AsSpan();
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], wav.Length - 8);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], Rate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], Rate * FrameLength);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)FrameLength);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], Samples.Length);
        Samples.CopyTo(header[HeaderLength..]);
        return wav;
    }

    /// <summary>
    /// Twelve loudness values per second from 0 to 100: the root mean square of the samples in decibels,
    /// where 100 is full scale and 0 is 50 decibels below it or less.
    /// </summary>
    internal IReadOnlyList<int> Levels()
    {
        var levels = new int[(int)Math.Ceiling(Frames * (double)LevelsPerSecond / Rate)];
        for (var index = 0; index < levels.Length; index++)
        {
            var start = (int)((long)index * Rate / LevelsPerSecond) * FrameLength;
            var end = Math.Min((int)((long)(index + 1) * Rate / LevelsPerSecond), Frames) * FrameLength;
            double sum = 0;
            for (var offset = start; offset < end; offset += sizeof(short))
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(Samples.AsSpan(offset)) / 32768d;
                sum += sample * sample;
            }
            var loudness = Math.Sqrt(sum / Math.Max(1, (end - start) / sizeof(short)));
            levels[index] = loudness <= 0 ? 0
                : (int)Math.Round(Math.Clamp((20 * Math.Log10(loudness) + QuietestDecibels) / QuietestDecibels, 0, 1) * 100);
        }
        return levels;
    }

    private static bool IsWav(ReadOnlySpan<byte> data)
        => data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WAVE"u8);

    private static SpeechAudio? ReadWav(byte[] data)
    {
        (int Rate, int Channels)? format = null;
        for (long offset = 12; offset + 8 <= data.Length;)
        {
            var name = Encoding.ASCII.GetString(data, (int)offset, 4);
            // A writer that did not know the length leaves it at its maximum; the rest of the file is the chunk then.
            var declared = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)offset + 4));
            var remaining = data.Length - offset - 8;
            var length = declared == uint.MaxValue ? remaining : declared;
            if (length > remaining) return null;
            var chunk = data.AsSpan((int)offset + 8, (int)length);
            if (name == "fmt " && length >= 16)
            {
                var channels = BinaryPrimitives.ReadInt16LittleEndian(chunk[2..]);
                var rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                if (BinaryPrimitives.ReadInt16LittleEndian(chunk[14..]) != 16 || !Plausible(rate, channels)) return null;
                format = (rate, channels);
            }
            else if (name == "data")
                return format is { } known ? new(known.Rate, known.Channels, chunk.ToArray()) : null;
            offset += 8 + length + length % 2;
        }
        return null;
    }

    private static SpeechAudio? ReadRaw(string? mimeType, byte[] data)
    {
        var fields = (mimeType ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.FirstOrDefault()?.ToLowerInvariant() is not ("audio/l16" or "audio/pcm")) return null;
        int Field(string name, int fallback) => fields.Select(field => field.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(pair => pair.Length == 2 && pair[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(pair => int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0)
            .Append(fallback).First();
        var (rate, channels) = (Field("rate", DefaultRate), Field("channels", 1));
        return Plausible(rate, channels) ? new(rate, channels, data) : null;
    }

    private static bool Plausible(int rate, int channels) => rate is >= 8_000 and <= 192_000 && channels is 1 or 2;
}
