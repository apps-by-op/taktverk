using System.Text.Json;

namespace Taktverk.Core;

public sealed partial class TaktverkEngine
{
    private const string StepCreate = "create_clip";
    private const int DiffNotesShown = 96;

    private IArrangementAdapter ArrangementAdapter => adapter as IArrangementAdapter
        ?? throw new TaktverkException(ErrorCodes.Unsupported, "This adapter cannot read Arrangement notes or create clips.");

    private static string FirstStep(PlanRecord plan) => plan.Kind == PlanKind.Transition ? StepCreate : StepDuplicate;
    private static string BaseFingerprint(PlanRecord plan) => plan.BaseFingerprint ?? plan.SourceFingerprint;

    /// <summary>A stretch of one track's Arrangement as if it were a clip of its own, which is also the shape
    /// the new Session clip will have.</summary>
    private static ClipState StretchClip(double length, IReadOnlyList<Note> notes) =>
        new("", "", true, length, 0, length, 0, length, true, new TimeSignature(4, 4), notes);

    private sealed record Stretch(IReadOnlyList<Note> Notes, IReadOnlyList<string> Clips, int AudioClips);

    /// <summary>The sounding MIDI notes of one track between two timeline positions, relative to the start.</summary>
    private async Task<Stretch> ReadStretchAsync(string setRef, string trackRef, double start, double length, CancellationToken ct)
    {
        var map = await MapAdapter.ReadMapAsync(ct);
        if (Refs.SetOf(map.InstanceId) != setRef)
            throw new TaktverkException(ErrorCodes.SetChanged, "The open set is not the one this reference was issued for. Call inspect_set again.");
        var index = map.Tracks.ToList().FindIndex(t => Refs.Track(t.Id) == trackRef);
        if (index < 0)
            throw new TaktverkException(ErrorCodes.StaleReference, $"No track matches {trackRef}. Call map_set again.");
        var inRange = map.Tracks[index].ArrangementClips
            .Where(c => !c.Muted && c.Start < start + length - 1e-6 && c.End > start + 1e-6).OrderBy(c => c.Start).ToList();
        var notes = new List<Note>();
        foreach (var clip in inRange.Where(c => c.IsMidi))
        {
            var detail = await ArrangementAdapter.ReadArrangementClipAsync(index, clip.Id, ct);
            if (!detail.Signature.IsFourFour)
                throw new TaktverkException(ErrorCodes.Unsupported, $"The Arrangement clip '{detail.Name}' is in {detail.Signature}; transition v1 supports 4/4 only.");
            notes.AddRange(TransitionRecipe.NotesInRange(detail, start, start + length));
        }
        return new Stretch([.. Fingerprint.Sorted(notes)], [.. inRange.Where(c => c.IsMidi).Select(c => c.Name)], inRange.Count(c => !c.IsMidi));
    }

    /// <summary>Plans a transition from a stretch of the Arrangement as a new Session clip on the same track.
    /// Makes no writes to Live.</summary>
    public async Task<TransitionPreviewResponse> PreviewTransitionAsync(string setRef, string trackRef, string targetSlotRef, int endBar, TransitionRequest recipe, CancellationToken ct = default)
    {
        var info = await adapter.DescribeAsync(ct);
        var set = await adapter.ReadSetAsync(ct);
        Refs.RequireSet(set, setRef);
        var (trackIndex, track) = Refs.ResolveTrack(set, trackRef);
        var target = Refs.ResolveSlot(set, targetSlotRef);

        var limitations = new List<string>();
        foreach (var capability in new[] { Capability.ReadArrangement, Capability.CreateClip, Capability.WriteNotes })
            if (!info.Capabilities.Contains(capability))
                limitations.Add($"The adapter does not report the {capability} capability.");
        if (!set.Signature.IsFourFour) limitations.Add($"The set is in {set.Signature}; transition v1 supports 4/4 only.");
        if (track.Kind != "midi") limitations.Add($"'{track.Name}' is a {track.Kind} track; a transition is built from MIDI notes.");
        if (target.TrackIndex != trackIndex)
            limitations.Add("The target slot is on another track; the transition must stay on the source track to keep its instrument and routing.");
        if (limitations.Count > 0)
            throw new TaktverkException(ErrorCodes.Unsupported, "This transition is not supported here. Nothing was written.", limitations);
        if (recipe.Bars is not (4 or 8 or 16))
            throw new TaktverkException(ErrorCodes.InvalidRecipe, "bars must be 4, 8 or 16.");
        if (endBar - recipe.Bars < 1)
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                $"endBar is the bar where the next section starts; a {recipe.Bars}-bar transition needs endBar {recipe.Bars + 1} or later.");
        if (target.Clip is not null)
            throw new TaktverkException(ErrorCodes.TargetOccupied,
                $"The target slot (scene {target.SlotIndex + 1} on '{target.Track.Name}') already holds '{target.Clip.Name}'. Choose an empty slot.");

        double length = recipe.Bars * 4, start = (endBar - recipe.Bars - 1) * 4;
        var stretch = await ReadStretchAsync(setRef, trackRef, start, length, ct);
        var result = TransitionRecipe.Compute(stretch.Notes, recipe);

        var sourceFingerprint = Fingerprint.Of(StretchClip(length, stretch.Notes));
        var expectedFingerprint = Fingerprint.Of(StretchClip(length, result.Notes));
        var firstBar = endBar - recipe.Bars;
        var clipName = $"Transition {recipe.Style} bars {firstBar}-{endBar - 1}";
        var planHash = Fingerprint.Hash(JsonSerializer.Serialize(new
        {
            setRef, trackRef, start, length, sourceFingerprint, targetSlotRef,
            TransitionRecipe.Name, TransitionRecipe.Version, recipe.Style, result.Pitch, expectedFingerprint, clipName,
        }), 32);
        var plan = new PlanRecord("plan:" + planHash[..16], planHash, setRef, "", sourceFingerprint, stretch.Notes.Count,
            targetSlotRef, TransitionRecipe.Name, TransitionRecipe.Version, 0, result.Pitch ?? -1, result.Notes, expectedFingerprint,
            PlanKind.Transition, Fingerprint.Of(StretchClip(length, [])), trackRef, start, length, clipName, recipe.Style);
        journal.SavePlan(plan);

        var four = new TimeSignature(4, 4);
        int[] PerBar(IReadOnlyList<Note> notes) => [.. Enumerable.Range(0, recipe.Bars).Select(b => notes.Count(n => (int)Math.Floor(n.Start / 4 + 1e-9) == b))];
        var shownRemoved = result.Removed.Take(DiffNotesShown).Select(n => ViewNote(n, four)).ToList();
        var shownAdded = result.Added.Take(DiffNotesShown - shownRemoved.Count).Select(n => ViewNote(n, four)).ToList();
        TimelinePoint At(double beats) => new(beats, (int)(beats / 4) + 1, 1, Math.Round(beats * 60 / set.Tempo, 3));
        var summary = recipe.Style == TransitionRecipe.ThinOut
            ? $"Keeps {result.Notes.Count} of {stretch.Notes.Count} notes. The first quarter is unchanged; after that each bar loses a quarter, then half, then three quarters of its notes, weakest positions and softest notes first."
            : $"Keeps all {stretch.Notes.Count} notes and adds {result.Added.Count} on pitch {result.Pitch} ({Music.PitchName(result.Pitch!.Value)}) in the second half, from eighths on beat 4 to sixteenths in the last bar, with rising velocity.";
        var notes = new List<string>
        {
            $"Bar 1 of the new clip is Arrangement bar {firstBar}. The clip lands in Session View beside the Arrangement, which is not changed; listen to it there and drag it to the Arrangement if you want to keep it.",
        };
        if (stretch.AudioClips > 0) notes.Add($"{stretch.AudioClips} audio clip(s) in the stretch are not part of the transition.");

        return new TransitionPreviewResponse(
            plan.PlanId, setRef,
            [
                "The same set is still open.",
                $"The notes on '{track.Name}' in Arrangement bars {firstBar}-{endBar - 1} are unchanged (fingerprint {sourceFingerprint}).",
                $"Scene {target.SlotIndex + 1} on '{track.Name}' is still empty.",
            ],
            new TransitionSource(trackRef, track.Name, At(start), At(start + length), stretch.Clips, stretch.Notes.Count, sourceFingerprint),
            new PlanTarget(targetSlotRef, track.Name, target.SlotIndex + 1, "empty"),
            new TransitionRecipeView(TransitionRecipe.Name, TransitionRecipe.Version, recipe.Style, recipe.Bars,
                result.Pitch, result.Pitch is { } p ? Music.PitchName(p) : null),
            new TransitionDiff(stretch.Notes.Count, result.Notes.Count, PerBar(result.Removed), PerBar(result.Added),
                shownRemoved, shownAdded, result.Removed.Count + result.Added.Count - shownRemoved.Count - shownAdded.Count, summary),
            [
                $"Create an empty {recipe.Bars}-bar MIDI clip named '{clipName}' in scene {target.SlotIndex + 1} on '{track.Name}'.",
                $"Write {result.Notes.Count} note(s) to it.",
                "Read the clip and the Arrangement stretch back and compare with the expected result.",
            ],
            new PlanExpected(result.Notes.Count, expectedFingerprint),
            notes, 0);
    }

    private async Task<bool> StretchIntactAsync(PlanRecord plan, CancellationToken ct)
    {
        try
        {
            var stretch = await ReadStretchAsync(plan.SetRef, plan.TrackRef!, plan.StretchStart, plan.ClipLength, ct);
            return Fingerprint.Of(StretchClip(plan.ClipLength, stretch.Notes)) == plan.SourceFingerprint;
        }
        catch (TaktverkException) { return false; }
    }
}
