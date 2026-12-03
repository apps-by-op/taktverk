using System.Text.Json;
using Taktverk.Core;
using Taktverk.Core.Audio;
using Xunit.Abstractions;

namespace Taktverk.Tests;

/// <summary>Stage 3: measurements checked against synthetic signals with known answers.</summary>
public sealed class AudioTests(ITestOutputHelper output) : IDisposable
{
    private const int Rate = 48000;
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("taktverk-audio-");

    public void Dispose() => _work.Delete(true);

    internal static float[] Sine(double hz, double amplitude, double seconds, double phase = 0, int rate = Rate)
    {
        var x = new float[(int)Math.Round(seconds * rate)];
        for (var i = 0; i < x.Length; i++) x[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate + phase));
        return x;
    }

    private static float[] Add(float[] a, float[] b) => a.Zip(b, (x, y) => x + y).ToArray();
    private static float[] Scale(float[] a, double gain) => a.Select(x => (float)(x * gain)).ToArray();

    private static float[] Shift(float[] a, int samples)
    {
        var result = new float[a.Length];
        Array.Copy(a, 0, result, samples, a.Length - samples);
        return result;
    }

    private string Save(string name, params float[][] channels)
    {
        var path = Path.Combine(_work.FullName, name);
        WavFile.Write(path, Rate, channels, 32);
        return path;
    }

    private static double Band(AudioOverall overall, string band) => overall.Bands.Single(b => b.Band == band).RmsDbfs;

    // ── Known signals ────────────────────────────────────────────────────────

    [Fact]
    public void A_sine_of_known_amplitude_reads_the_expected_peak_rms_and_band()
    {
        var result = AudioAnalyzer.Analyze(Save("sine.wav", Sine(1000, 0.5, 2)), windowSeconds: 0.5);

        Assert.Equal(-6.02, result.Overall.SamplePeakDbfs, 1);
        Assert.Equal(-9.03, result.Overall.RmsDbfs, 1);
        Assert.Equal(-9.03, Band(result.Overall, "mid"), 1);
        Assert.All(result.Overall.Bands.Where(b => b.Band != "mid"), b => Assert.True(b.RmsDbfs < -60, $"{b.Band} {b.RmsDbfs}"));
        Assert.Null(result.Overall.Correlation);
        Assert.Equal(4, result.Windows.Count);
        Assert.All(result.Windows, w => Assert.Equal(-9.03, w.RmsDbfs, 1));
        Assert.Equal(0.5, result.Windows[1].StartSeconds);
        Assert.Contains(result.Method, m => m.Contains("dBFS"));
        Assert.Equal("sine.wav", result.File.File);
    }

    [Theory]
    [InlineData(40, "sub")]
    [InlineData(85, "bass")]
    [InlineData(170, "upper_bass")]
    [InlineData(350, "low_mid")]
    [InlineData(3500, "high_mid")]
    [InlineData(10000, "high")]
    public void A_sine_lands_in_the_band_that_contains_its_frequency(double hz, string band)
    {
        var result = AudioAnalyzer.Analyze(Save("band.wav", Sine(hz, 0.25, 2)));

        Assert.InRange(Band(result.Overall, band), -15.05 - 0.2, -15.05 + 0.2);
        Assert.Equal(band, result.Overall.Bands.MaxBy(b => b.RmsDbfs)!.Band);
    }

    [Fact]
    public void Silence_reads_the_floor_and_has_no_loudness_or_correlation()
    {
        var silence = new float[Rate * 2];
        var result = AudioAnalyzer.Analyze(Save("silence.wav", silence, silence));

        Assert.Equal(-120, result.Overall.SamplePeakDbfs);
        Assert.Equal(-120, result.Overall.RmsDbfs);
        Assert.Null(result.Overall.IntegratedLufs);
        Assert.Null(result.Overall.Correlation);
        Assert.All(result.Overall.Bands, b => Assert.Equal(-120, b.RmsDbfs));
    }

    [Fact]
    public void Mono_dual_mono_and_opposite_polarity_are_told_apart_by_correlation()
    {
        var tone = Sine(220, 0.5, 2);
        var mono = AudioAnalyzer.Analyze(Save("mono.wav", tone));
        var dual = AudioAnalyzer.Analyze(Save("dual.wav", tone, tone));
        var opposite = AudioAnalyzer.Analyze(Save("opposite.wav", tone, Scale(tone, -1)));
        var unrelated = AudioAnalyzer.Analyze(Save("unrelated.wav", tone, Sine(220, 0.5, 2, Math.PI / 2)));

        Assert.Null(mono.Overall.Correlation);
        Assert.Equal(1, dual.Overall.Correlation);
        Assert.Equal(-1, opposite.Overall.Correlation);
        Assert.Equal(0, unrelated.Overall.Correlation!.Value, 2);
        Assert.Equal(mono.Overall.RmsDbfs, dual.Overall.RmsDbfs);
        Assert.Equal(mono.Overall.RmsDbfs, opposite.Overall.RmsDbfs);
        Assert.All(opposite.Windows, w => Assert.Equal(-1, w.Correlation));
    }

    [Fact]
    public void Loudness_matches_the_sine_references()
    {
        // EBU Tech 3341 case 1: 1 kHz stereo sine at -23 dBFS reads -23.0 LUFS (±0.1).
        var reference = Sine(1000, Math.Pow(10, -23 / 20.0), 20);
        Assert.Equal(-23.0, AudioAnalyzer.Analyze(Save("ebu.wav", reference, reference)).Overall.IntegratedLufs!.Value, 1);

        // ITU-R BS.1770: a full-scale 1 kHz sine in one channel reads -3.01 LKFS.
        Assert.Equal(-3.01, AudioAnalyzer.Analyze(Save("itu.wav", Sine(1000, 1, 5))).Overall.IntegratedLufs!.Value, 1);

        // The gate ignores silence around the signal. Only the few blocks that straddle its edges pull the value down.
        var padded = new float[Rate * 20];
        Array.Copy(reference, 0, padded, Rate * 5, Rate * 10);
        Assert.InRange(AudioAnalyzer.Analyze(Save("gated.wav", padded, padded)).Overall.IntegratedLufs!.Value, -23.2, -23.0);

        // 44.1 kHz gives the same reading.
        var path = Path.Combine(_work.FullName, "ebu441.wav");
        var low = Sine(1000, Math.Pow(10, -23 / 20.0), 10, rate: 44100);
        WavFile.Write(path, 44100, [low, low]);
        Assert.Equal(-23.0, AudioAnalyzer.Analyze(path).Overall.IntegratedLufs!.Value, 1);
    }

    [Fact]
    public void True_peak_finds_the_peak_between_samples()
    {
        // A sine at a quarter of the sample rate, sampled 45° off its crests: every sample is 3 dB below the real peak.
        var result = AudioAnalyzer.Analyze(Save("intersample.wav", Sine(Rate / 4.0, 1, 1, Math.PI / 4)));

        Assert.Equal(-3.01, result.Overall.SamplePeakDbfs, 1);
        Assert.InRange(result.Overall.TruePeakDbtp, -0.3, 0.3);

        var plain = AudioAnalyzer.Analyze(Save("plain.wav", Sine(100, 0.5, 1)));
        Assert.Equal(plain.Overall.SamplePeakDbfs, plain.Overall.TruePeakDbtp, 1);
    }

    // ── Files ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void Wav_files_are_read_at_each_supported_bit_depth(int bits)
    {
        var path = Path.Combine(_work.FullName, $"depth{bits}.wav");
        WavFile.Write(path, 44100, [Sine(440, 0.5, 1, rate: 44100), Sine(440, 0.25, 1, rate: 44100)], bits);

        var audio = WavFile.Read(path);
        Assert.Equal((44100, 2, bits, 44100), (audio.SampleRate, audio.Channels, audio.BitDepth, audio.Frames));
        Assert.Equal(0.5, audio.Samples[0].Max(), 3);
        Assert.Equal(0.25, audio.Samples[1].Max(), 3);
    }

    [Fact]
    public void A_passage_can_be_selected_and_bad_input_gives_a_structured_error()
    {
        var path = Save("two-parts.wav", [.. new float[Rate], .. Sine(1000, 0.5, 1)]);

        var part = AudioAnalyzer.Analyze(path, tempo: 120, startSeconds: 1, durationSeconds: 1);
        Assert.Equal(-9.03, part.Overall.RmsDbfs, 1);
        Assert.Equal((1.0, 1.0, 2.0), (part.File.StartSeconds, part.File.DurationSeconds, part.File.FileSeconds));
        Assert.Equal((1, 3.0), (part.Windows[0].Bar!.Value, part.Windows[0].Beat!.Value));

        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => AudioAnalyzer.Analyze(Path.Combine(_work.FullName, "none.wav"))).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => AudioAnalyzer.Analyze(path, startSeconds: 5)).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => AudioAnalyzer.Analyze(path, windowSeconds: 0)).Code);

        var cut = Path.Combine(_work.FullName, "cut.wav");
        File.WriteAllBytes(cut, File.ReadAllBytes(path)[..30]);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => AudioAnalyzer.Analyze(cut)).Code);

        var text = Path.Combine(_work.FullName, "notes.wav");
        File.WriteAllText(text, "this is not audio at all");
        var error = Assert.Throws<TaktverkException>(() => AudioAnalyzer.Analyze(text));
        Assert.Equal(ErrorCodes.Unsupported, error.Code);
        Assert.DoesNotContain(_work.FullName, error.Message);
    }

    // ── Kick and sub ─────────────────────────────────────────────────────────

    private const double Tempo = 120;
    private const double BeatSeconds = 0.5;
    private const double PassageSeconds = 16; // eight bars of 4/4 at 120 BPM

    /// <summary>A 48 Hz kick on every beat: 3 ms attack, 60 ms decay.</summary>
    private static float[] Kick()
    {
        var x = new float[(int)(PassageSeconds * Rate)];
        for (var beat = 0; beat < PassageSeconds / BeatSeconds; beat++)
        {
            var start = (int)(beat * BeatSeconds * Rate);
            for (var i = 0; i < 0.4 * Rate; i++)
            {
                var t = (double)i / Rate;
                x[start + i] += (float)(0.8 * Math.Min(1, t / 0.003) * Math.Exp(-t / 0.06) * Math.Sin(2 * Math.PI * 48 * t));
            }
        }
        return x;
    }

    /// <summary>A sub that sits at 180 Hz, out of the kick's way, except from bar 5 to the last kick of bar 6
    /// (8.0–11.75 s), where it drops to 48 Hz, in phase with the kick.</summary>
    private static float[] Sub(double polarity = 1)
    {
        var x = new float[(int)(PassageSeconds * Rate)];
        for (var i = 0; i < x.Length; i++)
        {
            var t = (double)i / Rate;
            // 20 ms crossfades at 8.0 and 11.75 s, so the change of note itself makes no click.
            var low = Math.Clamp((t - 8) / 0.02, 0, 1) * Math.Clamp((11.75 - t) / 0.02, 0, 1);
            x[i] = (float)(polarity * 0.4 * (low * Math.Sin(2 * Math.PI * 48 * (t - 8)) + (1 - low) * Math.Sin(2 * Math.PI * 180 * t)));
        }
        return x;
    }

    [Fact]
    public void The_synthetic_conflict_is_found_in_the_right_band_and_the_right_bars()
    {
        float[] kick = Kick(), sub = Sub();
        var result = AudioAnalyzer.AnalyzeLowEnd(
            Save("kick.wav", kick), Save("sub.wav", sub), Save("mix.wav", Add(kick, sub)), tempo: Tempo);

        output.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(result.Alignment.Aligned, string.Join(" ", result.Alignment.Deviations));
        Assert.Equal((true, 0, false), (result.Alignment.Checks[0].Determined, result.Alignment.Checks[0].LagSamples, result.Alignment.Checks[0].PolarityInverted));

        // Right band.
        Assert.Equal("sub", result.StrongestOverlapBand);
        var band = result.Bands.Single(b => b.Band == "sub");
        // Elsewhere only the click of the kick's attack meets the sub, far lower in level.
        Assert.All(result.Bands.Where(b => b.Band != "sub"), b => Assert.True((b.PeakOverlapDbfs ?? -120) < band.PeakOverlapDbfs - 15, $"{b.Band} {b.PeakOverlapDbfs}"));

        // Right time: one interval per kick in bars 5 and 6 (8–12 s), none elsewhere.
        Assert.Equal(8, band.IntervalCount);
        Assert.All(band.Intervals, i => Assert.InRange(i.StartSeconds, 8 - 0.06, 11.75));
        Assert.All(band.Intervals, i => Assert.InRange(i.EndSeconds, 8, 11.75 + 0.08));
        Assert.Equal([5, 5, 5, 5, 6, 6, 6, 6], band.Intervals.Select(i => i.Bar!.Value));
        Assert.Equal([1, 2, 3, 4, 1, 2, 3, 4], band.Intervals.Select(i => (int)i.Beat!.Value));
        Assert.All(band.Intervals, i => Assert.InRange(i.Beat!.Value % 1, 0, 0.15));
        Assert.InRange(band.Intervals[0].PeakSeconds, 8.0, 8.05);
        Assert.InRange(band.OverlapShare, 0.02, 0.25);

        // The stems are in phase here, so they reinforce each other, and the mix is exactly their sum.
        Assert.All(band.Intervals, i => Assert.InRange(i.InteractionDb, 1, 3.1));
        Assert.Equal(0, band.MixMinusSumDb!.Value, 1);

        // Onsets and the low end after them.
        Assert.Equal(32, result.Onsets.Count);
        Assert.Equal(BeatSeconds, result.Onsets.MedianIntervalSeconds!.Value, 2);
        Assert.Equal(0, result.Onsets.FirstSeconds[0], 2);
        var after = result.AfterOnset!.Bands.Single(b => b.Band == "sub");
        var at = result.AfterOnset.MsAfterOnset.ToList();
        Assert.True(after.KickDbfs[at.IndexOf(20)] > after.KickDbfs[at.IndexOf(200)] + 15, "the kick decays after its onset");
        Assert.Contains(result.Notes, n => n.Contains("measurement"));
    }

    [Fact]
    public void Opposite_polarity_shows_up_as_cancellation()
    {
        float[] kick = Kick(), sub = Sub(-1);
        var result = AudioAnalyzer.AnalyzeLowEnd(Save("kick.wav", kick), Save("sub.wav", sub), tempo: Tempo);

        var band = result.Bands.Single(b => b.Band == "sub");
        Assert.Equal(8, band.IntervalCount);
        Assert.All(band.Intervals, i => Assert.True(i.InteractionDb < -1, $"{i.StartSeconds}: {i.InteractionDb}"));
        Assert.False(result.Alignment.Aligned);
        Assert.Contains(result.Alignment.Deviations, d => d.Contains("No mix file"));
    }

    [Fact]
    public void A_deliberate_offset_and_a_length_difference_are_reported_before_the_comparison()
    {
        float[] kick = Kick(), sub = Sub();
        const int offset = 240; // 5 ms at 48 kHz
        var mix = Shift(Add(kick, sub), offset)[..^1000];
        var result = AudioAnalyzer.AnalyzeLowEnd(Save("kick.wav", kick), Save("sub.wav", sub), Save("mix.wav", mix), tempo: Tempo);

        Assert.False(result.Alignment.Aligned);
        Assert.Equal((true, -offset, -5.0), (result.Alignment.Checks[0].Determined, result.Alignment.Checks[0].LagSamples, result.Alignment.Checks[0].LagMs));
        Assert.Contains(result.Alignment.Deviations, d => d.Contains("240 samples") && d.Contains("early"));
        Assert.Contains(result.Alignment.Deviations, d => d.Contains("1000 samples") && d.Contains("shorter"));
    }

    [Fact]
    public void Different_sample_rates_are_refused()
    {
        var other = Path.Combine(_work.FullName, "sub441.wav");
        WavFile.Write(other, 44100, [Sine(50, 0.4, 2, rate: 44100)]);

        var error = Assert.Throws<TaktverkException>(() => AudioAnalyzer.AnalyzeLowEnd(Save("kick.wav", Sine(50, 0.4, 2)), other));
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Contains(error.Details, d => d.Contains("44100"));
    }

    // ── A/B ──────────────────────────────────────────────────────────────────

    [Fact]
    public void An_a_b_comparison_reports_the_change_in_the_right_band_and_is_repeatable()
    {
        float[] low = Sine(50, 0.4, 8), mid = Sine(1000, 0.2, 8);
        var before = Save("before.wav", Add(low, mid));
        var after = Save("after.wav", Add(Scale(low, 0.5), mid));

        var result = AudioAnalyzer.Compare(before, after, tempo: Tempo);

        Assert.True(result.Alignment.Aligned, string.Join(" ", result.Alignment.Deviations));
        Assert.Equal(-6.02, result.BandChanges.Single(b => b.Band == "sub").ChangeDb, 1);
        Assert.Equal(0, result.BandChanges.Single(b => b.Band == "mid").ChangeDb, 1);
        Assert.True(result.RmsDbfs.Change < 0);
        Assert.Equal(result.RmsDbfs.After - result.RmsDbfs.Before, result.RmsDbfs.Change, 2);

        // The residual is the removed half of the 50 Hz tone: amplitude 0.2, so -16.99 dBFS RMS.
        Assert.Equal(-16.99, result.ResidualDbfs!.Value, 1);

        // Level matching is for listening only and brings "after" back up; the measurements above use the original gain.
        Assert.Equal("integrated loudness (LUFS)", result.ListeningMatch.Basis);
        Assert.Equal(result.IntegratedLufs.Before!.Value - result.IntegratedLufs.After!.Value, result.ListeningMatch.GainDbForAfter, 2);
        Assert.True(result.ListeningMatch.GainDbForAfter > 0);

        Assert.Equal(16, result.Windows.Count);
        Assert.All(result.Windows, w => Assert.Equal(-6.02, w.BandChangesDb[0], 1));
        Assert.Equal((2, 1.0), (result.Windows[4].Bar!.Value, result.Windows[4].Beat!.Value));
        Assert.NotEmpty(result.Uncertainty);

        Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(AudioAnalyzer.Compare(before, after, tempo: Tempo)));
    }

    [Fact]
    public void Identical_files_have_no_residual_and_a_shifted_file_is_flagged()
    {
        var kick = Kick();
        var before = Save("before.wav", kick);

        var same = AudioAnalyzer.Compare(before, Save("same.wav", kick));
        Assert.True(same.Alignment.Aligned);
        Assert.Equal(-120, same.ResidualDbfs);
        Assert.Equal(0, same.ListeningMatch.GainDbForAfter);
        Assert.All(same.BandChanges, b => Assert.Equal(0, b.ChangeDb));

        var shifted = AudioAnalyzer.Compare(before, Save("shifted.wav", Shift(kick, 96)));
        Assert.False(shifted.Alignment.Aligned);
        Assert.Equal((96, 2.0), (shifted.Alignment.Checks[0].LagSamples, shifted.Alignment.Checks[0].LagMs));
        Assert.Null(shifted.ResidualDbfs);
        Assert.Contains(shifted.Uncertainty, u => u.Contains("do not line up"));

        var inverted = AudioAnalyzer.Compare(before, Save("inverted.wav", Scale(kick, -1)));
        Assert.True(inverted.Alignment.Checks[0].PolarityInverted);
    }
}
