using System.Buffers.Binary;
using AgentStudio.Speech;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: a price takes its day as an argument.
/// <summary>AGT-5606: WAV and raw samples, length, loudness, prices and the next try.</summary>
public sealed class SpeechAudioTests
{
    [Fact]
    public void Raw_samples_get_a_wav_header_that_reads_back()
    {
        var samples = Tone(24_000, 0.5);
        var raw = SpeechAudio.Read("audio/L16;codec=pcm;rate=24000", samples)!;
        Assert.Equal((24_000, 1, 1.0), (raw.Rate, raw.Channels, raw.Seconds));

        var wav = raw.ToWav();
        Assert.Equal(samples.Length + 44, wav.Length);
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal(wav.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        var read = SpeechAudio.Read("audio/wav", wav)!;
        Assert.Equal((raw.Rate, raw.Channels), (read.Rate, read.Channels));
        Assert.Equal(samples, read.Samples);
    }

    [Fact]
    public void A_wav_file_may_hold_other_chunks_and_an_open_length()
    {
        var wav = new SpeechAudio(16_000, 1, Tone(16_000, 0.5)).ToWav();
        byte[] extra = [.. "LIST"u8, 3, 0, 0, 0, 1, 2, 3, 0];
        byte[] open = [.. wav[..36], .. extra, .. wav[36..]];
        BinaryPrimitives.WriteUInt32LittleEndian(open.AsSpan(36 + extra.Length + 4), uint.MaxValue);
        Assert.Equal((16_000, 1.0), (SpeechAudio.Read(null, open)!.Rate, SpeechAudio.Read(null, open)!.Seconds));
    }

    [Theory]
    [InlineData("audio/mpeg", 100)]
    [InlineData("audio/L16;rate=0", 100)]
    [InlineData("audio/L16;rate=24000", 0)]
    [InlineData(null, 100)]
    public void Another_format_or_no_sample_is_no_sound(string? type, int length)
        => Assert.Null(SpeechAudio.Read(type, new byte[length]));

    [Fact]
    public void A_wav_file_with_a_cut_header_is_no_sound()
        => Assert.Null(SpeechAudio.Read("audio/wav", new SpeechAudio(24_000, 1, new byte[8]).ToWav()[..30]));

    [Fact]
    public void A_recording_cut_before_its_declared_end_is_no_sound()
    {
        var wav = new SpeechAudio(24_000, 1, Tone(24_000, 0.5)).ToWav();
        Assert.Null(SpeechAudio.Read("audio/wav", wav[..^24_000]));
    }

    [Fact]
    public void Loudness_has_twelve_values_per_second_from_silence_to_full_scale()
    {
        byte[] samples = [.. new byte[24_000], .. Tone(12_000, 1.0), .. Tone(2_000, 0.1)];
        var levels = new SpeechAudio(24_000, 1, samples).Levels();
        Assert.Equal(13, levels.Count);
        Assert.All(levels.Take(6), level => Assert.Equal(0, level));
        Assert.All(levels.Skip(6).Take(6), level => Assert.Equal(100, level));
        // A tenth of full scale is 20 decibels below it.
        Assert.Equal(60, levels[12]);
    }

    [Fact]
    public void The_price_follows_the_model_and_the_day()
    {
        // 4,000 characters are 1,000 tokens, 40 seconds are 1,000 tokens.
        var request = new SpeechRequest(new string('a', 3_990), "Kore", new string('b', 10));
        decimal Usd(string model, DateOnly day) => SpeechPrices.Usd(model, request, 40, day);
        var before = new DateOnly(2026, 12, 31);
        Assert.Equal(0.0095m, Usd(SpeechModels.Flash, before));
        Assert.Equal(0.0065m, Usd(SpeechModels.FlashLite, before));
        Assert.Equal(0.0190m, Usd(SpeechModels.Flash, before.AddDays(1)));
        Assert.Equal(0.0130m, Usd(SpeechModels.FlashLite, before.AddDays(1)));
    }

    [Fact]
    public void A_quota_answer_changes_the_model_then_waits_and_ends_after_three_tries()
    {
        var second = SpeechAttempt.First.After(SpeechFailure.Quota, TimeSpan.FromSeconds(30), mayWait: true);
        Assert.Equal(new(2, SpeechModels.FlashLite, TimeSpan.Zero), second);
        Assert.Equal(new(3, SpeechModels.FlashLite, TimeSpan.FromSeconds(60)), second!.After(SpeechFailure.Quota, null, mayWait: true));
        Assert.Equal(TimeSpan.FromSeconds(30), second.After(SpeechFailure.Quota, TimeSpan.FromSeconds(30), mayWait: true)!.Pause);
        Assert.Equal(TimeSpan.FromMinutes(2), second.After(SpeechFailure.Quota, TimeSpan.FromHours(9), mayWait: true)!.Pause);
        Assert.Null(second.After(SpeechFailure.Quota, null, mayWait: false));
        Assert.Null(new SpeechAttempt(3, SpeechModels.FlashLite, TimeSpan.Zero).After(SpeechFailure.Quota, null, mayWait: true));
    }

    [Theory]
    [InlineData("Unavailable", true, true)]
    [InlineData("Unavailable", false, false)]
    [InlineData("NoSound", true, true)]
    [InlineData("Rejected", true, false)]
    [InlineData("KeyRefused", true, false)]
    public void Only_a_passing_failure_is_tried_again(string failure, bool mayWait, bool again)
        => Assert.Equal(again ? SpeechModels.Flash : null,
            SpeechAttempt.First.After(Enum.Parse<SpeechFailure>(failure), null, mayWait)?.Model);

    /// <summary>One sample per period at a constant distance from zero, so the loudness is exact.</summary>
    internal static byte[] Tone(int frames, double height)
    {
        var samples = new byte[frames * 2];
        for (var frame = 0; frame < frames; frame++)
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(frame * 2), (short)((frame % 2 == 0 ? 1 : -1) * height * short.MaxValue));
        return samples;
    }
}
