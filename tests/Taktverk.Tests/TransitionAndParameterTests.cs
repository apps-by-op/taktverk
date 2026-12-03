using Taktverk.Core;

namespace Taktverk.Tests;

/// <summary>Stage 4, second and third delivery: a transition built from the Arrangement, and a device
/// parameter change with diff, read-back and restore.</summary>
public sealed class TransitionAndParameterTests : IDisposable
{
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"taktverk-s4-{Guid.NewGuid():N}.db");
    private readonly List<Journal> _journals = [];

    private (TaktverkEngine Engine, FixtureAdapter Adapter) Open()
    {
        var adapter = Fixtures.Load("arrangement-map.json");
        var journal = new Journal(_journalPath);
        _journals.Add(journal);
        return (new TaktverkEngine(adapter, journal), adapter);
    }

    public void Dispose()
    {
        foreach (var journal in _journals) journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_journalPath);
    }

    private static async Task<(string SetRef, string Track, string Slot)> KickAsync(TaktverkEngine engine, int scene = 1)
    {
        var set = await engine.InspectSetAsync();
        var track = set.Tracks!.Single(t => t.Name == "Kick").TrackRef;
        var slots = await engine.InspectSetAsync("slots", track);
        return (set.SetRef, track, slots.Slots![scene - 1].SlotRef);
    }

    private static async Task<TaktverkException> Fails(Func<Task> action) => await Assert.ThrowsAsync<TaktverkException>(action);

    // ── Reading the Arrangement ──────────────────────────────────────────────

    [Fact]
    public void A_looped_clip_is_unrolled_and_cut_at_the_range()
    {
        // Starts one beat into its content, plays to the loop end at 4, then repeats 2–4.
        var clip = new ArrangementClipDetail("c", "c", Start: 8, End: 16, StartMarker: 1, LoopStart: 2, LoopEnd: 4, Looping: true,
            new TimeSignature(4, 4),
            [new Note(60, 0, 1, 100), new Note(61, 1, 0.5, 100), new Note(62, 3.5, 2, 100)]);

        var all = TransitionRecipe.NotesInRange(clip, 8, 16);
        // First pass covers clip time 1–4 at 8–11; then 2–4 repeats at 11, 13 and 15 (cut by the clip end at 16).
        Assert.Equal([(61, 0.0), (62, 2.5), (62, 4.5), (62, 6.5)], all.Select(n => (n.Pitch, n.Start)));
        // A note is cut where its pass ends.
        Assert.All(all.Where(n => n.Pitch == 62), n => Assert.Equal(0.5, n.Duration));

        // A range inside the clip: positions are relative to the range start.
        Assert.Equal([(62, 0.5)], TransitionRecipe.NotesInRange(clip, 10, 12).Select(n => (n.Pitch, n.Start)));

        // Unlooped: the content simply runs on from the start marker.
        var straight = TransitionRecipe.NotesInRange(clip with { Looping = false }, 8, 16);
        Assert.Equal([(61, 0.0), (62, 2.5)], straight.Select(n => (n.Pitch, n.Start)));
        Assert.Equal(2, straight[1].Duration);
    }

    // ── Transition ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Thin_out_removes_more_in_each_phase_and_writes_nothing_until_applied()
    {
        var (engine, adapter) = Open();
        var (setRef, track, slot) = await KickAsync(engine);

        // The eight bars before the "Break" locator at bar 9.
        var preview = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 8));
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal(72, preview.Diff.NoteCountBefore);
        Assert.Equal([0, 0, 2, 2, 5, 5, 7, 7], preview.Diff.RemovedPerBar);
        Assert.Equal(44, preview.Diff.NoteCountAfter);
        Assert.Equal(1, preview.Source.Start.Bar);
        Assert.Equal(9, preview.Source.End.Bar);
        // The weakest go first: the off-beat sixteenth and a soft eighth.
        Assert.Equal([(3, 3.5, 42), (3, 3.75, 38)], preview.Diff.Removed.Take(2).Select(n => (n.Bar, n.Beat, n.Pitch)));

        // Same request, same plan.
        Assert.Equal(preview.PlanId, (await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 8))).PlanId);

        var applied = await engine.ApplyPlanAsync(preview.PlanId, "t-1");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        Assert.Equal(["create_clip", "add_notes"], applied.Steps.Select(s => s.Name));
        Assert.All(applied.Steps, s => Assert.Equal("done", s.Status));
        Assert.Contains("Arrangement stretch is verified unchanged", applied.Message);

        var clip = await engine.InspectClipAsync(setRef, applied.CreatedClipRef!);
        Assert.Equal("Transition thin_out bars 1-8", clip.Name);
        Assert.Equal(32, clip.LengthBeats);
        Assert.Equal(44, clip.NoteCount);
        Assert.Equal(preview.Expected.Fingerprint, clip.Fingerprint);
        // The last two bars keep only the first two kicks.
        Assert.Equal([(36, 1.0), (36, 2.0)], clip.Notes!.Where(n => n.Bar == 8).Select(n => (n.Pitch, n.Beat)));

        // A repeated request does not write again.
        var writes = adapter.WriteCount;
        Assert.True((await engine.ApplyPlanAsync(preview.PlanId, "t-1")).Replayed);
        Assert.Equal(writes, adapter.WriteCount);

        var restored = await engine.RestoreOperationAsync("t-1");
        Assert.Equal(OperationStatus.Restored, restored.Status);
        Assert.Null((await engine.InspectSetAsync("slots", track)).Slots![0].Clip);
    }

    [Fact]
    public async Task Build_up_adds_repeats_that_grow_denser_and_louder()
    {
        var (engine, _) = Open();
        var (setRef, track, slot) = await KickAsync(engine);

        var preview = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("build_up", 8));
        Assert.Equal(36, preview.Recipe.Pitch);
        Assert.Equal([0, 0, 0, 0, 1, 1, 4, 12], preview.Diff.AddedPerBar);
        Assert.Equal(90, preview.Diff.NoteCountAfter);
        var velocities = preview.Diff.Added.Select(n => n.Velocity).ToList();
        Assert.Equal(53, velocities[0]);
        Assert.Equal(99, velocities[^1]);
        Assert.Equal(velocities.Order(), velocities);

        // Another used pitch can be chosen; an unused one cannot.
        var snare = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("build_up", 8, 38));
        Assert.All(snare.Diff.Added, n => Assert.Equal(38, n.Pitch));
        Assert.Equal(ErrorCodes.InvalidRecipe, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("build_up", 8, 60)))).Code);

        var applied = await engine.ApplyPlanAsync(preview.PlanId, "b-1");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        Assert.Equal(90, (await engine.InspectClipAsync(setRef, applied.CreatedClipRef!)).NoteCount);
    }

    [Fact]
    public async Task Sixteen_bars_span_several_clips_and_a_gap()
    {
        var (engine, _) = Open();
        var (setRef, track, slot) = await KickAsync(engine);

        // Bars 1–16: eight bars of clip, four empty bars, four bars of the second clip.
        var preview = await engine.PreviewTransitionAsync(setRef, track, slot, 17, new TransitionRequest("thin_out"));
        Assert.Equal(["Kick A", "Kick A"], preview.Source.Clips);
        Assert.Equal(108, preview.Diff.NoteCountBefore);
        Assert.Equal([0, 0, 0, 0, 2, 2, 2, 2, 0, 0, 0, 0, 7, 7, 7, 7], preview.Diff.RemovedPerBar);
        Assert.Equal(OperationStatus.Applied, (await engine.ApplyPlanAsync(preview.PlanId, "s-1")).Status);
    }

    [Fact]
    public async Task Transition_limits_are_reported_before_anything_is_written()
    {
        var (engine, adapter) = Open();
        var (setRef, track, slot) = await KickAsync(engine);
        var set = await engine.InspectSetAsync();

        Assert.Equal(ErrorCodes.InvalidRecipe, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("fade", 8)))).Code);
        Assert.Equal(ErrorCodes.InvalidRecipe, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 6)))).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 8, new TransitionRequest("thin_out", 8)))).Code);

        // Bars 9–12 on the kick track are empty.
        Assert.Equal(ErrorCodes.InvalidRecipe, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 13, new TransitionRequest("thin_out", 4)))).Code);

        // A group track has no notes of its own; a slot on another track is refused.
        var group = set.Tracks!.Single(t => t.Name == "Drums").TrackRef;
        var groupSlot = (await engine.InspectSetAsync("slots", group)).Slots![0].SlotRef;
        Assert.Equal(ErrorCodes.Unsupported, (await Fails(() => engine.PreviewTransitionAsync(setRef, group, groupSlot, 9, new TransitionRequest("thin_out", 8)))).Code);
        Assert.Equal(ErrorCodes.Unsupported, (await Fails(() => engine.PreviewTransitionAsync(setRef, track, groupSlot, 9, new TransitionRequest("thin_out", 8)))).Code);

        adapter.Edit(s => s.DisabledCapabilities.Add(Capability.CreateClip));
        var off = await Fails(() => engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 8)));
        Assert.Equal(ErrorCodes.Unsupported, off.Code);
        Assert.Contains(off.Details, d => d.Contains("create_clip"));
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task A_changed_arrangement_or_an_occupied_slot_stops_the_apply()
    {
        var (engine, adapter) = Open();
        var (setRef, track, slot) = await KickAsync(engine);
        var preview = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 8));

        adapter.Edit(s => s.Tracks.Single(t => t.Id == "trkKick").Arrangement[0].Notes[0] = new Note(36, 0, 0.25, 90));
        var edited = await engine.ApplyPlanAsync(preview.PlanId, "c-1");
        Assert.Equal(OperationStatus.Conflict, edited.Status);
        Assert.Contains("Arrangement stretch was edited", edited.Message);
        Assert.Equal(0, adapter.WriteCount);

        var fresh = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("thin_out", 8));
        Assert.NotEqual(preview.PlanId, fresh.PlanId);
        adapter.Edit(s => s.Tracks.Single(t => t.Id == "trkKick").Slots[0] = new FixtureClip { Id = "mine", Name = "Mine" });
        var occupied = await engine.ApplyPlanAsync(fresh.PlanId, "c-2");
        Assert.Equal(OperationStatus.Conflict, occupied.Status);
        Assert.Contains("target_occupied", occupied.Message);
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task An_interrupted_transition_is_reported_as_partial_and_can_be_restored()
    {
        var (engine, adapter) = Open();
        var (setRef, track, slot) = await KickAsync(engine);
        var preview = await engine.PreviewTransitionAsync(setRef, track, slot, 9, new TransitionRequest("build_up", 8));

        adapter.BeforeWrite = capability => { if (capability == Capability.WriteNotes) throw new IOException("injected: connection lost"); };
        var partial = await engine.ApplyPlanAsync(preview.PlanId, "p-1");
        Assert.Equal(OperationStatus.Partial, partial.Status);
        Assert.Equal(["done", "failed"], partial.Steps.Select(s => s.Status));
        Assert.True(partial.RestoreAvailable);
        adapter.BeforeWrite = null;

        Assert.Equal(OperationStatus.Restored, (await engine.RestoreOperationAsync("p-1")).Status);

        // A lost reply after the notes landed is still found as applied.
        adapter.AfterWrite = capability => { if (capability == Capability.WriteNotes) throw new IOException("injected: reply lost"); };
        var applied = await engine.ApplyPlanAsync(preview.PlanId, "p-2");
        Assert.Equal(OperationStatus.Applied, applied.Status);
    }

    // ── Parameter change ─────────────────────────────────────────────────────

    private const string Eq = "dev:devEqSub";
    private const string Gain = "par:parGain";

    private static async Task<double> ValueAsync(TaktverkEngine engine, string setRef, string parameterRef = Gain) =>
        (await engine.InspectDeviceAsync(setRef, Eq)).Parameters.Single(p => p.ParameterRef == parameterRef).Value;

    [Fact]
    public async Task A_parameter_change_shows_a_diff_is_read_back_and_can_be_restored()
    {
        var (engine, adapter) = Open();
        var setRef = (await engine.MapSetAsync()).SetRef;

        var preview = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 2.5);
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal((-3.0, "-3.00 dB", 2.5, "2.5"), (preview.Diff.Before, preview.Diff.BeforeDisplay, preview.Diff.After, preview.Diff.AfterDisplay));
        Assert.Equal(["Bass", "Bass Rack", "Sub", "EQ Eight"], preview.Path);

        var applied = await engine.ApplyPlanAsync(preview.PlanId, "g-1");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        Assert.Equal(2.5, applied.Parameter!.Current);
        Assert.True(applied.RestoreAvailable);
        Assert.Null(applied.CreatedClipRef);
        Assert.Equal(2.5, await ValueAsync(engine, setRef));
        Assert.Equal(1, adapter.WriteCount);

        // A repeated request answers from the journal and Live, without writing.
        var again = await engine.ApplyPlanAsync(preview.PlanId, "g-1");
        Assert.True(again.Replayed);
        Assert.Equal(OperationStatus.Applied, again.Status);
        Assert.Equal(1, adapter.WriteCount);
        Assert.Equal("matches_receipt", (await engine.GetOperationAsync("g-1")).CurrentState);

        var restored = await engine.RestoreOperationAsync("g-1");
        Assert.Equal(OperationStatus.Restored, restored.Status);
        Assert.Equal(-3, await ValueAsync(engine, setRef));
        Assert.Equal(2, adapter.WriteCount);
        Assert.True((await engine.RestoreOperationAsync("g-1")).Replayed);
        Assert.Equal(2, adapter.WriteCount);
    }

    [Fact]
    public async Task Automated_disabled_out_of_range_and_stepped_parameters_are_refused()
    {
        var (engine, adapter) = Open();
        var setRef = (await engine.MapSetAsync()).SetRef;

        var automated = await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, "par:parFreq", 0.5));
        Assert.Equal(ErrorCodes.Unsupported, automated.Code);
        Assert.Contains(automated.Details, d => d.Contains("automated"));

        var disabled = await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, "par:parMacro", 10));
        Assert.Equal(ErrorCodes.Unsupported, disabled.Code);
        Assert.Contains(disabled.Details, d => d.Contains("disabled"));

        Assert.Equal(ErrorCodes.InvalidArgument, (await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 15.5))).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, (await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, Gain, -3))).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, (await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, "par:parOn", 0.5))).Code);
        Assert.Equal(0, adapter.WriteCount);

        // Automation added after the preview stops the apply.
        var preview = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 1);
        adapter.Edit(s => Find(s, "devEqSub").Parameters.Single(p => p.Id == "parGain").Automation = "active");
        var conflict = await engine.ApplyPlanAsync(preview.PlanId, "a-1");
        Assert.Equal(OperationStatus.Conflict, conflict.Status);
        Assert.Contains("automated", conflict.Message);
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task A_missing_plugin_or_parameter_is_reported_not_guessed()
    {
        var (engine, adapter) = Open();
        var setRef = (await engine.MapSetAsync()).SetRef;

        // A plug-in that Live could not load shows up as a device with next to no parameters.
        adapter.Edit(s => s.Tracks.Single(t => t.Id == "trkBass").DeviceChain.Add(new FixtureDevice
        {
            Id = "devPlug", Name = "Missing Synth", ClassName = "PluginDevice",
            Parameters = [new FixtureParameter { Id = "plugOn", Name = "Device On", Value = 1, IsQuantized = true }],
        }));
        var missing = await Fails(() => engine.PreviewParameterChangeAsync(setRef, "dev:devPlug", "par:cutoff", 0.5));
        Assert.Equal(ErrorCodes.StaleReference, missing.Code);
        Assert.Contains(missing.Details, d => d.Contains("exposes 1 parameter"));
        Assert.Contains(missing.Details, d => d.Contains("plug-in"));

        // A device removed after the preview: conflict, nothing written.
        var preview = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 1);
        adapter.Edit(s => s.Tracks.Single(t => t.Id == "trkBass").DeviceChain[0].Chains[0].Devices.RemoveAt(1));
        var gone = await engine.ApplyPlanAsync(preview.PlanId, "m-1");
        Assert.Equal(OperationStatus.Conflict, gone.Status);
        Assert.Contains("stale_reference", gone.Message);
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal(ErrorCodes.StaleReference, (await Fails(() => engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 1))).Code);
    }

    [Fact]
    public async Task A_value_changed_by_hand_is_never_overwritten()
    {
        var (engine, adapter) = Open();
        var setRef = (await engine.MapSetAsync()).SetRef;
        void SetGain(double value) => adapter.Edit(s => Find(s, "devEqSub").Parameters.Single(p => p.Id == "parGain").Value = value);

        // Changed between preview and apply.
        var preview = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 4);
        SetGain(-6);
        var conflict = await engine.ApplyPlanAsync(preview.PlanId, "h-1");
        Assert.Equal(OperationStatus.Conflict, conflict.Status);
        Assert.Equal(-6, await ValueAsync(engine, setRef));

        // Changed after the apply: restore leaves it alone.
        var second = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 4);
        Assert.Equal(OperationStatus.Applied, (await engine.ApplyPlanAsync(second.PlanId, "h-2")).Status);
        SetGain(6);
        Assert.Equal("modified", (await engine.GetOperationAsync("h-2")).CurrentState);
        Assert.Equal(ErrorCodes.Conflict, (await Fails(() => engine.RestoreOperationAsync("h-2"))).Code);
        Assert.Equal(6, await ValueAsync(engine, setRef));
    }

    [Fact]
    public async Task A_failed_or_unconfirmed_parameter_write_is_settled_by_reading_back()
    {
        var (engine, adapter) = Open();
        var setRef = (await engine.MapSetAsync()).SetRef;
        var preview = await engine.PreviewParameterChangeAsync(setRef, Eq, Gain, 4);

        adapter.BeforeWrite = _ => throw new IOException("injected: connection lost");
        var failed = await engine.ApplyPlanAsync(preview.PlanId, "f-1");
        Assert.Equal(OperationStatus.Failed, failed.Status);
        Assert.Equal(-3, failed.Parameter!.Current);
        adapter.BeforeWrite = null;

        adapter.AfterWrite = _ => throw new IOException("injected: reply lost");
        var applied = await engine.ApplyPlanAsync(preview.PlanId, "f-2");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        Assert.Contains("after the write had already taken effect", applied.Message);
        adapter.AfterWrite = null;

        // The set is closed: the outcome cannot be verified, and the recorded status is kept.
        adapter.Reopen();
        var later = await engine.GetOperationAsync("f-2");
        Assert.Equal(OperationStatus.Applied, later.Status);
        Assert.Equal("unverified", later.CurrentState);
        Assert.False(later.RestoreAvailable);
    }

    private static FixtureDevice Find(FixtureFile set, string id)
    {
        static IEnumerable<FixtureDevice> All(IEnumerable<FixtureDevice> devices) =>
            devices.SelectMany(d => new[] { d }.Concat(All(d.Chains.SelectMany(c => c.Devices))));
        return All(set.Tracks.SelectMany(t => t.DeviceChain)).Single(d => d.Id == id);
    }
}
