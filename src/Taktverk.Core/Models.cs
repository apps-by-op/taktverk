using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Taktverk.Core;

/// <summary>A MIDI note. Start and Duration are in quarter-note beats from the clip start;
/// Pitch is MIDI 0–127; Velocity is Live's 1–127 scale.</summary>
public sealed record Note(
    int Pitch,
    double Start,
    double Duration,
    double Velocity,
    bool Mute = false,
    double? Probability = null,
    double? VelocityDeviation = null,
    double? ReleaseVelocity = null);

public sealed record TimeSignature(int Numerator, int Denominator)
{
    public bool IsFourFour => Numerator == 4 && Denominator == 4;
    public override string ToString() => $"{Numerator}/{Denominator}";
}

public sealed record ClipSummary(string Id, string Name, bool IsMidi, double Length);

public sealed record SlotState(ClipSummary? Clip);

public sealed record SceneState(string Id, string Name);

public sealed record TrackState(
    string Id,
    string Name,
    string Kind,
    IReadOnlyList<string> Devices,
    IReadOnlyList<SlotState> Slots);

/// <summary>InstanceId identifies one opening of one set. Reopening a file yields a new id.</summary>
public sealed record SetState(
    string InstanceId,
    string Name,
    double Tempo,
    TimeSignature Signature,
    IReadOnlyList<SceneState> Scenes,
    IReadOnlyList<TrackState> Tracks);

public sealed record ClipState(
    string Id,
    string Name,
    bool IsMidi,
    double Length,
    double LoopStart,
    double LoopEnd,
    double StartMarker,
    double EndMarker,
    bool Looping,
    TimeSignature Signature,
    IReadOnlyList<Note> Notes);

/// <summary>A structured, client-visible failure. Code is a stable machine-readable identifier.</summary>
public sealed class TaktverkException(string code, string message, IReadOnlyList<string>? details = null)
    : Exception(message)
{
    public string Code { get; } = code;
    public IReadOnlyList<string> Details { get; } = details ?? [];
}

public static class ErrorCodes
{
    public const string AdapterUnavailable = "adapter_unavailable";
    public const string InvalidArgument = "invalid_argument";
    public const string InvalidReference = "invalid_reference";
    public const string StaleReference = "stale_reference";
    public const string AmbiguousReference = "ambiguous_reference";
    public const string SetChanged = "set_changed";
    public const string Unsupported = "unsupported";
    public const string InvalidRecipe = "invalid_recipe";
    public const string TargetOccupied = "target_occupied";
    public const string PlanNotFound = "plan_not_found";
    public const string RequestIdReused = "request_id_reused";
    public const string OperationNotFound = "operation_not_found";
    public const string Conflict = "conflict";
}

public static class Fingerprint
{
    /// <summary>Hash of everything the recipe must preserve: timing properties and every note attribute.
    /// The clip name and Live's ids are excluded so a native duplicate hashes like its source.</summary>
    public static string Of(ClipState clip)
    {
        var sb = new StringBuilder();
        sb.Append(clip.IsMidi ? "midi" : "audio").Append('|')
          .Append(F(clip.Length)).Append('|').Append(F(clip.LoopStart)).Append('|').Append(F(clip.LoopEnd)).Append('|')
          .Append(F(clip.StartMarker)).Append('|').Append(F(clip.EndMarker)).Append('|')
          .Append(clip.Looping ? '1' : '0').Append('|').Append(clip.Signature).Append('\n');
        foreach (var n in Sorted(clip.Notes))
        {
            sb.Append(n.Pitch).Append(',').Append(F(n.Start)).Append(',').Append(F(n.Duration)).Append(',')
              .Append(F(n.Velocity)).Append(',').Append(n.Mute ? '1' : '0').Append(',')
              .Append(F(n.Probability ?? 1)).Append(',').Append(F(n.VelocityDeviation ?? 0)).Append(',')
              .Append(F(n.ReleaseVelocity ?? 64)).Append('\n');
        }
        return Hash(sb.ToString(), 32);
    }

    /// <summary>What a created clip must still look like to be restored: its content and its name.
    /// Colour, envelopes and launch settings are not read, so edits to those are not detected.</summary>
    public static string Receipt(ClipState clip) => Hash(Of(clip) + "|" + clip.Name, 32);

    public static IEnumerable<Note> Sorted(IEnumerable<Note> notes) =>
        notes.OrderBy(n => n.Start).ThenBy(n => n.Pitch).ThenBy(n => n.Duration).ThenBy(n => n.Velocity);

    public static string Hash(string text, int hexChars) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..hexChars];

    private static string F(double value) => Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
}

public static class Music
{
    private static readonly string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    /// <summary>Scientific pitch name with C4 = MIDI 60. Live's own piano roll labels the same key C3.</summary>
    public static string PitchName(int pitch) => $"{Names[pitch % 12]}{pitch / 12 - 1}";

    /// <summary>1-based bar and beat for a position in quarter-note beats, given the time signature.</summary>
    public static (int Bar, double Beat) BarBeat(double start, TimeSignature signature)
    {
        var beatLength = 4.0 / signature.Denominator;
        var barLength = signature.Numerator * beatLength;
        var bar = (int)Math.Floor(start / barLength + 1e-9);
        var beat = (start - bar * barLength) / beatLength;
        return (bar + 1, Math.Round(beat + 1, 6));
    }
}

/// <summary>Small deterministic generator so seeded recipes give identical notes on every runtime.</summary>
public sealed class SeededRandom(long seed)
{
    private ulong _state = unchecked((ulong)seed);

    public ulong NextUInt64()
    {
        var z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform integer in [0, exclusiveMax).</summary>
    public int Next(int exclusiveMax) => (int)(NextUInt64() % (ulong)exclusiveMax);
}
