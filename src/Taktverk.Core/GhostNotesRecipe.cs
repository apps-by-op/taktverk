namespace Taktverk.Core;

/// <summary>An explicit position for a new note: 1-based bar and 1-based beat (3.5 = the "and" of 3).</summary>
public sealed record Placement(int Bar, double Beat, double Velocity, double? Duration = null);

/// <summary>Request for the ghost_notes recipe. Give explicit Placements, or leave them out and
/// let the seed choose Count free grid positions in the last bar.</summary>
public sealed record RecipeRequest(
    string Name,
    int? Pitch = null,
    IReadOnlyList<Placement>? Placements = null,
    int? Count = null,
    double? Grid = null,
    double? Duration = null,
    double? MinVelocity = null,
    double? MaxVelocity = null);

public sealed record RecipeResult(int Pitch, IReadOnlyList<Note> AddedNotes, bool SeedUsed);

/// <summary>Version 1: add a few soft notes on an already used pitch to a copy of a four-bar 4/4 MIDI clip.</summary>
public static class GhostNotesRecipe
{
    public const string Name = "ghost_notes";
    public const int Version = 1;
    public const double RequiredLength = 16.0;
    private const double Epsilon = 1e-6;

    /// <summary>Everything that stops this recipe from running on the given clip and adapter. Empty means supported.</summary>
    public static List<string> Limitations(TimeSignature setSignature, ClipState source, IReadOnlyCollection<string> capabilities)
    {
        var found = new List<string>();
        if (!capabilities.Contains(Capability.DuplicateClip))
            found.Add("The adapter does not report the duplicate_clip capability, so a separate variation cannot be created.");
        if (!capabilities.Contains(Capability.WriteNotes))
            found.Add("The adapter does not report the write_notes capability.");
        if (!setSignature.IsFourFour)
            found.Add($"The set is in {setSignature}; ghost_notes v1 supports 4/4 only.");
        if (!source.IsMidi)
            found.Add("The source is not a MIDI clip.");
        else if (!source.Signature.IsFourFour)
            found.Add($"The source clip is in {source.Signature}; ghost_notes v1 supports 4/4 only.");
        if (Math.Abs(source.Length - RequiredLength) > Epsilon)
            found.Add($"The source clip is {source.Length:0.###} beats long; ghost_notes v1 needs a four-bar clip (16 beats).");
        else if (Math.Abs(source.LoopStart) > Epsilon || Math.Abs(source.LoopEnd - RequiredLength) > Epsilon || Math.Abs(source.StartMarker) > Epsilon)
            found.Add($"The source clip's loop runs {source.LoopStart:0.###}–{source.LoopEnd:0.###} with start marker {source.StartMarker:0.###}; ghost_notes v1 needs a loop from 0 to 16 so bar positions are unambiguous.");
        return found;
    }

    public static RecipeResult Compute(ClipState source, RecipeRequest request, long seed)
    {
        if (request.Name != Name)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, $"Unknown recipe '{request.Name}'. Supported: {Name} (version {Version}).");
        if (source.Notes.Count == 0)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "The source clip has no notes, so there is no used pitch to build on.");

        var pitch = request.Pitch ?? source.Notes.GroupBy(n => n.Pitch)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        if (source.Notes.All(n => n.Pitch != pitch))
        {
            var used = string.Join(", ", source.Notes.Select(n => n.Pitch).Distinct().Order().Select(p => $"{p} ({Music.PitchName(p)})"));
            throw new TaktverkException(ErrorCodes.InvalidRecipe,
                $"Pitch {pitch} is not used in the source clip. Used pitches: {used}.");
        }

        var duration = request.Duration ?? 0.25;
        if (duration <= 0)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "Duration must be positive.");
        var samePitch = source.Notes.Where(n => n.Pitch == pitch).ToList();

        var added = request.Placements is { Count: > 0 }
            ? Explicit(source, request.Placements, pitch, duration, samePitch)
            : Seeded(source, request, pitch, duration, samePitch, seed);
        return new RecipeResult(pitch, added, request.Placements is not { Count: > 0 });
    }

    private static List<Note> Explicit(ClipState source, IReadOnlyList<Placement> placements, int pitch, double duration, List<Note> samePitch)
    {
        var added = new List<Note>();
        var problems = new List<string>();
        foreach (var p in placements)
        {
            var where = $"bar {p.Bar} beat {p.Beat:0.###}";
            if (p.Bar < 1 || p.Bar > 4 || p.Beat < 1 || p.Beat >= 5) { problems.Add($"{where} is outside the four 4/4 bars."); continue; }
            if (p.Velocity < 1 || p.Velocity > 127) { problems.Add($"{where}: velocity {p.Velocity} is outside 1–127."); continue; }
            var length = p.Duration ?? duration;
            if (length <= 0) { problems.Add($"{where}: duration must be positive."); continue; }
            var note = new Note(pitch, (p.Bar - 1) * 4 + (p.Beat - 1), length, p.Velocity);
            if (note.Start + note.Duration > source.Length + Epsilon) { problems.Add($"{where} would run past the end of the clip."); continue; }
            if (samePitch.Concat(added).Any(n => Overlaps(n, note))) { problems.Add($"{where} collides with an existing note on pitch {pitch}."); continue; }
            added.Add(note);
        }
        if (problems.Count > 0)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "The requested placements cannot be applied.", problems);
        return [.. Fingerprint.Sorted(added)];
    }

    private static List<Note> Seeded(ClipState source, RecipeRequest request, int pitch, double duration, List<Note> samePitch, long seed)
    {
        var count = request.Count ?? 2;
        var grid = request.Grid ?? 0.5;
        var low = request.MinVelocity ?? 40;
        var high = request.MaxVelocity ?? 60;
        if (count < 1 || count > 8) throw new TaktverkException(ErrorCodes.InvalidRecipe, "Count must be between 1 and 8.");
        if (grid < 0.125 || grid > 4) throw new TaktverkException(ErrorCodes.InvalidRecipe, "Grid must be between 0.125 and 4 beats.");
        if (low < 1 || high > 127 || low > high) throw new TaktverkException(ErrorCodes.InvalidRecipe, "Velocity range must lie within 1–127.");

        // "Towards the end": free grid positions in the last bar only.
        var lastBarStart = source.Length - 4;
        var free = new List<double>();
        for (var start = lastBarStart; start + duration <= source.Length + Epsilon; start += grid)
            if (!samePitch.Any(n => Overlaps(n, new Note(pitch, start, duration, 1))))
                free.Add(start);
        if (free.Count < count)
            throw new TaktverkException(ErrorCodes.InvalidRecipe,
                $"Only {free.Count} free position(s) on a {grid:0.###}-beat grid in the last bar for pitch {pitch}; {count} requested.");

        var random = new SeededRandom(seed);
        var chosen = new List<double>();
        for (var i = 0; i < count; i++)
        {
            var index = random.Next(free.Count);
            var start = free[index];
            chosen.Add(start);
            // Drop every position that would overlap the note just chosen, itself included.
            free.RemoveAll(p => Math.Abs(p - start) < duration - Epsilon || p == start);
            if (free.Count == 0 && i < count - 1)
                throw new TaktverkException(ErrorCodes.InvalidRecipe,
                    $"Not enough non-overlapping free positions in the last bar for {count} notes of {duration:0.###} beats on pitch {pitch}.");
        }
        var span = (int)Math.Floor(high - low) + 1;
        return [.. chosen.Order().Select(start => new Note(pitch, start, duration, low + random.Next(span)))];
    }

    private static bool Overlaps(Note a, Note b) =>
        a.Start < b.Start + b.Duration - Epsilon && b.Start < a.Start + a.Duration - Epsilon;
}
