namespace Taktverk.Core;

/// <summary>Request for the transition recipe. Style is thin_out or build_up; Bars is 4, 8 or 16.
/// Pitch chooses the pitch build_up repeats; by default the most used one.</summary>
public sealed record TransitionRequest(string Style, int Bars = 16, int? Pitch = null);

public sealed record TransitionResult(IReadOnlyList<Note> Notes, IReadOnlyList<Note> Removed, IReadOnlyList<Note> Added, int? Pitch);

/// <summary>Version 1: turn a stretch of Arrangement notes on one track into a transition. The stretch is
/// split into four equal phases. thin_out removes the weakest notes, more in each phase; build_up adds
/// repeats on one pitch, denser and louder towards the end. Nothing is random.</summary>
public static class TransitionRecipe
{
    public const string Name = "transition";
    public const int Version = 1;
    public const string ThinOut = "thin_out";
    public const string BuildUp = "build_up";
    private const double Epsilon = 1e-6;

    /// <summary>Positions in the Arrangement clip's own time are unrolled to the timeline, following the
    /// start marker and loop. Returned notes start inside [from, to), relative to from, and are cut at the
    /// end of the clip and of the range.</summary>
    public static List<Note> NotesInRange(ArrangementClipDetail clip, double from, double to)
    {
        var result = new List<Note>();
        var lo = Math.Max(from, clip.Start);
        var hi = Math.Min(to, clip.End);
        if (hi <= lo) return result;
        var loop = clip.LoopEnd - clip.LoopStart;
        var looped = clip.Looping && loop > Epsilon && clip.StartMarker < clip.LoopEnd - Epsilon;

        // Each pass plays clip time [clipFrom, clipTo) starting at timeline position at.
        var at = clip.Start;
        var clipFrom = clip.StartMarker;
        var clipTo = looped ? clip.LoopEnd : clip.StartMarker + (clip.End - clip.Start);
        while (at < hi - Epsilon)
        {
            var passEnd = Math.Min(at + (clipTo - clipFrom), clip.End);
            if (passEnd > lo + Epsilon)
            {
                foreach (var n in clip.Notes)
                {
                    if (n.Start < clipFrom - Epsilon || n.Start >= clipTo - Epsilon) continue;
                    var position = at + (n.Start - clipFrom);
                    if (position < lo - Epsilon || position >= hi - Epsilon) continue;
                    var duration = Math.Min(n.Duration, Math.Min(passEnd, hi) - position);
                    if (duration <= Epsilon) continue;
                    result.Add(n with { Start = Math.Round(position - from, 6), Duration = Math.Round(duration, 6) });
                }
            }
            if (!looped) break;
            at = passEnd;
            (clipFrom, clipTo) = (clip.LoopStart, clip.LoopEnd);
        }
        return result;
    }

    public static TransitionResult Compute(IReadOnlyList<Note> stretch, TransitionRequest request)
    {
        if (request.Bars is not (4 or 8 or 16))
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "bars must be 4, 8 or 16.");
        if (stretch.All(n => n.Mute))
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "The stretch has no sounding MIDI notes on this track, so there is nothing to build a transition from.");
        return request.Style switch
        {
            ThinOut => Thin(stretch, request),
            BuildUp => Build(stretch, request),
            _ => throw new TaktverkException(ErrorCodes.InvalidRecipe, $"Unknown style '{request.Style}'. Supported: {ThinOut}, {BuildUp}."),
        };
    }

    /// <summary>Phase 1 keeps everything; phases 2 to 4 lose a quarter, half and three quarters of the notes
    /// in each bar. Notes on weak positions go first, then the softest.</summary>
    private static TransitionResult Thin(IReadOnlyList<Note> stretch, TransitionRequest request)
    {
        if (request.Pitch is not null)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "pitch applies to build_up only.");
        var removed = new List<Note>();
        for (var bar = 0; bar < request.Bars; bar++)
        {
            var share = (bar * 4 / request.Bars) * 0.25;
            var inBar = stretch.Where(n => !n.Mute && BarOf(n) == bar).ToList();
            var count = (int)Math.Floor(share * inBar.Count + 0.5);
            removed.AddRange(inBar
                .OrderBy(n => Weight(n.Start - bar * 4)).ThenBy(n => n.Velocity).ThenByDescending(n => n.Start).ThenByDescending(n => n.Pitch)
                .Take(count));
        }
        if (removed.Count == 0)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "There are too few notes per bar for thin_out to remove any.");
        var gone = removed.ToHashSet(ReferenceEqualityComparer.Instance);
        return new TransitionResult([.. Fingerprint.Sorted(stretch.Where(n => !gone.Contains(n)))], [.. Fingerprint.Sorted(removed)], [], null);
    }

    /// <summary>Keeps every note and adds repeats on one pitch in the second half: eighths on beat 4, then on
    /// beats 3 and 4, then through the whole bar, and sixteenths in the last bar. Velocity rises from 40 % of
    /// that pitch's loudest note up to its level.</summary>
    private static TransitionResult Build(IReadOnlyList<Note> stretch, TransitionRequest request)
    {
        var sounding = stretch.Where(n => !n.Mute).ToList();
        var pitch = request.Pitch ?? sounding.GroupBy(n => n.Pitch).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var same = sounding.Where(n => n.Pitch == pitch).ToList();
        if (same.Count == 0)
        {
            var used = string.Join(", ", sounding.Select(n => n.Pitch).Distinct().Order().Select(p => $"{p} ({Music.PitchName(p)})"));
            throw new TaktverkException(ErrorCodes.InvalidRecipe, $"Pitch {pitch} is not used in the stretch. Used pitches: {used}.");
        }
        var top = same.Max(n => n.Velocity);
        var bottom = Math.Max(1, Math.Round(top * 0.4));
        var duration = Math.Min(0.25, same.Min(n => n.Duration));
        double length = request.Bars * 4, half = length / 2;

        var added = new List<Note>();
        for (var bar = request.Bars / 2; bar < request.Bars; bar++)
        {
            var last = bar == request.Bars - 1;
            var phase = bar * 4 / request.Bars;
            var (firstBeat, grid) = last ? (0.0, 0.25) : phase == 3 && bar == request.Bars - 2 ? (0.0, 0.5) : phase == 3 ? (2.0, 0.5) : (3.0, 0.5);
            for (var beat = firstBeat; beat < 4 - Epsilon; beat += grid)
            {
                var start = bar * 4 + beat;
                var velocity = Math.Round(bottom + (top - bottom) * (start - half) / (length - half));
                var note = new Note(pitch, start, duration, Math.Clamp(velocity, 1, 127));
                if (same.Concat(added).Any(n => n.Start < note.Start + note.Duration - Epsilon && note.Start < n.Start + n.Duration - Epsilon)) continue;
                added.Add(note);
            }
        }
        if (added.Count == 0)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, $"Pitch {pitch} already fills every position build_up would use.");
        return new TransitionResult([.. Fingerprint.Sorted(stretch.Concat(added))], [], added, pitch);
    }

    private static int BarOf(Note note) => (int)Math.Floor(note.Start / 4 + 1e-9);

    /// <summary>Metric weight of a position in a 4/4 bar: the downbeat, other beats, eighths, sixteenths, anything else.</summary>
    private static int Weight(double beatInBar)
    {
        static bool On(double value, double grid) => Math.Abs(value / grid - Math.Round(value / grid)) < 1e-4;
        return Math.Abs(beatInBar) < 1e-4 ? 4 : On(beatInBar, 1) ? 3 : On(beatInBar, 0.5) ? 2 : On(beatInBar, 0.25) ? 1 : 0;
    }
}
