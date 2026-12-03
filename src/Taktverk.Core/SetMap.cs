namespace Taktverk.Core;

// The wider read model: Arrangement clips, locators, groups, device chains and parameters.

public sealed record LocatorState(string Id, string Name, double Time);

public sealed record ArrangementClipState(string Id, string Name, bool IsMidi, double Start, double End, bool Muted);

/// <summary>ChainsOmitted counts chains that were not read because of the adapter's size limits.</summary>
public sealed record DeviceState(
    string Id, string Name, string ClassName, string Type, bool IsActive,
    IReadOnlyList<ChainState> Chains, int ChainsOmitted = 0);

public sealed record ChainState(string Id, string Name, IReadOnlyList<DeviceState> Devices);

/// <summary>Kind is midi, audio, group, return or master. GroupId is the id of the enclosing group track.</summary>
public sealed record MapTrackState(
    string Id, string Name, string Kind, string? GroupId,
    IReadOnlyList<ArrangementClipState> ArrangementClips,
    IReadOnlyList<DeviceState> Devices);

/// <summary>Tracks are in Live's order, followed by the return tracks and the master track.</summary>
public sealed record SetMapState(
    string InstanceId, string Name, double Tempo, TimeSignature Signature, double SongLength,
    IReadOnlyList<LocatorState> Locators,
    IReadOnlyList<MapTrackState> Tracks);

/// <summary>Where a device sits: the index of its track in the map, then alternating device and chain indices.</summary>
public sealed record DeviceLocation(int TrackIndex, IReadOnlyList<int> Steps, string DeviceId);

/// <summary>Automation is none, active or overridden. Display is the value as Live shows it, when the adapter can ask.</summary>
public sealed record ParameterState(
    string Id, string Name, string OriginalName, double Value, double Min, double Max,
    bool IsQuantized, bool IsEnabled, string Automation, string? Display);

/// <summary>Implemented by adapters that can read beyond Session clips.</summary>
public interface ISetMapAdapter
{
    Task<SetMapState> ReadMapAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ParameterState>> ReadParametersAsync(DeviceLocation device, CancellationToken ct = default);
}

/// <summary>One Arrangement MIDI clip in full. Start and End are timeline beats; markers, loop and
/// note positions are in the clip's own time.</summary>
public sealed record ArrangementClipDetail(
    string Id, string Name, double Start, double End, double StartMarker, double LoopStart, double LoopEnd, bool Looping,
    TimeSignature Signature, IReadOnlyList<Note> Notes);

/// <summary>Implemented by adapters that can read Arrangement notes and create an empty Session clip.</summary>
public interface IArrangementAdapter
{
    /// <summary>trackIndex is the position in the map's track list.</summary>
    Task<ArrangementClipDetail> ReadArrangementClipAsync(int trackIndex, string clipId, CancellationToken ct = default);

    /// <summary>Creates an empty MIDI clip; the slot must be empty.</summary>
    Task CreateClipAsync(int trackIndex, int slotIndex, double lengthBeats, string name, CancellationToken ct = default);
}

/// <summary>Implemented by adapters that can change a device parameter.</summary>
public interface IParameterAdapter
{
    /// <summary>The text the device would show for a value, without changing anything. Null when it cannot be asked.</summary>
    Task<string?> DisplayForValueAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default);
    Task SetParameterAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default);
}

// ── Response shapes ──────────────────────────────────────────────────────────

/// <summary>Positions on the Arrangement timeline: beats from the start, 1-based bar and beat, seconds.</summary>
public sealed record TimelinePoint(double Beats, int Bar, double Beat, double Seconds);

public sealed record LocatorView(string Name, TimelinePoint At, string Source);

/// <summary>A stretch where the same tracks have Arrangement clips. Source is always "derived": it is a
/// suggestion computed from clip boundaries, not something the producer marked.</summary>
public sealed record SectionView(TimelinePoint Start, TimelinePoint End, double Bars, IReadOnlyList<string> ActiveTracks, string Source);

public sealed record ArrangementClipView(string ClipRef, string Name, bool IsMidi, TimelinePoint Start, TimelinePoint End, bool Muted);

public sealed record ChainView(string Name, IReadOnlyList<DeviceView> Devices);

public sealed record DeviceView(
    string DeviceRef, string Name, string ClassName, string Type, bool IsActive,
    IReadOnlyList<ChainView>? Chains, int ChainsOmitted);

public sealed record MapTrackView(
    string TrackRef, int Position, string Name, string Kind, string? GroupRef, string? GroupName,
    int ArrangementClipCount, IReadOnlyList<ArrangementClipView> ArrangementClips, int ArrangementClipsOmitted,
    IReadOnlyList<DeviceView> Devices);

public sealed record MapSetResponse(
    string SetRef, string Name, double Tempo, string TimeSignature, TimelinePoint ArrangementEnd,
    IReadOnlyList<LocatorView> Locators,
    IReadOnlyList<SectionView> ProposedSections, int ProposedSectionsOmitted,
    int TrackCount, IReadOnlyList<MapTrackView> Tracks, string? NextCursor,
    IReadOnlyList<string> Notes);

public sealed record ParameterView(
    string ParameterRef, string Name, string? OriginalName, double Value, double Min, double Max,
    bool IsQuantized, bool IsEnabled, string Automation, string? Display);

public sealed record InspectDeviceResponse(
    string SetRef, string DeviceRef, string Name, string ClassName, string Type, bool IsActive,
    string TrackRef, string TrackName, IReadOnlyList<string> Path,
    int ParameterCount, int ParametersMatched, IReadOnlyList<ParameterView> Parameters, string? NextCursor);
