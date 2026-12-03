namespace Taktverk.Core.Audio;

// Response shapes of the audio tools. Levels are dB relative to full scale; -120 means at or below the floor.

public sealed record BandDefinition(string Name, double LowHz, double HighHz);

public sealed record AudioFileInfo(
    string File, int SampleRate, int Channels, int BitDepth, string Encoding,
    double FileSeconds, double StartSeconds, double DurationSeconds);

/// <summary>Correlation is that band's own left/right correlation; null for mono files and near-silent bands.</summary>
public sealed record BandLevel(string Band, double RmsDbfs, double? Correlation = null);

public sealed record AudioOverall(
    double SamplePeakDbfs, double TruePeakDbtp, double RmsDbfs, double? IntegratedLufs, double? Correlation,
    IReadOnlyList<BandLevel> Bands);

public sealed record AudioWindow(
    double StartSeconds, double EndSeconds, int? Bar, double? Beat,
    double SamplePeakDbfs, double RmsDbfs, double? Correlation, IReadOnlyList<double> BandsDbfs);

public sealed record AnalyzeAudioResponse(
    AudioFileInfo File,
    IReadOnlyList<string> Method,
    IReadOnlyList<BandDefinition> Bands,
    AudioOverall Overall,
    double WindowSeconds,
    IReadOnlyList<AudioWindow> Windows,
    int WindowsOmitted);

public sealed record LagCheck(
    string File, string Against, bool Determined, int LagSamples, double LagMs, double Correlation, bool PolarityInverted);

/// <summary>Length and timing check made before any comparison. Deviations are listed, never corrected.</summary>
public sealed record AlignmentReport(bool Aligned, IReadOnlyList<LagCheck> Checks, IReadOnlyList<string> Deviations);

/// <summary>Bar and beat are given for peakSeconds, the moment the overlap is strongest.</summary>
public sealed record OverlapInterval(
    double StartSeconds, double EndSeconds, double PeakSeconds, int? Bar, double? Beat, double KickDbfs, double SubDbfs, double InteractionDb);

public sealed record BandOverlap(
    string Band, double LowHz, double HighHz,
    double KickRmsDbfs, double SubRmsDbfs, double SumRmsDbfs, double InteractionDb,
    double? MixRmsDbfs, double? MixMinusSumDb,
    double OverlapSeconds, double OverlapShare, int IntervalCount, double? PeakOverlapDbfs,
    IReadOnlyList<OverlapInterval> Intervals, int IntervalsOmitted);

public sealed record KickOnsets(int Count, IReadOnlyList<double> FirstSeconds, double? MedianIntervalSeconds);

public sealed record AfterOnsetBand(
    string Band, IReadOnlyList<double> KickDbfs, IReadOnlyList<double> SubDbfs, IReadOnlyList<double>? MixDbfs);

public sealed record AfterOnset(IReadOnlyList<int> MsAfterOnset, IReadOnlyList<AfterOnsetBand> Bands);

public sealed record LowEndResponse(
    IReadOnlyList<AudioFileInfo> Files,
    AlignmentReport Alignment,
    IReadOnlyList<string> Method,
    double ThresholdDbfs,
    KickOnsets Onsets,
    IReadOnlyList<BandOverlap> Bands,
    string? StrongestOverlapBand,
    AfterOnset? AfterOnset,
    IReadOnlyList<string> Notes);

public sealed record Delta(double Before, double After, double Change);
public sealed record OptionalDelta(double? Before, double? After, double? Change);
public sealed record BandDelta(string Band, double BeforeDbfs, double AfterDbfs, double ChangeDb);

public sealed record WindowDelta(
    double StartSeconds, double EndSeconds, int? Bar, double? Beat, double RmsChangeDb, IReadOnlyList<double> BandChangesDb);

/// <summary>Gain to apply to the "after" file when listening, so both play equally loud. Measurements use the original gain.</summary>
public sealed record ListeningMatch(double GainDbForAfter, string Basis);

public sealed record CompareAudioResponse(
    IReadOnlyList<AudioFileInfo> Files,
    AlignmentReport Alignment,
    IReadOnlyList<string> Method,
    IReadOnlyList<BandDefinition> Bands,
    Delta SamplePeakDbfs,
    Delta TruePeakDbtp,
    Delta RmsDbfs,
    OptionalDelta IntegratedLufs,
    OptionalDelta Correlation,
    IReadOnlyList<BandDelta> BandChanges,
    double? ResidualDbfs,
    ListeningMatch ListeningMatch,
    double WindowSeconds,
    IReadOnlyList<WindowDelta> Windows,
    int WindowsOmitted,
    IReadOnlyList<string> Uncertainty);
