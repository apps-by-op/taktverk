using System.ComponentModel;
using ModelContextProtocol.Server;
using Taktverk.Core.Audio;

namespace Taktverk.Server;

/// <summary>Offline measurements on exported WAV files. These tools never contact Live and never write files.</summary>
[McpServerToolType]
public sealed class AudioTools
{
    [McpServerTool(Name = "analyze_audio", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Measure one local WAV file: sample peak, true peak, RMS, integrated loudness, stereo correlation and level per frequency band, for the whole passage and per time window. Units and method are stated in the result. Reads the file only; Live is not involved.")]
    public Task<ToolResult<AnalyzeAudioResponse>> AnalyzeAudio(
        [Description("Absolute path to a local WAV file (PCM or float).")] string path,
        [Description("Tempo in BPM. When given, windows default to one beat and carry bar and beat, assuming the file starts on bar 1 beat 1.")] double? tempo = null,
        [Description("Beats per bar. Default 4.")] int? beatsPerBar = null,
        [Description("Window length in seconds, 0.01–60. Default one beat with tempo, otherwise 0.5.")] double? windowSeconds = null,
        [Description("Start of the passage in seconds. Default 0.")] double? startSeconds = null,
        [Description("Length of the passage in seconds. Default to the end; at most 300.")] double? durationSeconds = null,
        [Description("Maximum windows returned, 1–512. Default 64. Use startSeconds to read further.")] int? maxWindows = null) =>
        TaktverkTools.Run(() => Task.Run(() => AudioAnalyzer.Analyze(path, tempo, beatsPerBar, windowSeconds, startSeconds, durationSeconds, maxWindows)));

    [McpServerTool(Name = "analyze_low_end", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Where do kick and sub overlap? Takes WAV exports of the same passage (kick stem, sub stem, optionally the mix), first checks length and timing, then reports per low band the time intervals where both stems have energy, whether they reinforce or cancel, how the mix differs from their sum, and how the low end develops after each kick onset. An overlap is a measurement; the producer judges whether it is a problem.")]
    public Task<ToolResult<LowEndResponse>> AnalyzeLowEnd(
        [Description("Absolute path to the kick stem (WAV).")] string kickPath,
        [Description("Absolute path to the sub or bass stem (WAV), same passage and export settings.")] string subPath,
        [Description("Absolute path to the mix or bus export of the same passage. Optional, but needed for the timing check.")] string? mixPath = null,
        [Description("Tempo in BPM, to get bar and beat for each interval.")] double? tempo = null,
        [Description("Beats per bar. Default 4.")] int? beatsPerBar = null,
        [Description("Band level in dBFS that both stems must reach to count as overlapping. Default -36.")] double? thresholdDbfs = null,
        [Description("Maximum intervals listed per band, 1–200. Default 16.")] int? maxIntervals = null) =>
        TaktverkTools.Run(() => Task.Run(() => AudioAnalyzer.AnalyzeLowEnd(kickPath, subPath, mixPath, tempo, beatsPerBar, thresholdDbfs, maxIntervals)));

    [McpServerTool(Name = "compare_audio", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("A/B two WAV exports of the same passage, before and after a change: checks length and timing first, then reports the change in peak, RMS, loudness, correlation and each frequency band, overall and per window, the residual between the files, and the gain that level-matches them for listening. Measurements use the original gain.")]
    public Task<ToolResult<CompareAudioResponse>> CompareAudio(
        [Description("Absolute path to the export made before the change (WAV).")] string beforePath,
        [Description("Absolute path to the export made after the change (WAV), same passage and export chain.")] string afterPath,
        [Description("Tempo in BPM. When given, windows default to one beat and carry bar and beat.")] double? tempo = null,
        [Description("Beats per bar. Default 4.")] int? beatsPerBar = null,
        [Description("Window length in seconds, 0.01–60. Default one beat with tempo, otherwise 0.5.")] double? windowSeconds = null,
        [Description("Maximum windows returned, 1–512. Default 32.")] int? maxWindows = null) =>
        TaktverkTools.Run(() => Task.Run(() => AudioAnalyzer.Compare(beforePath, afterPath, tempo, beatsPerBar, windowSeconds, maxWindows)));
}
