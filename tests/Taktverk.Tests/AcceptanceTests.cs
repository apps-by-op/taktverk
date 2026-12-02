using Taktverk.Core;

namespace Taktverk.Tests;

/// <summary>Acceptance cases A–G and I against the synthetic fixtures. Case H is in McpStdioTests.</summary>
public sealed class AcceptanceTests : IDisposable
{
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"taktverk-test-{Guid.NewGuid():N}.db");
    private readonly List<Journal> _journals = [];

    private static readonly RecipeRequest PromptRecipe = new(GhostNotesRecipe.Name,
        Placements: [new Placement(4, 3.5, 45), new Placement(4, 4.5, 55)]);

    private TaktverkEngine Engine(FixtureAdapter adapter)
    {
        var journal = new Journal(_journalPath);
        _journals.Add(journal);
        return new TaktverkEngine(adapter, journal);
    }

    public void Dispose()
    {
        foreach (var journal in _journals) journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_journalPath);
    }

    /// <summary>Finds the source the way a client would: by track, not by the ambiguous clip name.</summary>
    private static async Task<(string SetRef, string ClipRef, string SlotRef)> LocateAsync(TaktverkEngine engine, string trackName = "Drums A")
    {
        var set = await engine.InspectSetAsync();
        var track = set.Tracks!.Single(t => t.Name == trackName);
        var slots = await engine.InspectSetAsync("slots", track.TrackRef);
        return (set.SetRef, track.Clips.Single().ClipRef, slots.Slots!.Single(s => s.Scene == 2).SlotRef);
    }

    private static async Task<PreviewResponse> PreviewAsync(TaktverkEngine engine, RecipeRequest? recipe = null, long? seed = null, string trackName = "Drums A")
    {
        var (setRef, clipRef, slotRef) = await LocateAsync(engine, trackName);
        return await engine.PreviewVariationAsync(setRef, clipRef, slotRef, recipe ?? PromptRecipe, seed);
    }

    [Fact]
    public async Task A_Reading_and_preview_identify_the_right_clip_and_write_nothing()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);

        var set = await engine.InspectSetAsync();
        Assert.Equal(145, set.Tempo);
        Assert.Equal("4/4", set.TimeSignature);
        var percs = set.Tracks!.SelectMany(t => t.Clips).Where(c => c.Name == "Perc").ToList();
        Assert.Equal(2, percs.Count);
        Assert.NotEqual(percs[0].ClipRef, percs[1].ClipRef);

        var (setRef, clipRef, slotRef) = await LocateAsync(engine);
        var clip = await engine.InspectClipAsync(setRef, clipRef);
        Assert.Equal("Drums A", clip.TrackName);
        Assert.Equal(16, clip.NoteCount);
        Assert.All(clip.Notes!, n => Assert.Equal(42, n.Pitch));

        var first = await engine.PreviewVariationAsync(setRef, clipRef, slotRef, PromptRecipe);
        var second = await engine.PreviewVariationAsync(setRef, clipRef, slotRef, PromptRecipe);
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal(first.PlanId, second.PlanId);
        Assert.Equal(first.Diff.Added, second.Diff.Added);
        Assert.Equal([14.5, 15.5], first.Diff.Added.Select(n => n.Start));
        Assert.Equal([(4, 3.5), (4, 4.5)], first.Diff.Added.Select(n => (n.Bar, n.Beat)));
        Assert.Equal(2, first.Target.Scene);
        Assert.Equal("Drums A", first.Target.TrackName);
        Assert.Equal(0, first.LiveWrites);
    }

    [Fact]
    public async Task B_Apply_creates_an_18_note_copy_and_leaves_everything_else_alone()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var original = await adapter.ReadClipAsync(0, 0);
        var other = await adapter.ReadClipAsync(1, 0);

        var plan = await PreviewAsync(engine);
        var result = await engine.ApplyPlanAsync(plan.PlanId, "req-b");

        Assert.Equal(OperationStatus.Applied, result.Status);
        Assert.True(result.RestoreAvailable);
        var copy = (await adapter.ReadClipAsync(0, 1))!;
        Assert.Equal(18, copy.Notes.Count);
        var added = copy.Notes.Where(n => n.Start is 14.5 or 15.5).OrderBy(n => n.Start).ToList();
        Assert.Equal([new Note(42, 14.5, 0.25, 45), new Note(42, 15.5, 0.25, 55)], added);
        Assert.Equal(Fingerprint.Of(original!), Fingerprint.Of((await adapter.ReadClipAsync(0, 0))!));
        Assert.Equal(Fingerprint.Of(other!), Fingerprint.Of((await adapter.ReadClipAsync(1, 0))!));
        Assert.Null(await adapter.ReadClipAsync(1, 1));
        Assert.Equal(2, adapter.WriteCount);

        var inspected = await engine.InspectClipAsync(plan.SetRef, result.CreatedClipRef!);
        Assert.Equal(plan.Expected.Fingerprint, inspected.Fingerprint);
        Assert.Equal(2, inspected.Scene);
    }

    [Fact]
    public async Task C_Repeating_a_request_id_never_writes_twice_even_after_a_restart()
    {
        var statePath = Path.Combine(Path.GetTempPath(), $"taktverk-state-{Guid.NewGuid():N}.json");
        try
        {
            var adapter = FixtureAdapter.Load(Fixtures.PathOf("acceptance-perc.json"), statePath);
            var engine = Engine(adapter);
            var plan = await PreviewAsync(engine);
            var first = await engine.ApplyPlanAsync(plan.PlanId, "req-c");
            var second = await engine.ApplyPlanAsync(plan.PlanId, "req-c");
            Assert.Equal(OperationStatus.Applied, first.Status);
            Assert.False(first.Replayed);
            Assert.Equal(OperationStatus.Applied, second.Status);
            Assert.True(second.Replayed);
            Assert.Equal(2, adapter.WriteCount);

            // Restart: new adapter process state from disk, new engine, same journal file.
            var restartedAdapter = FixtureAdapter.Load(Fixtures.PathOf("acceptance-perc.json"), statePath);
            var third = await Engine(restartedAdapter).ApplyPlanAsync(plan.PlanId, "req-c");
            Assert.Equal(OperationStatus.Applied, third.Status);
            Assert.True(third.Replayed);
            Assert.Equal("matches_receipt", third.CurrentState);
            Assert.Equal(0, restartedAdapter.WriteCount);
            Assert.Equal(18, (await restartedAdapter.ReadClipAsync(0, 1))!.Notes.Count);
        }
        finally { File.Delete(statePath); }
    }

    [Fact]
    public async Task C_A_request_id_cannot_be_reused_for_another_plan()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var (setRef, clipRef, slotRef) = await LocateAsync(engine);
        var planA = await engine.PreviewVariationAsync(setRef, clipRef, slotRef, PromptRecipe);
        var planB = await engine.PreviewVariationAsync(setRef, clipRef, slotRef,
            new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 2.5, 50)]));
        Assert.NotEqual(planA.PlanId, planB.PlanId);
        await engine.ApplyPlanAsync(planA.PlanId, "req-shared");

        var ex = await Assert.ThrowsAsync<TaktverkException>(() => engine.ApplyPlanAsync(planB.PlanId, "req-shared"));
        Assert.Equal(ErrorCodes.RequestIdReused, ex.Code);
        Assert.Equal(2, adapter.WriteCount);
    }

    [Fact]
    public async Task D_A_stale_plan_conflicts_before_the_first_write()
    {
        // Target slot filled by hand.
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        adapter.Edit(s => s.Tracks[0].Slots[1] = new FixtureClip { Id = "byHand", Name = "My idea", Notes = [new Note(50, 0, 1, 100)] });
        var filled = await engine.ApplyPlanAsync(plan.PlanId, "req-d1");
        Assert.Equal(OperationStatus.Conflict, filled.Status);
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal("My idea", (await adapter.ReadClipAsync(0, 1))!.Name);

        // Source edited.
        adapter = Fixtures.Load("acceptance-perc.json");
        engine = Engine(adapter);
        plan = await PreviewAsync(engine);
        adapter.Edit(s => s.Tracks[0].Slots[0]!.Notes.RemoveAt(3));
        var edited = await engine.ApplyPlanAsync(plan.PlanId, "req-d2");
        Assert.Equal(OperationStatus.Conflict, edited.Status);
        Assert.Equal(0, adapter.WriteCount);
        Assert.Equal(15, (await adapter.ReadClipAsync(0, 0))!.Notes.Count);
        Assert.Null(await adapter.ReadClipAsync(0, 1));

        // Set closed and reopened.
        adapter = Fixtures.Load("acceptance-perc.json");
        engine = Engine(adapter);
        plan = await PreviewAsync(engine);
        adapter.Reopen();
        var reopened = await engine.ApplyPlanAsync(plan.PlanId, "req-d3");
        Assert.Equal(OperationStatus.Conflict, reopened.Status);
        Assert.Contains(ErrorCodes.SetChanged, reopened.Message);
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task E_Failure_between_copy_and_notes_is_reported_as_partial_and_can_be_restored()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        adapter.BeforeWrite = capability => { if (capability == Capability.WriteNotes) throw new IOException("injected: connection lost"); };

        var result = await engine.ApplyPlanAsync(plan.PlanId, "req-e1");
        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.True(result.RestoreAvailable);
        Assert.Equal(["done", "failed"], result.Steps.Select(s => s.Status));
        Assert.Contains("injected", result.Message);
        Assert.Equal(16, (await adapter.ReadClipAsync(0, 1))!.Notes.Count);

        // Same id again: no blind retry.
        adapter.BeforeWrite = null;
        var again = await engine.ApplyPlanAsync(plan.PlanId, "req-e1");
        Assert.Equal(OperationStatus.Partial, again.Status);
        Assert.True(again.Replayed);
        Assert.Equal(1, adapter.WriteCount);

        var restored = await engine.RestoreOperationAsync("req-e1");
        Assert.Equal(OperationStatus.Restored, restored.Status);
        Assert.Null(await adapter.ReadClipAsync(0, 1));
    }

    [Fact]
    public async Task E_A_lost_reply_after_the_write_is_verified_as_applied()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        adapter.AfterWrite = capability => { if (capability == Capability.WriteNotes) throw new IOException("injected: reply lost"); };

        var result = await engine.ApplyPlanAsync(plan.PlanId, "req-e2");
        Assert.Equal(OperationStatus.Applied, result.Status);
        Assert.Equal("matches_receipt", result.CurrentState);
        Assert.Equal(18, (await adapter.ReadClipAsync(0, 1))!.Notes.Count);
        Assert.Equal(2, adapter.WriteCount);
    }

    [Fact]
    public async Task E_A_crash_mid_apply_is_reconciled_after_restart_without_retrying()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var plan = await PreviewAsync(Engine(adapter));
        // The process dies after the copy: nothing gets to update the journal.
        adapter.AfterWrite = capability => { if (capability == Capability.DuplicateClip) throw new OperationCanceledException("injected: process killed"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Engine(adapter).ApplyPlanAsync(plan.PlanId, "req-e3"));
        adapter.AfterWrite = null;

        var restarted = Engine(adapter);
        var status = await restarted.GetOperationAsync("req-e3");
        Assert.Equal(OperationStatus.Partial, status.Status);
        Assert.True(status.RestoreAvailable);

        var retry = await restarted.ApplyPlanAsync(plan.PlanId, "req-e3");
        Assert.Equal(OperationStatus.Partial, retry.Status);
        Assert.Equal(1, adapter.WriteCount);
    }

    [Fact]
    public async Task E_When_live_cannot_be_read_the_outcome_stays_unknown_until_it_can()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        adapter.AfterWrite = capability =>
        {
            if (capability != Capability.WriteNotes) return;
            adapter.BeforeRead = () => throw new IOException("injected: Live not answering");
            throw new IOException("injected: timeout");
        };

        var result = await engine.ApplyPlanAsync(plan.PlanId, "req-e4");
        Assert.Equal(OperationStatus.Unknown, result.Status);
        Assert.False(result.RestoreAvailable);

        adapter.AfterWrite = null;
        adapter.BeforeRead = null;
        var later = await engine.GetOperationAsync("req-e4");
        Assert.Equal(OperationStatus.Applied, later.Status);
        Assert.Equal(2, adapter.WriteCount);
    }

    [Fact]
    public async Task F_Restore_deletes_an_untouched_copy_but_refuses_an_edited_one()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        await engine.ApplyPlanAsync(plan.PlanId, "req-f1");
        var restored = await engine.RestoreOperationAsync("req-f1");
        Assert.Equal(OperationStatus.Restored, restored.Status);
        Assert.Null(await adapter.ReadClipAsync(0, 1));
        Assert.Equal(16, (await adapter.ReadClipAsync(0, 0))!.Notes.Count);

        // A new variation that the user then edits by hand.
        var plan2 = await PreviewAsync(engine);
        await engine.ApplyPlanAsync(plan2.PlanId, "req-f2");
        adapter.Edit(s => s.Tracks[0].Slots[1]!.Notes.Add(new Note(42, 13.5, 0.25, 30)));
        var status = await engine.GetOperationAsync("req-f2");
        Assert.Equal("modified", status.CurrentState);
        Assert.False(status.RestoreAvailable);
        var ex = await Assert.ThrowsAsync<TaktverkException>(() => engine.RestoreOperationAsync("req-f2"));
        Assert.Equal(ErrorCodes.Conflict, ex.Code);
        Assert.Equal(19, (await adapter.ReadClipAsync(0, 1))!.Notes.Count);
    }

    [Fact]
    public async Task F_Restore_refuses_a_renamed_copy()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        await engine.ApplyPlanAsync(plan.PlanId, "req-f3");
        adapter.Edit(s => s.Tracks[0].Slots[1]!.Name = "Perc keeper");
        var ex = await Assert.ThrowsAsync<TaktverkException>(() => engine.RestoreOperationAsync("req-f3"));
        Assert.Equal(ErrorCodes.Conflict, ex.Code);
        Assert.NotNull(await adapter.ReadClipAsync(0, 1));
    }

    [Fact]
    public async Task F_A_restore_whose_verification_read_failed_is_confirmed_later_not_misreported()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        await engine.ApplyPlanAsync(plan.PlanId, "req-f4");
        adapter.AfterWrite = capability => { if (capability == Capability.DeleteClip) adapter.BeforeRead = () => throw new IOException("injected: Live not answering"); };

        var uncertain = await engine.RestoreOperationAsync("req-f4");
        Assert.Equal(OperationStatus.Applied, uncertain.Status);
        Assert.Equal("unverified", uncertain.CurrentState);

        adapter.AfterWrite = null;
        adapter.BeforeRead = null;
        var status = await engine.GetOperationAsync("req-f4");
        Assert.Equal(OperationStatus.Applied, status.Status);
        Assert.Equal("missing", status.CurrentState);
        var confirmed = await engine.RestoreOperationAsync("req-f4");
        Assert.Equal(OperationStatus.Restored, confirmed.Status);
        Assert.Equal(3, adapter.WriteCount);
    }

    [Fact]
    public async Task E_An_unknown_request_never_adopts_a_clip_created_by_another_request()
    {
        var adapter = Fixtures.Load("acceptance-perc.json");
        var engine = Engine(adapter);
        var plan = await PreviewAsync(engine);
        adapter.BeforeWrite = _ =>
        {
            adapter.BeforeRead = () => throw new IOException("injected: Live not answering");
            throw new IOException("injected: timeout");
        };
        var first = await engine.ApplyPlanAsync(plan.PlanId, "req-a");
        Assert.Equal(OperationStatus.Unknown, first.Status);

        adapter.BeforeWrite = null;
        adapter.BeforeRead = null;
        var second = await engine.ApplyPlanAsync(plan.PlanId, "req-b2");
        Assert.Equal(OperationStatus.Applied, second.Status);

        var firstLater = await engine.GetOperationAsync("req-a");
        Assert.Equal(OperationStatus.Failed, firstLater.Status);
        Assert.False(firstLater.RestoreAvailable);
        Assert.Null(firstLater.CreatedClipRef);
        await Assert.ThrowsAsync<TaktverkException>(() => engine.RestoreOperationAsync("req-a"));
        Assert.NotNull(await adapter.ReadClipAsync(0, 1));
    }

    [Fact]
    public async Task Seeded_notes_never_overlap_each_other_and_a_shifted_loop_is_refused()
    {
        var engine = Engine(Fixtures.Load("piano-verse.json"));
        for (var seed = 0; seed < 40; seed++)
        {
            var plan = await PreviewAsync(engine, new RecipeRequest(GhostNotesRecipe.Name, Pitch: 60, Count: 4, Grid: 0.125), seed, "Piano");
            var added = plan.Diff.Added;
            Assert.Equal(4, added.Count);
            for (var i = 1; i < added.Count; i++)
                Assert.True(added[i].Start >= added[i - 1].Start + added[i - 1].Duration - 1e-9, $"seed {seed}: notes overlap");
        }

        var shifted = Fixtures.Load("acceptance-perc.json");
        shifted.Edit(s => { var clip = s.Tracks[0].Slots[0]!; clip.LoopStart = 4; clip.LoopEnd = 16; });
        var ex = await Assert.ThrowsAsync<TaktverkException>(() => PreviewAsync(Engine(shifted)));
        Assert.Equal(ErrorCodes.Unsupported, ex.Code);
        Assert.Contains(ex.Details, d => d.Contains("loop"));
    }

    [Fact]
    public async Task G_Melodic_clip_gets_two_soft_C4_on_free_eighths_with_no_drum_assumptions()
    {
        var adapter = Fixtures.Load("piano-verse.json");
        var engine = Engine(adapter);
        var original = (await adapter.ReadClipAsync(0, 0))!;
        var recipe = new RecipeRequest(GhostNotesRecipe.Name, Pitch: 60, Count: 2, Grid: 0.5);

        var plan = await PreviewAsync(engine, recipe, seed: 7, trackName: "Piano");
        var same = await PreviewAsync(engine, recipe, seed: 7, trackName: "Piano");
        Assert.Equal(plan.PlanId, same.PlanId);
        Assert.Equal("C4", plan.Recipe.PitchName);
        Assert.True(plan.Recipe.SeedDecidedNotes);

        var result = await engine.ApplyPlanAsync(plan.PlanId, "req-g");
        Assert.Equal(OperationStatus.Applied, result.Status);
        var copy = (await adapter.ReadClipAsync(0, 1))!;
        var added = copy.Notes.Except(original.Notes).ToList();
        Assert.Equal(2, added.Count);
        Assert.All(added, n =>
        {
            Assert.Equal(60, n.Pitch);
            Assert.InRange(n.Velocity, 40, 60);
            Assert.InRange(n.Start, 12.5, 15.5);
            Assert.Equal(0.0, n.Start % 0.5);
            Assert.DoesNotContain(original.Notes, o => o.Pitch == 60 && o.Start < n.Start + n.Duration && n.Start < o.Start + o.Duration);
        });
        Assert.Equal(82, (await engine.InspectSetAsync()).Tempo);
        Assert.Equal(Fingerprint.Of(original), Fingerprint.Of((await adapter.ReadClipAsync(0, 0))!));
    }

    [Fact]
    public async Task I_Unsupported_meter_and_missing_capability_are_reported_with_zero_writes()
    {
        var adapter = Fixtures.Load("waltz-no-duplicate.json");
        var engine = Engine(adapter);

        var set = await engine.InspectSetAsync();
        Assert.Equal("3/4", set.TimeSignature);
        var capabilities = await engine.GetCapabilitiesAsync();
        Assert.DoesNotContain(Capability.DuplicateClip, capabilities.Adapter.Capabilities);

        var ex = await Assert.ThrowsAsync<TaktverkException>(() => PreviewAsync(engine, trackName: "Keys"));
        Assert.Equal(ErrorCodes.Unsupported, ex.Code);
        Assert.Contains(ex.Details, d => d.Contains("3/4"));
        Assert.Contains(ex.Details, d => d.Contains("duplicate_clip"));
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task Large_sets_are_paged_and_stale_references_are_rejected()
    {
        var fixture = new FixtureFile
        {
            Name = "large", Scenes = [.. Enumerable.Range(0, 40).Select(i => new FixtureScene { Id = $"s{i}", Name = $"{i + 1}" })],
            Tracks = [.. Enumerable.Range(0, 300).Select(i => new FixtureTrack
            {
                Id = $"t{i}", Name = "Perc",
                Slots = [.. Enumerable.Range(0, 40).Select(s => (FixtureClip?)new FixtureClip { Id = $"c{i}-{s}", Name = "Perc" })],
            })],
        };
        var adapter = new FixtureAdapter(fixture);
        var engine = Engine(adapter);

        var page = await engine.InspectSetAsync();
        Assert.Equal(300, page.TrackCount);
        Assert.Equal(20, page.Tracks!.Count);
        Assert.Equal("20", page.NextCursor);
        Assert.All(page.Tracks, t => { Assert.Equal(8, t.Clips.Count); Assert.Equal(32, t.ClipsOmitted); });
        var last = await engine.InspectSetAsync(cursor: "280", limit: 100);
        Assert.Equal(20, last.Tracks!.Count);
        Assert.Null(last.NextCursor);

        var clipRef = page.Tracks[0].Clips[0].ClipRef;
        adapter.Edit(s => s.Tracks[0].Slots[0] = null);
        var stale = await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectClipAsync(page.SetRef, clipRef));
        Assert.Equal(ErrorCodes.StaleReference, stale.Code);

        adapter.Reopen();
        var changed = await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectClipAsync(page.SetRef, page.Tracks[1].Clips[0].ClipRef));
        Assert.Equal(ErrorCodes.SetChanged, changed.Code);
    }

    [Fact]
    public async Task Recipe_rejects_collisions_and_unused_pitches()
    {
        var engine = Engine(Fixtures.Load("acceptance-perc.json"));
        var collision = await Assert.ThrowsAsync<TaktverkException>(() =>
            PreviewAsync(engine, new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 3, 45)])));
        Assert.Equal(ErrorCodes.InvalidRecipe, collision.Code);
        Assert.Contains(collision.Details, d => d.Contains("collides"));

        var unused = await Assert.ThrowsAsync<TaktverkException>(() =>
            PreviewAsync(engine, new RecipeRequest(GhostNotesRecipe.Name, Pitch: 36, Placements: [new Placement(4, 3.5, 45)])));
        Assert.Equal(ErrorCodes.InvalidRecipe, unused.Code);
    }
}

internal static class Fixtures
{
    public static string Root { get; } = FindRoot();

    public static string PathOf(string name) => Path.Combine(Root, "fixtures", name);

    public static FixtureAdapter Load(string name) => FixtureAdapter.Load(PathOf(name));

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Taktverk.slnx"))) folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("Could not find the repository root (Taktverk.slnx).");
    }
}
