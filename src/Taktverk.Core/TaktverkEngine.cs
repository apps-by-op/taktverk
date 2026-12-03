using System.Collections.Concurrent;
using System.Text.Json;

namespace Taktverk.Core;

/// <summary>The production engine: a read model, one validated recipe and a journaled apply.
/// The MCP tools are thin wrappers over these methods, so code can compose them directly.</summary>
public sealed partial class TaktverkEngine(ILiveAdapter adapter, Journal journal)
{
    public const string ServerVersion = "0.1.0";
    private const string StepDuplicate = "duplicate_clip";
    private const string StepAddNotes = "add_notes";
    private const string StepRestore = "delete_created_clip";
    private const int ClipsPerTrackInOverview = 8;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _setLocks = new();

    // ── Reading ──────────────────────────────────────────────────────────────

    public async Task<CapabilitiesResponse> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var info = await adapter.DescribeAsync(ct);
        return new CapabilitiesResponse(
            "taktverk", ServerVersion, info,
            ["get_capabilities", "inspect_set", "inspect_clip", "preview_variation", "apply_plan", "get_operation", "restore_operation",
             "analyze_audio", "analyze_low_end", "compare_audio", "map_set", "inspect_device", "preview_transition", "preview_parameter_change", "get_profile", "save_preference",
             "index_library", "search_library"],
            [new RecipeInfo(GhostNotesRecipe.Name, GhostNotesRecipe.Version,
                "Duplicate a four-bar 4/4 Session MIDI clip to an empty slot on the same track and add a few soft notes on a pitch the clip already uses.",
                [Capability.ReadSet, Capability.ReadNotes, Capability.DuplicateClip, Capability.WriteNotes]),
             new RecipeInfo(TransitionRecipe.Name, TransitionRecipe.Version,
                "Turn 4, 8 or 16 bars of one MIDI track's Arrangement into a transition (thin_out or build_up) as a new Session clip in an empty slot on the same track. The Arrangement is not changed.",
                [Capability.ReadSet, Capability.ReadArrangement, Capability.CreateClip, Capability.WriteNotes])],
            [
                "Positions and lengths are in quarter-note beats from the clip start; bar and beat are 1-based.",
                "Pitch is MIDI 0–127. Pitch names use C4 = 60; Live's piano roll labels the same key C3.",
                "Velocity is Live's 1–127 scale.",
                "References (setRef, trackRef, clipRef, slotRef) are valid for one opening of a set. Reopening the set invalidates them and any plan built on them.",
                "preview_variation, preview_transition and preview_parameter_change never write to Live. Only apply_plan and restore_operation write.",
                "A parameter is changed only when it is enabled and not automated, to a value inside its range; restore_operation sets the old value back while the parameter still holds the applied value.",
                "map_set and inspect_device are read-only. Arrangement positions are beats from the start of the timeline, with bar and seconds computed from the set's current tempo and time signature.",
                "index_library reads file names in folders the producer has named and stores a local index; search_library states the source of every hit and whether the file still exists.",
                "analyze_audio, analyze_low_end and compare_audio read local WAV files only. They work without Live and never write.",
            ]);
    }

    public async Task<InspectSetResponse> InspectSetAsync(string? scope = null, string? trackRef = null, string? cursor = null, int? limit = null, CancellationToken ct = default)
    {
        var set = await adapter.ReadSetAsync(ct);
        var offset = 0;
        if (!string.IsNullOrEmpty(cursor) && (!int.TryParse(cursor, out offset) || offset < 0))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "cursor must be the nextCursor value from a previous inspect_set call.");
        var take = Math.Clamp(limit ?? 20, 1, 100);

        List<TrackView>? tracks = null;
        List<SlotView>? slots = null;
        int total;
        switch (scope ?? "tracks")
        {
            case "tracks":
                total = set.Tracks.Count;
                tracks = [.. set.Tracks.Skip(offset).Take(take).Select((t, i) => ViewTrack(set, t, offset + i))];
                break;
            case "slots":
                if (string.IsNullOrEmpty(trackRef))
                    throw new TaktverkException(ErrorCodes.InvalidArgument, "scope 'slots' needs a trackRef from scope 'tracks'.");
                var (_, track) = Refs.ResolveTrack(set, trackRef);
                total = track.Slots.Count;
                slots = [.. track.Slots.Skip(offset).Take(take).Select((s, i) => new SlotView(
                    Refs.Slot(track.Id, set.Scenes[offset + i].Id), offset + i + 1, set.Scenes[offset + i].Name,
                    s.Clip is null ? null : ViewClip(set, track, offset + i, s.Clip)))];
                break;
            default:
                throw new TaktverkException(ErrorCodes.InvalidArgument, "scope must be 'tracks' or 'slots'.");
        }
        return new InspectSetResponse(Refs.Set(set), set.Name, set.Tempo, set.Signature.ToString(),
            new SourcedValue(null, "unknown"), set.Tracks.Count, set.Scenes.Count, tracks, slots,
            offset + take < total ? (offset + take).ToString() : null);
    }

    public async Task<InspectClipResponse> InspectClipAsync(string setRef, string clipRef, bool includeNotes = true, int? noteLimit = null, CancellationToken ct = default)
    {
        var set = await adapter.ReadSetAsync(ct);
        Refs.RequireSet(set, setRef);
        var at = Refs.ResolveClip(set, clipRef);
        var clip = await adapter.ReadClipAsync(at.TrackIndex, at.SlotIndex, ct)
            ?? throw new TaktverkException(ErrorCodes.StaleReference, $"{clipRef} is no longer in its slot. Call inspect_set again.");
        var cap = Math.Clamp(noteLimit ?? 256, 1, 2000);
        var ordered = Fingerprint.Sorted(clip.Notes).ToList();
        return new InspectClipResponse(
            setRef, clipRef, clip.Name, Refs.Track(at.Track.Id), at.Track.Name,
            Refs.Slot(at.Track.Id, set.Scenes[at.SlotIndex].Id), at.SlotIndex + 1,
            clip.IsMidi, clip.Length, clip.LoopStart, clip.LoopEnd, clip.Looping, clip.Signature.ToString(),
            Fingerprint.Of(clip), ordered.Count,
            [.. ordered.GroupBy(n => n.Pitch).OrderBy(g => g.Key).Select(g => new PitchUse(g.Key, Music.PitchName(g.Key), g.Count()))],
            includeNotes ? [.. ordered.Take(cap).Select(n => ViewNote(n, clip.Signature))] : null,
            includeNotes ? Math.Max(0, ordered.Count - cap) : ordered.Count);
    }

    // ── Preview ──────────────────────────────────────────────────────────────

    /// <summary>Computes a plan locally and stores it. Makes no writes to Live.</summary>
    public async Task<PreviewResponse> PreviewVariationAsync(string setRef, string sourceClipRef, string targetSlotRef, RecipeRequest recipe, long? seed = null, CancellationToken ct = default)
    {
        if (recipe.Name != GhostNotesRecipe.Name)
            throw new TaktverkException(ErrorCodes.InvalidRecipe, $"Unknown recipe '{recipe.Name}'. Supported: {GhostNotesRecipe.Name} (version {GhostNotesRecipe.Version}).");
        var info = await adapter.DescribeAsync(ct);
        var set = await adapter.ReadSetAsync(ct);
        Refs.RequireSet(set, setRef);
        var source = Refs.ResolveClip(set, sourceClipRef);
        var target = Refs.ResolveSlot(set, targetSlotRef);
        var clip = await adapter.ReadClipAsync(source.TrackIndex, source.SlotIndex, ct)
            ?? throw new TaktverkException(ErrorCodes.StaleReference, $"{sourceClipRef} is no longer in its slot. Call inspect_set again.");

        var limitations = GhostNotesRecipe.Limitations(set.Signature, clip, info.Capabilities);
        if (target.TrackIndex != source.TrackIndex)
            limitations.Add("The target slot is on another track; the variation must stay on the source track to keep its instrument and routing.");
        if (limitations.Count > 0)
            throw new TaktverkException(ErrorCodes.Unsupported, "This variation is not supported here. Nothing was written.", limitations);
        if (target.Clip is not null)
            throw new TaktverkException(ErrorCodes.TargetOccupied,
                $"The target slot (scene {target.SlotIndex + 1} on '{target.Track.Name}') already holds '{target.Clip.Name}'. Choose an empty slot.");

        var usedSeed = seed ?? 0;
        var result = GhostNotesRecipe.Compute(clip, recipe, usedSeed);
        var sourceFingerprint = Fingerprint.Of(clip);
        var expectedFingerprint = Fingerprint.Of(clip with { Notes = [.. clip.Notes, .. result.AddedNotes] });
        var planHash = Fingerprint.Hash(JsonSerializer.Serialize(new
        {
            setRef, sourceClipRef, sourceFingerprint, targetSlotRef,
            GhostNotesRecipe.Name, GhostNotesRecipe.Version, usedSeed, result.Pitch, result.AddedNotes, expectedFingerprint,
        }), 32);
        var plan = new PlanRecord("plan:" + planHash[..16], planHash, setRef, sourceClipRef, sourceFingerprint, clip.Notes.Count,
            targetSlotRef, GhostNotesRecipe.Name, GhostNotesRecipe.Version, usedSeed, result.Pitch, result.AddedNotes, expectedFingerprint);
        journal.SavePlan(plan);

        var added = result.AddedNotes.Select(n => ViewNote(n, clip.Signature)).ToList();
        var where = string.Join(" and ", added.Select(n => $"bar {n.Bar} beat {n.Beat:0.###} (velocity {n.Velocity:0.#})"));
        return new PreviewResponse(
            plan.PlanId, setRef,
            [
                "The same set is still open.",
                $"The source clip '{clip.Name}' is unchanged (fingerprint {sourceFingerprint}).",
                $"Scene {target.SlotIndex + 1} on '{target.Track.Name}' is still empty.",
            ],
            new PlanSource(sourceClipRef, clip.Name, source.Track.Name, source.SlotIndex + 1, clip.Notes.Count, sourceFingerprint),
            new PlanTarget(targetSlotRef, target.Track.Name, target.SlotIndex + 1, "empty"),
            new PlanRecipe(GhostNotesRecipe.Name, GhostNotesRecipe.Version, usedSeed, result.SeedUsed, result.Pitch, Music.PitchName(result.Pitch)),
            new PlanDiff(clip.Notes.Count, clip.Notes.Count + added.Count, added, 0, 0,
                $"Keeps all {clip.Notes.Count} notes and adds {added.Count} on pitch {result.Pitch} ({Music.PitchName(result.Pitch)}) at {where}. The original clip is not modified."),
            [
                $"Duplicate '{clip.Name}' from scene {source.SlotIndex + 1} to scene {target.SlotIndex + 1} on '{target.Track.Name}' (native duplicate).",
                $"Add {added.Count} note(s) to the copy.",
                "Read both clips back and compare with the expected result.",
            ],
            new PlanExpected(clip.Notes.Count + added.Count, expectedFingerprint),
            0);
    }

    // ── Apply, status, restore ───────────────────────────────────────────────

    public async Task<OperationResponse> ApplyPlanAsync(string planId, string requestId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "requestId must be a non-empty string of at most 128 characters, unique per intended apply.");
        var plan = journal.GetPlan(planId)
            ?? throw new TaktverkException(ErrorCodes.PlanNotFound, $"No plan '{planId}'. Call a preview tool first.");
        if (plan.Kind == PlanKind.Parameter) return await ApplyParameterAsync(plan, requestId, ct);
        var transition = plan.Kind == PlanKind.Transition;

        using var _ = await LockSetAsync(plan.SetRef, ct);
        if (journal.GetOperation(requestId) is { } existing)
        {
            if (existing.PlanHash != plan.PlanHash)
                throw new TaktverkException(ErrorCodes.RequestIdReused, $"requestId '{requestId}' was already used for another plan ({existing.PlanId}). Use a new requestId.");
            // Never write again for a known request id: answer from the journal and what Live shows now.
            return await ReconcileAsync(existing, plan, replayed: true, null, ct);
        }

        var now = DateTime.UtcNow.ToString("O");
        var operation = new OperationRecord(requestId, plan.PlanId, plan.PlanHash, OperationStatus.InProgress,
            [new StepRecord(FirstStep(plan), "pending"), new StepRecord(StepAddNotes, "pending")], null, null, "", now, now);

        // Re-check every precondition immediately before the first write.
        int trackIndex, sourceSlot, targetSlot;
        try
        {
            var set = await adapter.ReadSetAsync(ct);
            Refs.RequireSet(set, plan.SetRef);
            var target = Refs.ResolveSlot(set, plan.TargetSlotRef!);
            if (transition)
            {
                if (Refs.ResolveTrack(set, plan.TrackRef!).Index != target.TrackIndex)
                    throw new TaktverkException(ErrorCodes.Conflict, "The target slot is no longer on the source track.");
                if (target.Clip is not null)
                    throw new TaktverkException(ErrorCodes.TargetOccupied, $"The target slot now holds '{target.Clip.Name}'. It was left untouched.");
                if (!await StretchIntactAsync(plan, ct))
                    throw new TaktverkException(ErrorCodes.Conflict, "The Arrangement stretch was edited since the preview.");
                (trackIndex, sourceSlot, targetSlot) = (target.TrackIndex, -1, target.SlotIndex);
            }
            else
            {
                var source = Refs.ResolveClip(set, plan.SourceClipRef);
                if (target.TrackIndex != source.TrackIndex)
                    throw new TaktverkException(ErrorCodes.Conflict, "The source clip has moved to another track since the preview.");
                if (target.Clip is not null)
                    throw new TaktverkException(ErrorCodes.TargetOccupied, $"The target slot now holds '{target.Clip.Name}'. It was left untouched.");
                var clip = await adapter.ReadClipAsync(source.TrackIndex, source.SlotIndex, ct);
                if (clip is null || Fingerprint.Of(clip) != plan.SourceFingerprint)
                    throw new TaktverkException(ErrorCodes.Conflict, "The source clip was edited since the preview.");
                (trackIndex, sourceSlot, targetSlot) = (source.TrackIndex, source.SlotIndex, target.SlotIndex);
            }
        }
        catch (TaktverkException ex) when (ex.Code != ErrorCodes.AdapterUnavailable)
        {
            operation = operation with
            {
                Status = OperationStatus.Conflict,
                Steps = [new StepRecord(FirstStep(plan), "skipped"), new StepRecord(StepAddNotes, "skipped")],
                Message = $"Conflict before the first write ({ex.Code}): {ex.Message} Nothing was written. Preview again to get a current plan.",
            };
            journal.InsertOperation(operation);
            return Respond(operation, plan, false, "not_applicable", false);
        }

        journal.InsertOperation(operation);

        operation = Save(operation with { Steps = [new StepRecord(FirstStep(plan), "started"), operation.Steps[1]] });
        try
        {
            if (transition) await ArrangementAdapter.CreateClipAsync(trackIndex, targetSlot, plan.ClipLength, plan.ClipName ?? "Transition", ct);
            else await adapter.DuplicateClipAsync(trackIndex, sourceSlot, targetSlot, ct);
            var copy = await adapter.ReadClipAsync(trackIndex, targetSlot, ct);
            if (copy is null || Fingerprint.Of(copy) != BaseFingerprint(plan))
                return await ReconcileAsync(operation, plan, false,
                    transition ? "The new clip was not the expected empty clip after creation." : "The copy did not match the source after duplication.", ct);
            operation = Save(operation with
            {
                Steps = [new StepRecord(FirstStep(plan), "done"), new StepRecord(StepAddNotes, "started")],
                CreatedClipRef = Refs.Clip(copy.Id),
                ReceiptFingerprint = Fingerprint.Receipt(copy),
            });
            await adapter.AddNotesAsync(trackIndex, targetSlot, plan.AddedNotes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The write may or may not have reached Live. Look before saying anything, and never retry here.
            return await ReconcileAsync(operation, plan, false, ex.Message, ct);
        }
        return await ReconcileAsync(operation, plan, false, null, ct);
    }

    public async Task<OperationResponse> GetOperationAsync(string requestId, CancellationToken ct = default)
    {
        var (operation, plan) = Load(requestId);
        using var _ = await LockSetAsync(plan.SetRef, ct);
        operation = journal.GetOperation(requestId) ?? operation;
        return plan.Kind == PlanKind.Parameter
            ? await ReconcileParameterAsync(operation, plan, false, null, ct)
            : await ReconcileAsync(operation, plan, false, null, ct);
    }

    /// <summary>Deletes the clip an operation created, but only while it still matches the receipt.</summary>
    public async Task<OperationResponse> RestoreOperationAsync(string requestId, CancellationToken ct = default)
    {
        var (_, plan) = Load(requestId);
        using var _lock = await LockSetAsync(plan.SetRef, ct);
        var operation = journal.GetOperation(requestId)!;
        if (plan.Kind == PlanKind.Parameter) return await RestoreParameterAsync(operation, plan, ct);
        var untouched = plan.Kind == PlanKind.Transition ? "The Arrangement was not touched." : "The original clip was not touched.";
        if (operation.Status == OperationStatus.Restored)
            return Respond(operation, plan, true, "missing", false);
        if (operation.Status is not (OperationStatus.Applied or OperationStatus.Partial))
            throw new TaktverkException(ErrorCodes.Conflict,
                $"Only an applied or partial operation can be restored; this one is '{operation.Status}'. Call get_operation for details.");

        var set = await adapter.ReadSetAsync(ct);
        Refs.RequireSet(set, plan.SetRef);
        var slot = Refs.ResolveSlot(set, plan.TargetSlotRef!);
        var clip = slot.Clip is null ? null : await adapter.ReadClipAsync(slot.TrackIndex, slot.SlotIndex, ct);
        if (clip is null)
        {
            // An earlier restore was sent but never confirmed: the empty slot confirms it now.
            if (operation.Steps.Any(s => s.Name == StepRestore && s.Status is "started" or "unknown"))
            {
                operation = Save(operation with
                {
                    Status = OperationStatus.Restored,
                    Steps = [.. operation.Steps.Where(s => s.Name != StepRestore), new StepRecord(StepRestore, "done")],
                    Message = "Verified: the created clip was deleted by the earlier restore and the target slot is empty again.",
                });
                return Respond(operation, plan, false, "missing", false);
            }
            throw new TaktverkException(ErrorCodes.Conflict, "The created clip is no longer in its slot, so there is nothing to restore.");
        }
        if (Refs.Clip(clip.Id) != operation.CreatedClipRef || Fingerprint.Receipt(clip) != operation.ReceiptFingerprint)
            throw new TaktverkException(ErrorCodes.Conflict,
                "The created clip has been edited since the operation, so it no longer matches the receipt. It was left untouched; delete it by hand if you no longer want it.");

        operation = Save(operation with { Steps = [.. operation.Steps.Where(s => s.Name != StepRestore), new StepRecord(StepRestore, "started")] });
        string? error = null;
        try { await adapter.DeleteClipAsync(slot.TrackIndex, slot.SlotIndex, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }

        bool gone;
        try { gone = Refs.ResolveSlot(await adapter.ReadSetAsync(ct), plan.TargetSlotRef!).Clip is null; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            operation = Save(operation with
            {
                Steps = [.. operation.Steps.SkipLast(1), new StepRecord(StepRestore, "unknown", ex.Message)],
                Message = $"The restore was sent but Live could not be read to verify it: {ex.Message} Call restore_operation again once Live responds.",
            });
            return Respond(operation, plan, false, "unverified", false);
        }
        if (!gone)
        {
            operation = Save(operation with
            {
                Steps = [.. operation.Steps.SkipLast(1), new StepRecord(StepRestore, "failed", error)],
                Message = $"The created clip is still present; the restore did not take effect. {error}".Trim(),
            });
            return Respond(operation, plan, false, "matches_receipt", true);
        }
        operation = Save(operation with
        {
            Status = OperationStatus.Restored,
            Steps = [.. operation.Steps.SkipLast(1), new StepRecord(StepRestore, "done")],
            Message = $"Verified: the created clip was deleted and the target slot is empty again. {untouched}",
        });
        return Respond(operation, plan, false, "missing", false);
    }

    // ── Reconciliation: the single place that decides what actually happened ──

    private async Task<OperationResponse> ReconcileAsync(OperationRecord operation, PlanRecord plan, bool replayed, string? error, CancellationToken ct)
    {
        if (operation.Status is OperationStatus.Conflict or OperationStatus.Restored)
            return Respond(operation, plan, replayed, operation.Status == OperationStatus.Restored ? "missing" : "not_applicable", false);

        var settled = operation.Status is OperationStatus.Applied or OperationStatus.Partial;
        // "failed" is looked at again because a write that timed out can still land in Live afterwards,
        // but it is only ever upgraded on positive evidence, never downgraded to unknown.
        var wasFailed = operation.Status == OperationStatus.Failed;
        var keep = settled || wasFailed;
        var because = error is null ? "" : $" Adapter error: {error}";
        ClipState? clip;
        bool sourceIntact;
        try
        {
            var set = await adapter.ReadSetAsync(ct);
            if (Refs.Set(set) != plan.SetRef)
            {
                var note = "The set this operation ran in is no longer open, so its effect cannot be verified now." + because;
                return Respond(keep ? operation : Save(operation with { Status = OperationStatus.Unknown, Message = note }),
                    plan, replayed, "unverified", false, settled ? note : null);
            }
            var slot = Refs.ResolveSlot(set, plan.TargetSlotRef!);
            clip = slot.Clip is null ? null : await adapter.ReadClipAsync(slot.TrackIndex, slot.SlotIndex, ct);
            sourceIntact = plan.Kind == PlanKind.Transition ? await StretchIntactAsync(plan, ct) : await SourceIntactAsync(set, plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var note = $"Live could not be read to verify the outcome: {ex.Message}{because} Do not retry blindly; call get_operation once Live responds.";
            return Respond(keep ? operation : Save(operation with { Status = OperationStatus.Unknown, Message = note }),
                plan, replayed, "unverified", false, settled ? note : null);
        }

        var fingerprint = clip is null ? null : Fingerprint.Of(clip);
        var clipRef = clip is null ? null : Refs.Clip(clip.Id);
        if (settled)
        {
            var state = clip is null ? "missing"
                : clipRef == operation.CreatedClipRef && Fingerprint.Receipt(clip) == operation.ReceiptFingerprint ? "matches_receipt" : "modified";
            return Respond(operation, plan, replayed, state, state == "matches_receipt");
        }

        var transition = plan.Kind == PlanKind.Transition;
        var sourceNote = transition
            ? sourceIntact ? " The Arrangement stretch is verified unchanged." : " Warning: the Arrangement stretch no longer matches its snapshot."
            : sourceIntact ? " The original clip is verified unchanged." : " Warning: the original clip no longer matches its snapshot.";
        if (clip is null)
        {
            if (wasFailed) return Respond(operation, plan, replayed, "missing", false);
            return Respond(Save(operation with
            {
                Status = OperationStatus.Failed,
                Steps = [.. operation.Steps.Select(s => s.Status == "started" ? s with { Status = "failed", Detail = error } : s)],
                Message = $"Verified: nothing was written; the target slot is still empty.{because} Use a new requestId to try again.",
            }), plan, replayed, "missing", false);
        }
        if (operation.CreatedClipRef is null && journal.IsClipClaimedByOther(clipRef!, operation.RequestId))
        {
            // The clip in the slot belongs to another request; this one must not adopt it.
            if (wasFailed) return Respond(operation, plan, replayed, "not_applicable", false);
            return Respond(Save(operation with
            {
                Status = OperationStatus.Failed,
                Steps = [.. operation.Steps.Select(s => s.Status == "started" ? s with { Status = "failed", Detail = error } : s)],
                Message = $"This request wrote nothing: the clip now in the target slot was created by another request.{because}",
            }), plan, replayed, "not_applicable", false);
        }
        if (operation.CreatedClipRef is not null && clipRef != operation.CreatedClipRef)
        {
            if (wasFailed) return Respond(operation, plan, replayed, "not_applicable", false);
            return Respond(Save(operation with
            {
                Status = OperationStatus.Unknown,
                Message = $"The target slot now holds a different clip than the one this operation created. It was left untouched.{because}",
            }), plan, replayed, "modified", false);
        }
        if (fingerprint == plan.ExpectedFingerprint)
        {
            return Respond(Save(operation with
            {
                Status = OperationStatus.Applied,
                Steps = [new StepRecord(FirstStep(plan), "done"), new StepRecord(StepAddNotes, "done")],
                CreatedClipRef = clipRef,
                ReceiptFingerprint = Fingerprint.Receipt(clip),
                Message = (transition
                    ? $"Verified by reading back: the transition clip '{clip.Name}' has {clip.Notes.Count} notes (the stretch has {plan.SourceNoteCount}).{sourceNote}"
                    : $"Verified by reading back: the variation has {clip.Notes.Count} notes ({plan.SourceNoteCount} original + {plan.AddedNotes.Count} new).{sourceNote}")
                    + (error is null ? "" : " The adapter reported an error after the write had already taken effect."),
            }), plan, replayed, "matches_receipt", true);
        }
        if (fingerprint == BaseFingerprint(plan) && (!transition || clip.Name == plan.ClipName))
        {
            return Respond(Save(operation with
            {
                Status = OperationStatus.Partial,
                Steps = [new StepRecord(FirstStep(plan), "done"), new StepRecord(StepAddNotes, "failed", error)],
                CreatedClipRef = clipRef,
                ReceiptFingerprint = Fingerprint.Receipt(clip),
                Message = $"Partial: the {(transition ? "new clip" : "copy")} exists in the target slot but the notes were not added.{because}{sourceNote} Call restore_operation to delete it, then preview again.",
            }), plan, replayed, "matches_receipt", true);
        }
        if (wasFailed) return Respond(operation, plan, replayed, "not_applicable", false);
        return Respond(Save(operation with
        {
            Status = OperationStatus.Unknown,
            CreatedClipRef = operation.CreatedClipRef ?? clipRef,
            Message = $"The target slot holds a clip that matches neither the first step nor the finished result. It was left untouched; inspect it before doing anything else.{because}{sourceNote}",
        }), plan, replayed, "modified", false);
    }

    private async Task<bool> SourceIntactAsync(SetState set, PlanRecord plan, CancellationToken ct)
    {
        try
        {
            var source = Refs.ResolveClip(set, plan.SourceClipRef);
            var clip = await adapter.ReadClipAsync(source.TrackIndex, source.SlotIndex, ct);
            return clip is not null && Fingerprint.Of(clip) == plan.SourceFingerprint;
        }
        catch (TaktverkException) { return false; }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private (OperationRecord Operation, PlanRecord Plan) Load(string requestId)
    {
        var operation = journal.GetOperation(requestId)
            ?? throw new TaktverkException(ErrorCodes.OperationNotFound, $"No operation with requestId '{requestId}' in the journal.");
        var plan = journal.GetPlan(operation.PlanId)
            ?? throw new TaktverkException(ErrorCodes.PlanNotFound, $"The plan '{operation.PlanId}' for this operation is missing from the journal.");
        return (operation, plan);
    }

    private OperationRecord Save(OperationRecord operation)
    {
        var updated = operation with { UpdatedUtc = DateTime.UtcNow.ToString("O") };
        journal.UpdateOperation(updated);
        return updated;
    }

    private static OperationResponse Respond(OperationRecord operation, PlanRecord plan, bool replayed, string currentState, bool restoreAvailable, string? note = null) =>
        new(operation.RequestId, operation.PlanId, operation.Status, replayed, operation.Steps, operation.CreatedClipRef,
            plan.TargetSlotRef, currentState, restoreAvailable,
            note is null ? operation.Message : $"{operation.Message} {note}".Trim());

    private async Task<IDisposable> LockSetAsync(string setRef, CancellationToken ct)
    {
        var gate = _setLocks.GetOrAdd(setRef, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private static TrackView ViewTrack(SetState set, TrackState track, int index)
    {
        var clips = track.Slots.Select((s, i) => (Slot: s, Index: i)).Where(x => x.Slot.Clip is not null).ToList();
        return new TrackView(Refs.Track(track.Id), index + 1, track.Name, track.Kind, new SourcedValue(null, "unknown"),
            [.. track.Devices.Take(8)], clips.Count,
            [.. clips.Take(ClipsPerTrackInOverview).Select(x => ViewClip(set, track, x.Index, x.Slot.Clip!))],
            Math.Max(0, clips.Count - ClipsPerTrackInOverview));
    }

    private static ClipView ViewClip(SetState set, TrackState track, int slotIndex, ClipSummary clip) =>
        new(Refs.Clip(clip.Id), clip.Name, Refs.Slot(track.Id, set.Scenes[slotIndex].Id), slotIndex + 1, clip.IsMidi, clip.Length);

    private static NoteView ViewNote(Note note, TimeSignature signature)
    {
        var (bar, beat) = Music.BarBeat(note.Start, signature);
        return new NoteView(note.Start, bar, beat, note.Pitch, Music.PitchName(note.Pitch), note.Velocity, note.Duration, note.Mute);
    }
}
