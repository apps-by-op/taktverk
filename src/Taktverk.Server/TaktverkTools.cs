using System.ComponentModel;
using ModelContextProtocol.Server;
using Taktverk.Core;

namespace Taktverk.Server;

/// <summary>Every tool answers with this envelope: exactly one of result and error is set.</summary>
public sealed record ToolResult<T>(T? Result, ErrorInfo? Error);

[McpServerToolType]
public sealed class TaktverkTools(TaktverkEngine engine)
{
    [McpServerTool(Name = "get_capabilities", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Adapter, versions, supported operations, recipes, conventions and limitations. Call first when unsure what this installation can do.")]
    public Task<ToolResult<CapabilitiesResponse>> GetCapabilities(CancellationToken ct) =>
        Run(() => engine.GetCapabilitiesAsync(ct));

    [McpServerTool(Name = "inspect_set", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Read the open Live set: setRef, tempo, time signature and a page of tracks with their clips. Use scope 'slots' with a trackRef to list one track's Session slots, including empty ones and their slotRef. Never writes.")]
    public Task<ToolResult<InspectSetResponse>> InspectSet(
        [Description("'tracks' (default) or 'slots'.")] string? scope = null,
        [Description("Required for scope 'slots': a trackRef from scope 'tracks'.")] string? trackRef = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        [Description("Page size, 1–100. Default 20.")] int? limit = null,
        CancellationToken ct = default) =>
        Run(() => engine.InspectSetAsync(scope, trackRef, cursor, limit, ct));

    [McpServerTool(Name = "inspect_clip", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Read one Session clip by clipRef: position, loop, time signature, fingerprint, pitches used and notes (beats, bar/beat, pitch, velocity). Never writes.")]
    public Task<ToolResult<InspectClipResponse>> InspectClip(
        [Description("setRef from inspect_set.")] string setRef,
        [Description("clipRef from inspect_set.")] string clipRef,
        [Description("Include the notes. Default true.")] bool includeNotes = true,
        [Description("Maximum notes returned, 1–2000. Default 256.")] int? noteLimit = null,
        CancellationToken ct = default) =>
        Run(() => engine.InspectClipAsync(setRef, clipRef, includeNotes, noteLimit, ct));

    [McpServerTool(Name = "map_set", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("A map of the open set beyond Session clips: the producer's locators, sections proposed from where Arrangement clips start and end (marked as derived), and per track its group, Arrangement clips and device chain including racks. Tracks are followed by return tracks and the master. Never writes.")]
    public Task<ToolResult<MapSetResponse>> MapSet(
        [Description("nextCursor from the previous page of tracks.")] string? cursor = null,
        [Description("Tracks per page, 1–100. Default 20.")] int? limit = null,
        [Description("Include device chains. Default true; set false for a smaller answer.")] bool includeDevices = true,
        CancellationToken ct = default) =>
        Run(() => engine.MapSetAsync(cursor, limit, includeDevices, ct));

    [McpServerTool(Name = "inspect_device", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Read the parameters of one device by deviceRef from map_set: parameterRef, name, value, range, whether it is stepped or disabled, automation state and the value as Live displays it. Use query to filter by name. Never writes.")]
    public Task<ToolResult<InspectDeviceResponse>> InspectDevice(
        [Description("setRef from map_set.")] string setRef,
        [Description("deviceRef from map_set.")] string deviceRef,
        [Description("Only parameters whose name contains this text, e.g. 'freq'.")] string? query = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        [Description("Parameters per page, 1–128. Default 32.")] int? limit = null,
        CancellationToken ct = default) =>
        Run(() => engine.InspectDeviceAsync(setRef, deviceRef, query, cursor, limit, ct));

    [McpServerTool(Name = "preview_variation", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Plan a variation without touching Live: a copy of a four-bar 4/4 MIDI clip in an empty slot on the same track, with a few soft notes added on a pitch the clip already uses. Returns a planId, the preconditions, the note diff and the steps. Show the diff to the user before apply_plan.")]
    public Task<ToolResult<PreviewResponse>> PreviewVariation(
        [Description("setRef from inspect_set.")] string setRef,
        [Description("clipRef of the clip to vary.")] string sourceClipRef,
        [Description("slotRef of an empty slot on the same track (inspect_set scope 'slots').")] string targetSlotRef,
        [Description("Recipe request. name must be 'ghost_notes'. Either give placements [{bar, beat, velocity, duration?}] (1-based; beat 3.5 is the 'and' of 3), or omit them and set count/grid/minVelocity/maxVelocity so the seed picks free grid positions in the last bar. pitch defaults to the clip's most used pitch.")] RecipeRequest recipe,
        [Description("Seed for seeded placement. The same seed gives the same notes. Default 0.")] long? seed = null,
        CancellationToken ct = default) =>
        Run(() => engine.PreviewVariationAsync(setRef, sourceClipRef, targetSlotRef, recipe, seed, ct));

    [McpServerTool(Name = "preview_transition", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Plan a transition without touching Live: read 4, 8 or 16 bars of one MIDI track's Arrangement that end where a new section starts, and plan a new Session clip in an empty slot on the same track. Style thin_out removes the weakest notes, more towards the end; build_up adds repeats on one pitch, denser and louder towards the end. The Arrangement itself is never changed. Returns a planId and the diff per bar. Show the diff to the user before apply_plan.")]
    public Task<ToolResult<TransitionPreviewResponse>> PreviewTransition(
        [Description("setRef from inspect_set or map_set.")] string setRef,
        [Description("trackRef of the MIDI track.")] string trackRef,
        [Description("slotRef of an empty Session slot on the same track (inspect_set with scope 'slots').")] string targetSlotRef,
        [Description("The bar where the next section starts, 1-based, for example the bar of a locator from map_set. The transition covers the bars before it.")] int endBar,
        [Description("thin_out or build_up.")] string style,
        [Description("Length in bars: 4, 8 or 16. Default 16.")] int bars = 16,
        [Description("build_up only: the MIDI pitch to repeat. Default: the most used pitch in the stretch.")] int? pitch = null,
        CancellationToken ct = default) =>
        Run(() => engine.PreviewTransitionAsync(setRef, trackRef, targetSlotRef, endBar, new TransitionRequest(style, bars, pitch), ct));

    [McpServerTool(Name = "preview_parameter_change", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Plan one device parameter change without touching Live. Checks that the parameter exists, is enabled, is not automated and that the value is inside its range, and returns a planId with the value before and after as Live displays them. Show the diff to the user before apply_plan. restore_operation sets the old value back.")]
    public Task<ToolResult<ParameterPreviewResponse>> PreviewParameterChange(
        [Description("setRef from map_set.")] string setRef,
        [Description("deviceRef from map_set.")] string deviceRef,
        [Description("parameterRef from inspect_device.")] string parameterRef,
        [Description("The new value in the parameter's own range (min to max from inspect_device), not the displayed unit.")] double value,
        CancellationToken ct = default) =>
        Run(() => engine.PreviewParameterChangeAsync(setRef, deviceRef, parameterRef, value, ct));

    [McpServerTool(Name = "apply_plan", Destructive = false, Idempotent = true, UseStructuredContent = true)]
    [Description("Apply a previewed plan. Re-checks every precondition, journals the request before the first write and reads the result back. status is applied, conflict, partial, unknown or failed. Repeating a requestId never writes twice; it returns the recorded outcome.")]
    public Task<ToolResult<OperationResponse>> ApplyPlan(
        [Description("planId from preview_variation.")] string planId,
        [Description("A new unique id for this intended apply, e.g. a UUID. Reuse it only to ask about the same apply.")] string requestId,
        CancellationToken ct = default) =>
        Run(() => engine.ApplyPlanAsync(planId, requestId, ct));

    [McpServerTool(Name = "get_operation", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Status of an apply by requestId, reconciled against what Live shows now: recorded steps, whether the created clip or the changed parameter still matches its receipt, and whether restore_operation is available. Use after a timeout or restart instead of retrying.")]
    public Task<ToolResult<OperationResponse>> GetOperation(
        [Description("The requestId given to apply_plan.")] string requestId,
        CancellationToken ct = default) =>
        Run(() => engine.GetOperationAsync(requestId, ct));

    [McpServerTool(Name = "restore_operation", Destructive = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Undo an apply. For a variation or transition: delete the clip it created, only while that clip still matches the receipt. For a parameter change: set the old value back, only while the parameter still holds the applied value. If the user has changed either since, nothing is touched and a conflict is returned. The original clip and the Arrangement are never touched.")]
    public Task<ToolResult<OperationResponse>> RestoreOperation(
        [Description("The requestId given to apply_plan.")] string requestId,
        CancellationToken ct = default) =>
        Run(() => engine.RestoreOperationAsync(requestId, ct));

    internal static async Task<ToolResult<T>> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return new ToolResult<T>(await action(), null);
        }
        catch (TaktverkException ex)
        {
            return new ToolResult<T>(default, new ErrorInfo(ex.Code, ex.Message, ex.Details));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return new ToolResult<T>(default, new ErrorInfo(ErrorCodes.AdapterUnavailable, ex.Message, []));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ToolResult<T>(default, new ErrorInfo("internal_error", $"{ex.GetType().Name}: {ex.Message}", []));
        }
    }
}
