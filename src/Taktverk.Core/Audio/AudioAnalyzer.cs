namespace Taktverk.Core.Audio;

/// <summary>Timing of the exported passage. The file is assumed to start on bar 1 beat 1.</summary>
public sealed record Meter(double Tempo, int BeatsPerBar = 4)
{
    public (int Bar, double Beat) At(double seconds)
    {
        var beats = Math.Round(seconds * Tempo / 60, 3);
        var bar = (int)Math.Floor(beats / BeatsPerBar);
        return (bar + 1, Math.Round(beats - bar * BeatsPerBar + 1, 3));
    }
}

/// <summary>Local, offline measurements on exported WAV files. Nothing here touches Live.</summary>
public static class AudioAnalyzer
{
    public static readonly IReadOnlyList<BandDefinition> Bands =
    [
        new("sub", 20, 60), new("bass", 60, 120), new("upper_bass", 120, 250), new("low_mid", 250, 500),
        new("mid", 500, 2000), new("high_mid", 2000, 6000), new("high", 6000, 20000),
    ];

    private static readonly IReadOnlyList<BandDefinition> LowBands = [Bands[0], Bands[1], Bands[2]];

    public const double DefaultOverlapThresholdDbfs = -36;
    private const double HopSeconds = 0.010;
    private const int SmoothHops = 5;
    private const double MaxLagSeconds = 0.2;
    private const double MinLagCorrelation = 0.15;

    private static readonly string[] LevelMethod =
    [
        "Levels are dBFS: 0 dBFS is digital full scale. A full-scale sine reads -3.01 dBFS RMS. -120 means at or below the floor.",
        "RMS and band levels average the power of all channels (a mono and a dual-mono file read the same).",
        "Band levels: zero-phase 8th-order Butterworth band-pass run forwards and backwards (-6 dB at the band edges, 96 dB/octave, no time shift), then RMS. A tone close to a band edge is shared between the two bands. Expect about 0.1 dB accuracy for content inside a band, less in the first and last 100 ms of the file.",
        "Sample peak is the largest sample value. True peak (dBTP) is the largest value after 4x oversampling with a 49-tap windowed sinc.",
        "Integrated loudness follows ITU-R BS.1770-4 (K-weighting, 400 ms blocks, -70 LUFS and -10 LU gates), every channel weighted 1.0. It is checked against sine references, not against the EBU compliance files.",
        "Correlation is the zero-lag correlation of left and right: 1 = mono, 0 = unrelated, -1 = opposite polarity. It is null for mono files and silence.",
        "Each band also has its own correlation, measured on the band-limited left and right channels over the whole passage. It is null for mono files and for bands below about -80 dBFS.",
    ];

    // ── analyze_audio ────────────────────────────────────────────────────────

    public static AnalyzeAudioResponse Analyze(
        string path, double? tempo = null, int? beatsPerBar = null, double? windowSeconds = null,
        double? startSeconds = null, double? durationSeconds = null, int? maxWindows = null)
    {
        var meter = ToMeter(tempo, beatsPerBar);
        var window = WindowLength(windowSeconds, meter);
        var limit = Limit(maxWindows, 64, 512, nameof(maxWindows));
        var audio = WavFile.Read(path, startSeconds, durationSeconds);
        var profile = Profile.Of(audio, window);

        var windows = new List<AudioWindow>();
        for (var w = 0; w < Math.Min(profile.WindowCount, limit); w++)
        {
            var (start, end) = profile.Span(w);
            var at = meter?.At(audio.StartSeconds + start);
            windows.Add(new AudioWindow(
                R3(audio.StartSeconds + start), R3(audio.StartSeconds + end), at?.Bar, at?.Beat,
                R2(Dsp.AmplitudeDb(profile.WindowPeak[w])), R2(Dsp.PowerDb(profile.WindowPower[w])),
                profile.WindowCorrelation[w] is { } c ? R3(c) : null,
                Bands.Select((_, b) => R2(Dsp.PowerDb(profile.WindowBandPower[b][w]))).ToList()));
        }

        var method = LevelMethod.ToList();
        method.Add(meter is null
            ? "Times are seconds from the start of the file."
            : $"Times are seconds from the start of the file. Bar and beat assume the file starts on bar 1 beat 1 at {meter.Tempo:0.###} BPM with {meter.BeatsPerBar} beats per bar.");
        return new AnalyzeAudioResponse(Info(audio), method, Bands, profile.Overall, R3(profile.WindowSeconds), windows,
            profile.WindowCount - windows.Count);
    }

    // ── analyze_low_end ──────────────────────────────────────────────────────

    public static LowEndResponse AnalyzeLowEnd(
        string kickPath, string subPath, string? mixPath = null, double? tempo = null, int? beatsPerBar = null,
        double? thresholdDbfs = null, int? maxIntervals = null)
    {
        var meter = ToMeter(tempo, beatsPerBar);
        var threshold = thresholdDbfs ?? DefaultOverlapThresholdDbfs;
        if (threshold is > 0 or < -100)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "thresholdDbfs must be between -100 and 0.");
        var intervalLimit = Limit(maxIntervals, 16, 200, nameof(maxIntervals));

        var kick = WavFile.Read(kickPath);
        var sub = WavFile.Read(subPath);
        var mix = string.IsNullOrWhiteSpace(mixPath) ? null : WavFile.Read(mixPath);
        var files = new List<AudioData> { kick, sub };
        if (mix is not null) files.Add(mix);
        RequireSameSampleRate(files);

        var commonFrames = files.Min(f => f.Frames);
        var checks = new List<LagCheck>();
        if (mix is not null)
            checks.Add(CheckLag(new AudioData("kick+sub", kick.SampleRate, kick.BitDepth, kick.Encoding, commonFrames, 0, Sum(kick, sub, commonFrames)), mix));
        var alignment = Alignment(files, checks);
        if (mix is null)
            alignment = new AlignmentReport(false, checks,
                [.. alignment.Deviations, "No mix file was given, so the timing of the stems could not be checked."]);

        var rate = kick.SampleRate;
        var frames = commonFrames;
        var hop = Math.Max(1, (int)Math.Round(HopSeconds * rate));
        var hopSeconds = (double)hop / rate;
        var sum = Sum(kick, sub, frames);
        var onsets = Onsets(kick, hop);
        var intervals = onsets.Zip(onsets.Skip(1), (a, b) => b - a).Order().ToList();
        double? medianInterval = intervals.Count > 0 ? intervals[intervals.Count / 2] : null;

        var steps = new List<int>();
        var lastStep = Math.Min(300, medianInterval is { } m ? (int)(m * 1000) - 20 : 300);
        for (var ms = 0; ms <= lastStep; ms += 20) steps.Add(ms);

        var bands = new List<BandOverlap>();
        var afterOnset = new List<AfterOnsetBand>();
        foreach (var band in LowBands)
        {
            var kickPower = HopPower(kick.Samples, rate, band, hop, frames);
            var subPower = HopPower(sub.Samples, rate, band, hop, frames);
            var sumPower = HopPower(sum, rate, band, hop, frames);
            var mixPower = mix is null ? null : HopPower(mix.Samples, rate, band, hop, frames);
            double[] kickSmooth = Smooth(kickPower), subSmooth = Smooth(subPower);
            var mixSmooth = mixPower is null ? null : Smooth(mixPower);

            // An overlap is a stretch where both stems are above the threshold in this band at the same time.
            var found = new List<(int From, int To)>();
            double? peak = null;
            var overlapHops = 0;
            for (var i = 0; i < kickSmooth.Length; i++)
            {
                var level = Math.Min(Dsp.PowerDb(kickSmooth[i]), Dsp.PowerDb(subSmooth[i]));
                if (level < threshold) continue;
                overlapHops++;
                peak = Math.Max(peak ?? level, level);
                if (found.Count > 0 && i - found[^1].To <= 2) found[^1] = (found[^1].From, i + 1);
                else found.Add((i, i + 1));
            }

            var listed = found.Take(intervalLimit).Select(span =>
            {
                double k = Mean(kickPower, span.From, span.To), s = Mean(subPower, span.From, span.To);
                var strongest = span.From;
                for (var i = span.From; i < span.To; i++)
                    if (Math.Min(kickSmooth[i], subSmooth[i]) > Math.Min(kickSmooth[strongest], subSmooth[strongest])) strongest = i;
                var at = meter?.At(strongest * hopSeconds);
                return new OverlapInterval(R3(span.From * hopSeconds), R3(span.To * hopSeconds), R3(strongest * hopSeconds), at?.Bar, at?.Beat,
                    R2(Dsp.PowerDb(k)), R2(Dsp.PowerDb(s)), R2(Interaction(Mean(sumPower, span.From, span.To), k, s)));
            }).ToList();

            double kickAll = kickPower.Average(), subAll = subPower.Average(), sumAll = sumPower.Average();
            double? mixAll = mixPower?.Average();
            bands.Add(new BandOverlap(band.Name, band.LowHz, band.HighHz,
                R2(Dsp.PowerDb(kickAll)), R2(Dsp.PowerDb(subAll)), R2(Dsp.PowerDb(sumAll)), R2(Interaction(sumAll, kickAll, subAll)),
                mixAll is { } ma ? R2(Dsp.PowerDb(ma)) : null,
                mixAll is { } mb ? R2(Dsp.PowerDb(mb) - Dsp.PowerDb(sumAll)) : null,
                R3(overlapHops * hopSeconds), R3((double)overlapHops / Math.Max(1, kickSmooth.Length)), found.Count,
                peak is { } p ? R2(p) : null, listed, found.Count - listed.Count));

            if (onsets.Count > 0)
                afterOnset.Add(new AfterOnsetBand(band.Name,
                    AfterOnsetLevels(kickSmooth, onsets, steps, hopSeconds),
                    AfterOnsetLevels(subSmooth, onsets, steps, hopSeconds),
                    mixSmooth is null ? null : AfterOnsetLevels(mixSmooth, onsets, steps, hopSeconds)));
        }

        var strongest = bands.Where(b => b.PeakOverlapDbfs is not null).OrderByDescending(b => b.PeakOverlapDbfs).FirstOrDefault()?.Band;
        string[] method =
        [
            "Band levels: zero-phase 8th-order Butterworth band-pass run forwards and backwards (-6 dB at the band edges, 96 dB/octave, no time shift), power averaged over channels, dBFS RMS.",
            $"Time resolution: {hopSeconds * 1000:0.#} ms steps, levels smoothed over a centred {SmoothHops * hopSeconds * 1000:0} ms window. The band filters ring, so an interval can begin up to about 50 ms before a sharp onset; peakSeconds marks where the overlap is strongest and carries the bar and beat.",
            "Overlap: both stems are at or above thresholdDbfs in the same band at the same time. peakOverlapDbfs is the highest level that the quieter of the two reaches.",
            "interactionDb is the level of kick+sub summed sample by sample minus the level expected if they were unrelated: about +3 dB means they reinforce each other, negative means they cancel.",
            "mixMinusSumDb compares the exported mix with the plain sum of the two stems in that band. Processing on the mix (sidechain, compression, master effects) and other tracks show up here.",
            "The timing check cross-correlates kick+sub with the mix within ±200 ms. A sustained tone alone gives a less precise value than percussive material.",
            "Kick onsets: the kick stem's level rises at least 6 dB within 30 ms and comes within 20 dB of its loudest 10 ms. afterOnset averages the levels over all onsets.",
            meter is null
                ? "Times are seconds from the start of the files."
                : $"Times are seconds from the start of the files. Bar and beat assume the files start on bar 1 beat 1 at {meter.Tempo:0.###} BPM with {meter.BeatsPerBar} beats per bar.",
        ];
        string[] notes =
        [
            "Overlap is a measurement, not a verdict. Whether it is audible as a problem is for the producer to judge by listening.",
            "The timing check compares the two stems together against the mix. An offset between the two stems themselves is not detected.",
            "Two solo stems can differ from the processed mix. Keep the sidechain trigger active during stem export where the mix relies on it.",
        ];
        return new LowEndResponse(files.Select(Info).ToList(), alignment, method, threshold,
            new KickOnsets(onsets.Count, onsets.Take(8).Select(R3).ToList(), medianInterval is { } mi ? R3(mi) : null),
            bands, strongest, onsets.Count > 0 ? new AfterOnset(steps, afterOnset) : null, notes);
    }

    // ── compare_audio ────────────────────────────────────────────────────────

    public static CompareAudioResponse Compare(
        string beforePath, string afterPath, double? tempo = null, int? beatsPerBar = null,
        double? windowSeconds = null, int? maxWindows = null)
    {
        var meter = ToMeter(tempo, beatsPerBar);
        var window = WindowLength(windowSeconds, meter);
        var limit = Limit(maxWindows, 32, 512, nameof(maxWindows));
        var before = WavFile.Read(beforePath);
        var after = WavFile.Read(afterPath);
        RequireSameSampleRate([before, after]);

        var lag = CheckLag(after, before);
        var alignment = Alignment([before, after], [lag]);
        Profile a = Profile.Of(before, window), b = Profile.Of(after, window);

        var windows = new List<WindowDelta>();
        var common = Math.Min(a.WindowCount, b.WindowCount);
        for (var w = 0; w < Math.Min(common, limit); w++)
        {
            var (start, end) = a.Span(w);
            var at = meter?.At(start);
            windows.Add(new WindowDelta(R3(start), R3(end), at?.Bar, at?.Beat,
                R2(Dsp.PowerDb(b.WindowPower[w]) - Dsp.PowerDb(a.WindowPower[w])),
                Bands.Select((_, i) => R2(Dsp.PowerDb(b.WindowBandPower[i][w]) - Dsp.PowerDb(a.WindowBandPower[i][w]))).ToList()));
        }

        double? residual = null;
        if (lag is { Determined: true, LagSamples: 0 } && before.Channels == after.Channels)
        {
            var frames = Math.Min(before.Frames, after.Frames);
            double total = 0;
            for (var c = 0; c < before.Channels; c++)
                for (var i = 0; i < frames; i++)
                {
                    var d = after.Samples[c][i] - before.Samples[c][i];
                    total += d * d;
                }
            residual = R2(Dsp.PowerDb(total / (frames * before.Channels)));
        }

        var byLoudness = a.Overall.IntegratedLufs is not null && b.Overall.IntegratedLufs is not null;
        var match = byLoudness
            ? new ListeningMatch(R2(a.Overall.IntegratedLufs!.Value - b.Overall.IntegratedLufs!.Value), "integrated loudness (LUFS)")
            : new ListeningMatch(R2(a.Overall.RmsDbfs - b.Overall.RmsDbfs), "RMS level, because the passage is too short or too quiet for a loudness value");

        var method = LevelMethod.ToList();
        method.Add("Change is after minus before, in dB, measured at the original gain of both files.");
        method.Add("residualDbfs is the RMS level of after minus before, sample by sample. -120 means the files are identical. It is only given when the files line up to the sample.");
        var uncertainty = new List<string>
        {
            "The analysis is deterministic: the same two files give the same numbers. Values are rounded to 0.01 dB and 1 ms.",
            "Changes in a band or window where both files are below about -80 dBFS mostly reflect noise, dither or filter leakage.",
            "A change is only attributable to your edit if both files were exported from the same passage through the same export chain.",
        };
        if (!alignment.Aligned)
            uncertainty.Add("The files do not line up (see alignment). Whole-passage levels are still comparable; window values and the residual are not reliable.");

        return new CompareAudioResponse([Info(before), Info(after)], alignment, method, Bands,
            Change(a.Overall.SamplePeakDbfs, b.Overall.SamplePeakDbfs),
            Change(a.Overall.TruePeakDbtp, b.Overall.TruePeakDbtp),
            Change(a.Overall.RmsDbfs, b.Overall.RmsDbfs),
            Change(a.Overall.IntegratedLufs, b.Overall.IntegratedLufs),
            Change(a.Overall.Correlation, b.Overall.Correlation),
            Bands.Select((band, i) => new BandDelta(band.Name, a.Overall.Bands[i].RmsDbfs, b.Overall.Bands[i].RmsDbfs,
                R2(b.Overall.Bands[i].RmsDbfs - a.Overall.Bands[i].RmsDbfs))).ToList(),
            residual, match, R3(a.WindowSeconds), windows, common - windows.Count, uncertainty);
    }

    // ── Shared measurements ──────────────────────────────────────────────────

    private sealed class Profile
    {
        public required AudioOverall Overall { get; init; }
        public required double WindowSeconds { get; init; }
        public required int WindowFrames { get; init; }
        public required int Frames { get; init; }
        public required int SampleRate { get; init; }
        public required double[] WindowPeak { get; init; }
        public required double[] WindowPower { get; init; }
        public required double?[] WindowCorrelation { get; init; }
        public required double[][] WindowBandPower { get; init; }
        public int WindowCount => WindowPower.Length;

        public (double Start, double End) Span(int window) =>
            ((double)window * WindowFrames / SampleRate, Math.Min(Frames, (long)(window + 1) * WindowFrames) / (double)SampleRate);

        public static Profile Of(AudioData audio, double windowSeconds)
        {
            int rate = audio.SampleRate, frames = audio.Frames, channels = audio.Channels;
            var windowFrames = Math.Max(1, (int)Math.Round(windowSeconds * rate));
            var count = (frames + windowFrames - 1) / windowFrames;
            double[] peak = new double[count], power = new double[count];
            double[] ll = new double[count], rr = new double[count], lr = new double[count];
            for (var c = 0; c < channels; c++)
            {
                var x = audio.Samples[c];
                for (var i = 0; i < frames; i++)
                {
                    var w = i / windowFrames;
                    var v = Math.Abs(x[i]);
                    if (v > peak[w]) peak[w] = v;
                    power[w] += (double)x[i] * x[i];
                }
            }
            if (channels >= 2)
            {
                float[] left = audio.Samples[0], right = audio.Samples[1];
                for (var i = 0; i < frames; i++)
                {
                    var w = i / windowFrames;
                    ll[w] += (double)left[i] * left[i];
                    rr[w] += (double)right[i] * right[i];
                    lr[w] += (double)left[i] * right[i];
                }
            }
            int Length(int w) => Math.Min(windowFrames, frames - w * windowFrames);
            var totalPower = power.Sum() / ((double)frames * channels);
            for (var w = 0; w < count; w++) power[w] /= (double)Length(w) * channels;

            var bandPower = new double[Bands.Count][];
            var bandTotals = new double[Bands.Count];
            static double? Correlation(double l, double r, double cross) => l > 1e-12 && r > 1e-12 ? cross / Math.Sqrt(l * r) : null;
            var bandCorrelation = new double?[Bands.Count];
            for (var b = 0; b < Bands.Count; b++)
            {
                // Filter each channel once; the same band-limited signals give the level and the correlation.
                var filtered = audio.Samples.Select(x => Dsp.BandPass(x, Bands[b].LowHz, Math.Min(Bands[b].HighHz, 0.45 * rate), rate)).ToArray();
                bandPower[b] = new double[count];
                foreach (var x in filtered)
                    for (var i = 0; i < frames; i++) bandPower[b][i / windowFrames] += x[i] * x[i];
                for (var w = 0; w < count; w++)
                {
                    bandTotals[b] += bandPower[b][w];
                    bandPower[b][w] /= (double)Length(w) * channels;
                }
                bandTotals[b] /= (double)frames * channels;
                if (channels >= 2)
                {
                    double left2 = 0, right2 = 0, cross = 0;
                    for (var i = 0; i < frames; i++)
                    {
                        left2 += filtered[0][i] * filtered[0][i];
                        right2 += filtered[1][i] * filtered[1][i];
                        cross += filtered[0][i] * filtered[1][i];
                    }
                    // Below about -80 dBFS a band holds too little to say anything about its stereo image.
                    bandCorrelation[b] = (left2 + right2) / (2.0 * frames) > 1e-8 ? Correlation(left2 / frames, right2 / frames, cross / frames) : null;
                }
            }

            var correlation = new double?[count];
            if (channels >= 2)
                for (var w = 0; w < count; w++) correlation[w] = Correlation(ll[w], rr[w], lr[w]);
            var overallCorrelation = channels >= 2 ? Correlation(ll.Sum(), rr.Sum(), lr.Sum()) : null;
            var lufs = Dsp.IntegratedLufs(audio.Samples, rate);

            return new Profile
            {
                Overall = new AudioOverall(
                    R2(Dsp.AmplitudeDb(peak.Max())), R2(Dsp.AmplitudeDb(Dsp.TruePeak(audio.Samples))), R2(Dsp.PowerDb(totalPower)),
                    lufs is { } l ? R2(l) : null, overallCorrelation is { } oc ? R3(oc) : null,
                    Bands.Select((band, b) => new BandLevel(band.Name, R2(Dsp.PowerDb(bandTotals[b])), bandCorrelation[b] is { } bc ? R3(bc) : null)).ToList()),
                WindowSeconds = (double)windowFrames / rate,
                WindowFrames = windowFrames,
                Frames = frames,
                SampleRate = rate,
                WindowPeak = peak,
                WindowPower = power,
                WindowCorrelation = correlation,
                WindowBandPower = bandPower,
            };
        }
    }

    /// <summary>Mean power per hop of the band-limited signal, averaged over channels. The last hop may be shorter.</summary>
    private static double[] HopPower(float[][] channels, int sampleRate, BandDefinition? band, int hop, int frames)
    {
        var result = new double[(frames + hop - 1) / hop];
        foreach (var channel in channels)
        {
            var x = band is null
                ? Array.ConvertAll(channel, v => (double)v)
                : Dsp.BandPass(channel, band.LowHz, Math.Min(band.HighHz, 0.45 * sampleRate), sampleRate);
            for (var i = 0; i < frames; i++) result[i / hop] += x[i] * x[i];
        }
        for (var h = 0; h < result.Length; h++)
            result[h] /= (double)Math.Min(hop, frames - h * hop) * channels.Length;
        return result;
    }

    private static double[] Smooth(double[] power)
    {
        var result = new double[power.Length];
        var half = SmoothHops / 2;
        for (var i = 0; i < power.Length; i++)
        {
            int from = Math.Max(0, i - half), to = Math.Min(power.Length, i + half + 1);
            result[i] = Mean(power, from, to);
        }
        return result;
    }

    private static double Mean(double[] values, int from, int to)
    {
        double sum = 0;
        for (var i = from; i < to; i++) sum += values[i];
        return to > from ? sum / (to - from) : 0;
    }

    private static double Interaction(double sumPower, double kickPower, double subPower) =>
        kickPower + subPower <= 1e-12 ? 0 : Dsp.PowerDb(sumPower) - Dsp.PowerDb(kickPower + subPower);

    /// <summary>Kick onsets in seconds, from the full-band level of the kick stem.</summary>
    private static List<double> Onsets(AudioData kick, int hop)
    {
        var power = HopPower(kick.Samples, kick.SampleRate, null, hop, kick.Frames);
        var loudest = power.Max();
        var onsets = new List<double>();
        if (loudest <= 1e-10) return onsets;
        var minimum = loudest * 0.01;
        var minGap = Math.Max(1, (int)Math.Round(0.08 * kick.SampleRate / hop));
        var mono = Dsp.Mono(kick.Samples);
        var last = -minGap;
        for (var i = 0; i < power.Length; i++)
        {
            if (power[i] < minimum || i - last < minGap) continue;
            var earlier = i >= 2 ? Math.Max(power[i - 2], i >= 3 ? power[i - 3] : 0) : 0;
            if (power[i] < 4 * earlier) continue;
            // Refine inside the two hops around the rise: first sample above 10 % of the local peak.
            int from = Math.Max(0, (i - 1) * hop), to = Math.Min(mono.Length, (i + 1) * hop);
            double local = 0;
            for (var n = from; n < to; n++) local = Math.Max(local, Math.Abs(mono[n]));
            var at = from;
            while (at < to && Math.Abs(mono[at]) < 0.1 * local) at++;
            onsets.Add((double)at / kick.SampleRate);
            last = i;
        }
        return onsets;
    }

    private static List<double> AfterOnsetLevels(double[] smooth, List<double> onsets, List<int> steps, double hopSeconds) =>
        steps.Select(ms =>
        {
            double sum = 0;
            var count = 0;
            foreach (var onset in onsets)
            {
                var index = (int)Math.Round((onset + ms / 1000.0) / hopSeconds);
                if (index >= smooth.Length) continue;
                sum += smooth[index];
                count++;
            }
            return R2(Dsp.PowerDb(count == 0 ? 0 : sum / count));
        }).ToList();

    private static float[][] Sum(AudioData a, AudioData b, int frames)
    {
        var channels = Math.Max(a.Channels, b.Channels);
        var result = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            float[] x = a.Samples[Math.Min(c, a.Channels - 1)], y = b.Samples[Math.Min(c, b.Channels - 1)];
            result[c] = new float[frames];
            for (var i = 0; i < frames; i++) result[c][i] = x[i] + y[i];
        }
        return result;
    }

    private static LagCheck CheckLag(AudioData file, AudioData against)
    {
        var limit = (int)Math.Min(Math.Min(file.Frames, against.Frames), 30L * file.SampleRate);
        double[] reference = Dsp.Mono(against.Samples)[..limit], candidate = Dsp.Mono(file.Samples)[..limit];
        var maxLag = Math.Min((int)(MaxLagSeconds * file.SampleRate), limit - 1);
        var (lag, correlation, inverted) = Dsp.Lag(reference, candidate, maxLag);
        var determined = correlation >= MinLagCorrelation;
        return new LagCheck(file.FileName, against.FileName, determined, determined ? lag : 0,
            determined ? R3(lag * 1000.0 / file.SampleRate) : 0, R2(correlation), determined && inverted);
    }

    private static AlignmentReport Alignment(IReadOnlyList<AudioData> files, IReadOnlyList<LagCheck> checks)
    {
        var deviations = new List<string>();
        var reference = files[0];
        foreach (var file in files.Skip(1))
        {
            if (file.Frames != reference.Frames)
                deviations.Add($"'{file.FileName}' is {Math.Abs(file.Frames - reference.Frames)} samples ({Math.Abs(file.Frames - reference.Frames) * 1000.0 / file.SampleRate:0.###} ms) {(file.Frames > reference.Frames ? "longer" : "shorter")} than '{reference.FileName}'. Only the common length is compared.");
            if (file.Channels != reference.Channels)
                deviations.Add($"'{file.FileName}' has {file.Channels} channel(s) and '{reference.FileName}' has {reference.Channels}.");
        }
        foreach (var check in checks)
        {
            if (!check.Determined)
                deviations.Add($"The timing of '{check.File}' against '{check.Against}' could not be determined (correlation {check.Correlation:0.##}).");
            else if (check.LagSamples != 0)
                deviations.Add($"'{check.File}' is {Math.Abs(check.LagSamples)} samples ({Math.Abs(check.LagMs):0.###} ms) {(check.LagSamples > 0 ? "late" : "early")} against '{check.Against}'. The files were compared as exported, without correcting the offset.");
            if (check.PolarityInverted)
                deviations.Add($"'{check.File}' appears polarity-inverted against '{check.Against}'.");
        }
        return new AlignmentReport(deviations.Count == 0, checks, deviations);
    }

    private static void RequireSameSampleRate(IReadOnlyList<AudioData> files)
    {
        if (files.Any(f => f.SampleRate != files[0].SampleRate))
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                "The files have different sample rates. Export them with the same settings.",
                files.Select(f => $"{f.FileName}: {f.SampleRate} Hz").ToList());
    }

    private static AudioFileInfo Info(AudioData audio) => new(
        audio.FileName, audio.SampleRate, audio.Channels, audio.BitDepth, audio.Encoding,
        R3((double)audio.FileFrames / audio.SampleRate), R3(audio.StartSeconds), R3(audio.DurationSeconds));

    private static Meter? ToMeter(double? tempo, int? beatsPerBar)
    {
        if (tempo is null) return null;
        if (tempo is < 20 or > 999 || beatsPerBar is < 1 or > 32)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "tempo must be 20–999 BPM and beatsPerBar 1–32.");
        return new Meter(tempo.Value, beatsPerBar ?? 4);
    }

    private static double WindowLength(double? windowSeconds, Meter? meter)
    {
        if (windowSeconds is < 0.01 or > 60)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "windowSeconds must be between 0.01 and 60.");
        return windowSeconds ?? (meter is null ? 0.5 : 60 / meter.Tempo);
    }

    private static int Limit(int? value, int fallback, int max, string name)
    {
        if (value is < 1 || value > max)
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"{name} must be between 1 and {max}.");
        return value ?? fallback;
    }

    private static Delta Change(double before, double after) => new(before, after, R2(after - before));

    private static OptionalDelta Change(double? before, double? after) =>
        new(before, after, before is { } x && after is { } y ? R3(y - x) : null);

    private static double R2(double value) => Math.Round(value, 2);
    private static double R3(double value) => Math.Round(value, 3);
}
