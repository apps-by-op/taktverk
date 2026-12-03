namespace Taktverk.Core;

// Response shapes shared by the MCP tools and the typed local library.

public sealed record ErrorInfo(string Code, string Message, IReadOnlyList<string> Details);

/// <summary>A value Taktverk did not read from Live carries its source; "unknown" means not determined.</summary>
public sealed record SourcedValue(string? Value, string Source);

public sealed record RecipeInfo(string Name, int Version, string Description, IReadOnlyList<string> Requires);

public sealed record CapabilitiesResponse(
    string Server,
    string ServerVersion,
    AdapterInfo Adapter,
    IReadOnlyList<string> SupportedOperations,
    IReadOnlyList<RecipeInfo> Recipes,
    IReadOnlyList<string> Conventions);

public sealed record NoteView(double Start, int Bar, double Beat, int Pitch, string PitchName, double Velocity, double Duration, bool Mute);

public sealed record ClipView(string ClipRef, string Name, string SlotRef, int Scene, bool IsMidi, double LengthBeats);

public sealed record TrackView(
    string TrackRef,
    int Position,
    string Name,
    string Kind,
    SourcedValue Role,
    IReadOnlyList<string> Devices,
    int ClipCount,
    IReadOnlyList<ClipView> Clips,
    int ClipsOmitted);

public sealed record SlotView(string SlotRef, int Scene, string SceneName, ClipView? Clip);

public sealed record InspectSetResponse(
    string SetRef,
    string Name,
    double Tempo,
    string TimeSignature,
    SourcedValue Key,
    int TrackCount,
    int SceneCount,
    IReadOnlyList<TrackView>? Tracks,
    IReadOnlyList<SlotView>? Slots,
    string? NextCursor);

public sealed record PitchUse(int Pitch, string PitchName, int Count);

public sealed record InspectClipResponse(
    string SetRef,
    string ClipRef,
    string Name,
    string TrackRef,
    string TrackName,
    string SlotRef,
    int Scene,
    bool IsMidi,
    double LengthBeats,
    double LoopStart,
    double LoopEnd,
    bool Looping,
    string TimeSignature,
    string Fingerprint,
    int NoteCount,
    IReadOnlyList<PitchUse> PitchesUsed,
    IReadOnlyList<NoteView>? Notes,
    int NotesOmitted);

public sealed record PlanSource(string ClipRef, string Name, string TrackName, int Scene, int NoteCount, string Fingerprint);
public sealed record PlanTarget(string SlotRef, string TrackName, int Scene, string ExpectedState);
public sealed record PlanRecipe(string Name, int Version, long Seed, bool SeedDecidedNotes, int Pitch, string PitchName);
public sealed record PlanDiff(int NoteCountBefore, int NoteCountAfter, IReadOnlyList<NoteView> Added, int Removed, int Changed, string Summary);
public sealed record PlanExpected(int NoteCount, string Fingerprint);

public sealed record PreviewResponse(
    string PlanId,
    string SetRef,
    IReadOnlyList<string> Preconditions,
    PlanSource Source,
    PlanTarget Target,
    PlanRecipe Recipe,
    PlanDiff Diff,
    IReadOnlyList<string> Steps,
    PlanExpected Expected,
    int LiveWrites);

public sealed record OperationResponse(
    string RequestId,
    string PlanId,
    string Status,
    bool Replayed,
    IReadOnlyList<StepRecord> Steps,
    string? CreatedClipRef,
    string? TargetSlotRef,
    string CurrentState,
    bool RestoreAvailable,
    string Message,
    ParameterOutcome? Parameter = null);

/// <summary>Where a parameter operation stands: the value before, the value asked for and what Live shows now.</summary>
public sealed record ParameterOutcome(
    string ParameterRef, string Name, string DeviceName, double Before, double Requested, double? Current, string? CurrentDisplay);

public sealed record TransitionSource(
    string TrackRef, string TrackName, TimelinePoint Start, TimelinePoint End, IReadOnlyList<string> Clips, int NoteCount, string Fingerprint);

public sealed record TransitionRecipeView(string Name, int Version, string Style, int Bars, int? Pitch, string? PitchName);

/// <summary>Notes are positioned in the new clip: bar 1 is the first bar of the stretch. PerBar counts changes for each bar.</summary>
public sealed record TransitionDiff(
    int NoteCountBefore, int NoteCountAfter,
    IReadOnlyList<int> RemovedPerBar, IReadOnlyList<int> AddedPerBar,
    IReadOnlyList<NoteView> Removed, IReadOnlyList<NoteView> Added, int NotesOmitted, string Summary);

public sealed record TransitionPreviewResponse(
    string PlanId,
    string SetRef,
    IReadOnlyList<string> Preconditions,
    TransitionSource Source,
    PlanTarget Target,
    TransitionRecipeView Recipe,
    TransitionDiff Diff,
    IReadOnlyList<string> Steps,
    PlanExpected Expected,
    IReadOnlyList<string> Notes,
    int LiveWrites);

public sealed record ParameterDiff(
    string ParameterRef, string Name, double Before, string? BeforeDisplay, double After, string? AfterDisplay,
    double Min, double Max, bool IsQuantized, string Summary);

public sealed record ParameterPreviewResponse(
    string PlanId,
    string SetRef,
    IReadOnlyList<string> Preconditions,
    string DeviceRef,
    string DeviceName,
    string TrackName,
    IReadOnlyList<string> Path,
    ParameterDiff Diff,
    IReadOnlyList<string> Steps,
    int LiveWrites);
