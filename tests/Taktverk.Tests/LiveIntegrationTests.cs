using System.Diagnostics;
using Taktverk.Core;
using Xunit.Abstractions;

namespace Taktverk.Tests;

/// <summary>Runs only when TAKTVERK_LIVE=1: needs Ableton Live running with the AbletonMCP control surface.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(bool writes = false)
    {
        if (Environment.GetEnvironmentVariable("TAKTVERK_LIVE") != "1")
            Skip = "Needs a running Ableton Live. Set TAKTVERK_LIVE=1 to run.";
        else if (writes && Environment.GetEnvironmentVariable("TAKTVERK_LIVE_WRITE") != "1")
            Skip = "Writes to the open set. Open the acceptance test set (never a music project) and set TAKTVERK_LIVE_WRITE=1.";
    }
}

/// <summary>Integration tests against a real Live. Excluded from CI by the "Category=Live" trait and skipped
/// unless the environment opts in. The write test refuses to run on anything but the acceptance test set
/// described in docs/live-test-set.md.</summary>
[Trait("Category", "Live")]
public sealed class LiveIntegrationTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Live_read_only_map_and_device_parameters()
    {
        using var adapter = new AbletonMcpBridgeAdapter();
        using var journal = new Journal(":memory:");
        var engine = new TaktverkEngine(adapter, journal);
        var clock = Stopwatch.StartNew();

        var map = await engine.MapSetAsync();
        output.WriteLine($"Map: {map.TrackCount} tracks, {map.Locators.Count} locators, {map.ProposedSections.Count} proposed sections, arrangement ends at bar {map.ArrangementEnd.Bar}");
        static IEnumerable<DeviceView> Flatten(IEnumerable<DeviceView> devices) =>
            devices.SelectMany(d => new[] { d }.Concat(Flatten((d.Chains ?? []).SelectMany(c => c.Devices))));
        foreach (var t in map.Tracks)
            output.WriteLine($"  {t.Position} '{t.Name}' ({t.Kind}){(t.GroupName is null ? "" : $" in '{t.GroupName}'")}: {t.ArrangementClipCount} arrangement clips, {Flatten(t.Devices).Count()} devices");

        Assert.Equal("master", map.Tracks[^1].Kind);
        Assert.Equal((await engine.InspectSetAsync()).SetRef, map.SetRef);
        var devices = map.Tracks.SelectMany(t => Flatten(t.Devices)).ToList();
        Assert.Equal(devices.Count, devices.Select(d => d.DeviceRef).Distinct().Count());

        // Ids are stable between reads, and a device's parameters can be read by reference.
        var again = await engine.MapSetAsync();
        Assert.Equal(devices.Select(d => d.DeviceRef), again.Tracks.SelectMany(t => Flatten(t.Devices)).Select(d => d.DeviceRef));
        if (devices.Count > 0)
        {
            var device = await engine.InspectDeviceAsync(map.SetRef, devices[0].DeviceRef, limit: 8);
            output.WriteLine($"Device '{device.Name}' ({string.Join(" > ", device.Path)}): {device.ParameterCount} parameters; "
                + string.Join(", ", device.Parameters.Select(p => $"{p.Name}={p.Display ?? p.Value.ToString()}")));
            Assert.True(device.ParameterCount > 0);
            Assert.All(device.Parameters, p => Assert.InRange(p.Value, p.Min, p.Max));
        }
        output.WriteLine($"Elapsed: {clock.ElapsedMilliseconds} ms");
    }

    [LiveFact]
    public async Task Live_read_only_inventory()
    {
        using var adapter = new AbletonMcpBridgeAdapter();
        using var journal = new Journal(":memory:");
        var engine = new TaktverkEngine(adapter, journal);
        var clock = Stopwatch.StartNew();

        var capabilities = await engine.GetCapabilitiesAsync();
        output.WriteLine("Versions: " + string.Join(", ", capabilities.Adapter.Versions.Select(v => $"{v.Key}={v.Value}")));
        Assert.DoesNotContain(capabilities.Adapter.Limitations, l => l.StartsWith("Not connected"));

        var set = await engine.InspectSetAsync();
        output.WriteLine($"Set '{set.Name}': {set.Tempo} BPM, {set.TimeSignature}, {set.TrackCount} tracks, {set.SceneCount} scenes");
        foreach (var t in set.Tracks!)
            output.WriteLine($"  Track {t.Position} '{t.Name}' ({t.Kind}): " + (t.Clips.Count == 0 ? "no clips"
                : string.Join("; ", t.Clips.Select(c => $"scene {c.Scene} '{c.Name}' {c.LengthBeats} beats"))));
        var clip = set.Tracks!.SelectMany(t => t.Clips).FirstOrDefault(c => c.IsMidi);
        if (clip is not null)
        {
            var first = await engine.InspectClipAsync(set.SetRef, clip.ClipRef);
            var again = await engine.InspectClipAsync(set.SetRef, clip.ClipRef);
            output.WriteLine($"Clip '{first.Name}' on '{first.TrackName}': {first.NoteCount} notes, {first.LengthBeats} beats, fingerprint {first.Fingerprint}");
            Assert.Equal(first.Fingerprint, again.Fingerprint);
        }
        // Ids must be stable between reads, or references would go stale immediately.
        var second = await engine.InspectSetAsync();
        Assert.Equal(set.SetRef, second.SetRef);
        Assert.Equal(set.Tracks!.Select(t => t.TrackRef), second.Tracks!.Select(t => t.TrackRef));
        Assert.Equal(set.Tracks!.SelectMany(t => t.Clips).Select(c => c.ClipRef), second.Tracks!.SelectMany(t => t.Clips).Select(c => c.ClipRef));
        output.WriteLine($"Elapsed for 4–6 engine calls: {clock.ElapsedMilliseconds} ms");
    }

    [LiveFact(writes: true)]
    public async Task Live_acceptance_A_B_C_D_F_on_the_test_set()
    {
        using var adapter = new AbletonMcpBridgeAdapter();
        using var journal = new Journal(":memory:");
        var engine = new TaktverkEngine(adapter, journal);

        var set = await engine.InspectSetAsync();
        var percTracks = set.Tracks!.Where(t => t.Clips.Any(c => c.Name == "Perc" && c.Scene == 1)).ToList();
        Assert.True(set.Tempo == 145 && set.TimeSignature == "4/4" && set.TrackCount <= 4 && percTracks.Count == 2,
            "This does not look like the acceptance test set (145 BPM, 4/4, two tracks with a clip named 'Perc' in scene 1). Refusing to write.");
        var track = percTracks[0];
        var source = track.Clips.Single(c => c.Scene == 1);
        var target = (await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.Scene == 2);
        if (target.Clip is not null && Environment.GetEnvironmentVariable("TAKTVERK_LIVE_CLEAN") == "1")
        {
            // Remove a variation left by an earlier TAKTVERK_LIVE_KEEP run, but only if it is exactly that variation.
            var left = await engine.InspectClipAsync(set.SetRef, target.Clip.ClipRef);
            Assert.True(left.NoteCount == 18 && left.Notes!.Count(n => n.Pitch == 42 && n.Start is 14.5 or 15.5 && n.Velocity is 45 or 55) == 2,
                "Scene 2 holds something other than an untouched test variation. Refusing to delete it.");
            await adapter.DeleteClipAsync(track.Position - 1, 1);
            output.WriteLine("Removed the variation left by an earlier run.");
            target = (await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.Scene == 2);
        }
        Assert.True(target.Clip is null, "Scene 2 on the first track must be empty before the test.");
        var before = await engine.InspectClipAsync(set.SetRef, source.ClipRef);
        Assert.Equal(16, before.NoteCount);
        var otherBefore = await engine.InspectClipAsync(set.SetRef, percTracks[1].Clips.Single(c => c.Scene == 1).ClipRef);

        // A
        var recipe = new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 3.5, 45), new Placement(4, 4.5, 55)]);
        var plan = await engine.PreviewVariationAsync(set.SetRef, source.ClipRef, target.SlotRef, recipe);
        var planAgain = await engine.PreviewVariationAsync(set.SetRef, source.ClipRef, target.SlotRef, recipe);
        Assert.Equal(plan.PlanId, planAgain.PlanId);
        Assert.Null((await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.Scene == 2).Clip);

        // A second plan made while the slot is still empty; it goes stale once the first is applied (case D).
        var stalePlan = await engine.PreviewVariationAsync(set.SetRef, source.ClipRef, target.SlotRef,
            new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 2.5, 50)]));

        // B
        var requestId = "live-" + Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var applied = await engine.ApplyPlanAsync(plan.PlanId, requestId);
        output.WriteLine($"apply_plan: {applied.Status} in {clock.ElapsedMilliseconds} ms — {applied.Message}");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        var copy = await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!);
        Assert.Equal(18, copy.NoteCount);
        Assert.Equal([(14.5, 45.0), (15.5, 55.0)], copy.Notes!.Where(n => n.Start is 14.5 or 15.5).Select(n => (n.Start, n.Velocity)));
        Assert.Equal(before.Fingerprint, (await engine.InspectClipAsync(set.SetRef, source.ClipRef)).Fingerprint);
        Assert.Equal(otherBefore.Fingerprint, (await engine.InspectClipAsync(set.SetRef, otherBefore.ClipRef)).Fingerprint);

        // C
        var repeated = await engine.ApplyPlanAsync(plan.PlanId, requestId);
        Assert.True(repeated.Replayed);
        Assert.Equal(18, (await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!)).NoteCount);

        // D: the stale plan conflicts before any write, and the occupant is untouched.
        var conflict = await engine.ApplyPlanAsync(stalePlan.PlanId, "live-stale-" + Guid.NewGuid().ToString("N"));
        output.WriteLine($"stale plan: {conflict.Status} — {conflict.Message}");
        Assert.Equal(OperationStatus.Conflict, conflict.Status);
        Assert.Equal(copy.Fingerprint, (await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!)).Fingerprint);

        // The adapter's own guard: a duplicate aimed at the occupied slot is refused inside Live and changes nothing.
        var refused = await Assert.ThrowsAsync<IOException>(() => adapter.DuplicateClipAsync(track.Position - 1, 0, 1));
        output.WriteLine($"guarded duplicate onto occupied slot: {refused.Message}");
        var afterGuard = await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!);
        Assert.Equal(copy.Fingerprint, afterGuard.Fingerprint);
        Assert.Equal(before.Fingerprint, (await engine.InspectClipAsync(set.SetRef, source.ClipRef)).Fingerprint);

        // F (restore half; the listening half is manual). Set TAKTVERK_LIVE_KEEP=1 to leave the variation for listening.
        if (Environment.GetEnvironmentVariable("TAKTVERK_LIVE_KEEP") == "1")
        {
            output.WriteLine("Variation left in scene 2 for listening. Delete it by hand afterwards.");
            return;
        }
        var restored = await engine.RestoreOperationAsync(requestId);
        Assert.Equal(OperationStatus.Restored, restored.Status);
        Assert.Null((await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.Scene == 2).Clip);
    }

    /// <summary>Stage 4 on the test set: a four-bar transition from the Arrangement into an empty Session slot,
    /// and one parameter change, each applied, read back and restored.</summary>
    [LiveFact(writes: true)]
    public async Task Live_transition_and_parameter_change_on_the_test_set()
    {
        using var adapter = new AbletonMcpBridgeAdapter();
        using var journal = new Journal(":memory:");
        var engine = new TaktverkEngine(adapter, journal);

        var set = await engine.InspectSetAsync();
        var percTracks = set.Tracks!.Where(t => t.Clips.Any(c => c.Name == "Perc" && c.Scene == 1)).ToList();
        Assert.True(set.Tempo == 145 && set.TimeSignature == "4/4" && set.TrackCount <= 4 && percTracks.Count == 2,
            "This does not look like the acceptance test set (145 BPM, 4/4, two tracks with a clip named 'Perc' in scene 1). Refusing to write.");
        var track = percTracks[1];
        var target = (await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.First(s => s.Clip is null);
        var map = await engine.MapSetAsync(includeDevices: true);
        var arrangement = map.Tracks.Single(t => t.TrackRef == track.TrackRef).ArrangementClips;
        Assert.True(arrangement.Count > 0 && arrangement[0].Start.Beats == 0 && arrangement[0].End.Beats >= 16,
            "The second Perc track needs an Arrangement MIDI clip covering bars 1-4.");

        // Transition: preview writes nothing, apply creates the clip, restore removes it.
        var preview = await engine.PreviewTransitionAsync(set.SetRef, track.TrackRef, target.SlotRef, 5, new TransitionRequest("thin_out", 4));
        output.WriteLine($"transition preview: {preview.Diff.Summary} removed per bar [{string.Join(", ", preview.Diff.RemovedPerBar)}]");
        Assert.Null((await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.SlotRef == target.SlotRef).Clip);
        var requestId = "live-t-" + Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var applied = await engine.ApplyPlanAsync(preview.PlanId, requestId);
        output.WriteLine($"apply transition: {applied.Status} in {clock.ElapsedMilliseconds} ms - {applied.Message}");
        Assert.Equal(OperationStatus.Applied, applied.Status);
        var clip = await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!);
        Assert.Equal(preview.Expected.Fingerprint, clip.Fingerprint);
        Assert.Equal(preview.Diff.NoteCountAfter, clip.NoteCount);
        Assert.True((await engine.ApplyPlanAsync(preview.PlanId, requestId)).Replayed);

        // The same transition as build_up cannot land on the now occupied slot.
        var occupied = await Assert.ThrowsAsync<TaktverkException>(() =>
            engine.PreviewTransitionAsync(set.SetRef, track.TrackRef, target.SlotRef, 5, new TransitionRequest("build_up", 4)));
        Assert.Equal(ErrorCodes.TargetOccupied, occupied.Code);
        var refused = await Assert.ThrowsAsync<IOException>(() => adapter.CreateClipAsync(track.Position - 1, target.Scene - 1, 16, "must not exist"));
        output.WriteLine($"guarded create onto occupied slot: {refused.Message}");
        Assert.Equal(clip.Fingerprint, (await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!)).Fingerprint);

        if (Environment.GetEnvironmentVariable("TAKTVERK_LIVE_KEEP") == "1")
            output.WriteLine($"Transition left in scene {target.Scene} for listening. Delete it by hand afterwards.");
        else
        {
            Assert.Equal(OperationStatus.Restored, (await engine.RestoreOperationAsync(requestId)).Status);
            Assert.Null((await engine.InspectSetAsync("slots", track.TrackRef)).Slots!.Single(s => s.SlotRef == target.SlotRef).Clip);
        }

        // Parameter: the first continuous, enabled, unautomated parameter found on any device.
        static IEnumerable<DeviceView> Flatten(IEnumerable<DeviceView> devices) =>
            devices.SelectMany(d => new[] { d }.Concat(Flatten((d.Chains ?? []).SelectMany(c => c.Devices))));
        (DeviceView Device, ParameterView Parameter)? pick = null;
        foreach (var device in map.Tracks.SelectMany(t => Flatten(t.Devices)).Take(12))
        {
            var parameters = (await engine.InspectDeviceAsync(set.SetRef, device.DeviceRef, limit: 64)).Parameters;
            if (parameters.FirstOrDefault(p => !p.IsQuantized && p.IsEnabled && p.Automation == "none" && p.Max > p.Min) is { } found)
            {
                pick = (device, found);
                break;
            }
        }
        Assert.True(pick is not null, "No changeable parameter found on the first devices of the test set.");
        var (chosen, parameter) = pick!.Value;
        var range = parameter.Max - parameter.Min;
        var value = parameter.Value > parameter.Min + range / 2 ? parameter.Value - range * 0.1 : parameter.Value + range * 0.1;

        var change = await engine.PreviewParameterChangeAsync(set.SetRef, chosen.DeviceRef, parameter.ParameterRef, value);
        output.WriteLine($"parameter preview: {change.Diff.Summary}");
        var parameterRequest = "live-p-" + Guid.NewGuid().ToString("N");
        clock.Restart();
        var set1 = await engine.ApplyPlanAsync(change.PlanId, parameterRequest);
        output.WriteLine($"apply parameter: {set1.Status} in {clock.ElapsedMilliseconds} ms - {set1.Message}");
        Assert.Equal(OperationStatus.Applied, set1.Status);
        Assert.Equal(value, set1.Parameter!.Current!.Value, 3);
        Assert.Equal(change.Diff.AfterDisplay, set1.Parameter.CurrentDisplay);
        Assert.True((await engine.ApplyPlanAsync(change.PlanId, parameterRequest)).Replayed);

        var back = await engine.RestoreOperationAsync(parameterRequest);
        output.WriteLine($"restore parameter: {back.Status} - {back.Message}");
        Assert.Equal(OperationStatus.Restored, back.Status);
        Assert.Equal(parameter.Value, back.Parameter!.Current!.Value, 3);
    }
}
