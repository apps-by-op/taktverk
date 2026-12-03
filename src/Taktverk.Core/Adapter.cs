namespace Taktverk.Core;

public static class Capability
{
    public const string ReadSet = "read_set";
    public const string ReadNotes = "read_notes";
    public const string DuplicateClip = "duplicate_clip";
    public const string WriteNotes = "write_notes";
    public const string DeleteClip = "delete_clip";
    public const string ReadArrangement = "read_arrangement";
    public const string ReadDevices = "read_devices";
    public const string CreateClip = "create_clip";
    public const string WriteParameters = "write_parameters";

    public static readonly IReadOnlyList<string> All =
        [ReadSet, ReadNotes, DuplicateClip, WriteNotes, DeleteClip, ReadArrangement, ReadDevices, CreateClip, WriteParameters];
}

/// <summary>What an adapter is and what it can actually do. Verification says how far it has been
/// proven against a real Live installation.</summary>
public sealed record AdapterInfo(
    string Name,
    string Kind,
    IReadOnlyDictionary<string, string> Versions,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Limitations,
    string Verification);

/// <summary>The only boundary the engine uses to reach Ableton Live. Positions are zero-based
/// track and Session-slot indices as seen in the most recent ReadSetAsync.</summary>
public interface ILiveAdapter
{
    Task<AdapterInfo> DescribeAsync(CancellationToken ct = default);
    Task<SetState> ReadSetAsync(CancellationToken ct = default);

    /// <summary>Full clip state, or null when the slot is empty.</summary>
    Task<ClipState?> ReadClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default);

    /// <summary>Native duplicate within one track; the target slot must be empty.</summary>
    Task DuplicateClipAsync(int trackIndex, int fromSlot, int toSlot, CancellationToken ct = default);

    Task AddNotesAsync(int trackIndex, int slotIndex, IReadOnlyList<Note> notes, CancellationToken ct = default);
    Task DeleteClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default);
}

/// <summary>Opaque references handed to clients. They embed ids, never names or bare indices.</summary>
public static class Refs
{
    /// <summary>The name an adapter reports for a set that has never been saved.</summary>
    public const string UnsavedSetName = "(unsaved set)";

    public static string Set(SetState set) => SetOf(set.InstanceId);
    public static string SetOf(string instanceId) => "set:" + Fingerprint.Hash(instanceId, 16);
    public static string Device(string deviceId) => "dev:" + deviceId;
    public static string Parameter(string parameterId) => "par:" + parameterId;
    public static string DeviceId(string deviceRef) => Strip(deviceRef, "dev:");
    public static string ParameterId(string parameterRef) => Strip(parameterRef, "par:");
    public static string Track(string trackId) => "trk:" + trackId;
    public static string Clip(string clipId) => "clip:" + clipId;
    public static string Slot(string trackId, string sceneId) => $"slot:{trackId}/{sceneId}";

    public sealed record ClipLocation(int TrackIndex, int SlotIndex, TrackState Track, ClipSummary Clip);
    public sealed record SlotLocation(int TrackIndex, int SlotIndex, TrackState Track, SceneState Scene, ClipSummary? Clip);

    public static void RequireSet(SetState set, string setRef)
    {
        if (Set(set) != setRef)
            throw new TaktverkException(ErrorCodes.SetChanged,
                "The open set is not the one this reference was issued for. Call inspect_set again.");
    }

    public static (int Index, TrackState Track) ResolveTrack(SetState set, string trackRef)
    {
        var id = Strip(trackRef, "trk:");
        var hits = set.Tracks.Select((t, i) => (Index: i, Track: t)).Where(x => x.Track.Id == id).ToList();
        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new TaktverkException(ErrorCodes.StaleReference, $"No track matches {trackRef}. Call inspect_set again."),
            _ => throw new TaktverkException(ErrorCodes.AmbiguousReference, $"{trackRef} matches {hits.Count} tracks."),
        };
    }

    /// <summary>Finds the clip by id wherever it now sits, so a moved clip still resolves.</summary>
    public static ClipLocation ResolveClip(SetState set, string clipRef)
    {
        var id = Strip(clipRef, "clip:");
        var hits = new List<ClipLocation>();
        for (var t = 0; t < set.Tracks.Count; t++)
            for (var s = 0; s < set.Tracks[t].Slots.Count; s++)
                if (set.Tracks[t].Slots[s].Clip is { } clip && clip.Id == id)
                    hits.Add(new ClipLocation(t, s, set.Tracks[t], clip));
        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new TaktverkException(ErrorCodes.StaleReference, $"No clip matches {clipRef}. It may have been deleted. Call inspect_set again."),
            _ => throw new TaktverkException(ErrorCodes.AmbiguousReference, $"{clipRef} matches {hits.Count} clips."),
        };
    }

    public static SlotLocation ResolveSlot(SetState set, string slotRef)
    {
        var body = Strip(slotRef, "slot:");
        var cut = body.IndexOf('/');
        if (cut <= 0 || cut == body.Length - 1)
            throw new TaktverkException(ErrorCodes.InvalidReference, $"'{slotRef}' is not a slot reference.");
        var (trackIndex, track) = ResolveTrack(set, "trk:" + body[..cut]);
        var sceneId = body[(cut + 1)..];
        var scenes = set.Scenes.Select((s, i) => (Index: i, Scene: s)).Where(x => x.Scene.Id == sceneId).ToList();
        if (scenes.Count == 0 || scenes[0].Index >= track.Slots.Count)
            throw new TaktverkException(ErrorCodes.StaleReference, $"No scene matches {slotRef}. Call inspect_set again.");
        if (scenes.Count > 1)
            throw new TaktverkException(ErrorCodes.AmbiguousReference, $"{slotRef} matches {scenes.Count} scenes.");
        return new SlotLocation(trackIndex, scenes[0].Index, track, scenes[0].Scene, track.Slots[scenes[0].Index].Clip);
    }

    private static string Strip(string reference, string prefix)
    {
        if (string.IsNullOrWhiteSpace(reference) || !reference.StartsWith(prefix, StringComparison.Ordinal) || reference.Length == prefix.Length)
            throw new TaktverkException(ErrorCodes.InvalidReference,
                $"'{reference}' is not a valid reference; expected one starting with '{prefix}' as returned by inspect_set or map_set.");
        return reference[prefix.Length..];
    }
}
