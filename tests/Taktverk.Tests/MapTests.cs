using Taktverk.Core;

namespace Taktverk.Tests;

/// <summary>Stage 4, first delivery: a read-only map of a set and its devices.</summary>
public sealed class MapTests : IDisposable
{
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"taktverk-map-{Guid.NewGuid():N}.db");
    private readonly List<Journal> _journals = [];

    private (TaktverkEngine Engine, FixtureAdapter Adapter) Open(string fixture = "arrangement-map.json")
    {
        var adapter = Fixtures.Load(fixture);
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

    private static IEnumerable<DeviceView> Flatten(IEnumerable<DeviceView> devices) =>
        devices.SelectMany(d => new[] { d }.Concat(Flatten((d.Chains ?? []).SelectMany(c => c.Devices))));

    [Fact]
    public async Task The_map_keeps_locators_apart_from_proposed_sections()
    {
        var (engine, adapter) = Open();
        var map = await engine.MapSetAsync();

        // Locators are the producer's own, in timeline order, with bar positions.
        Assert.Equal(["Intro", "Drop", "Break"], map.Locators.Select(l => l.Name));
        Assert.Equal([1, 5, 9], map.Locators.Select(l => l.At.Bar));
        Assert.All(map.Locators, l => Assert.Equal("locator", l.Source));
        Assert.Equal(8.0, map.Locators[1].At.Seconds);

        // Sections come from clip boundaries, are marked as derived, and ignore the muted clip.
        Assert.All(map.ProposedSections, s => Assert.Equal("derived", s.Source));
        Assert.Equal([(1, 4.0), (5, 4.0), (9, 4.0), (13, 4.0)], map.ProposedSections.Select(s => (s.Start.Bar, s.Bars)));
        Assert.Equal(["Kick"], map.ProposedSections[0].ActiveTracks);
        Assert.Equal(["Kick", "Hats", "Bass"], map.ProposedSections[1].ActiveTracks);
        Assert.Equal(["Bass"], map.ProposedSections[2].ActiveTracks);
        Assert.Equal((64.0, 17, 32.0), (map.ArrangementEnd.Beats, map.ArrangementEnd.Bar, map.ArrangementEnd.Seconds));
        Assert.Contains(map.Notes, n => n.Contains("suggestion"));
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task The_map_shows_groups_arrangement_clips_returns_and_master()
    {
        var (engine, _) = Open();
        var map = await engine.MapSetAsync();

        Assert.Equal(["Drums", "Kick", "Hats", "Bass", "A-Reverb", "Main"], map.Tracks.Select(t => t.Name));
        Assert.Equal(["group", "midi", "midi", "midi", "return", "master"], map.Tracks.Select(t => t.Kind));
        var group = map.Tracks[0];
        Assert.All(map.Tracks.Skip(1).Take(2), t => Assert.Equal((group.TrackRef, "Drums"), (t.GroupRef, t.GroupName)));
        Assert.Null(map.Tracks[3].GroupRef);

        var kick = map.Tracks[1];
        Assert.Equal(2, kick.ArrangementClipCount);
        Assert.Equal([(1, 9), (13, 17)], kick.ArrangementClips.Select(c => (c.Start.Bar, c.End.Bar)));
        // Two clips share a name; their references differ.
        Assert.Equal(2, kick.ArrangementClips.Select(c => c.ClipRef).Distinct().Count());
        Assert.Contains(map.Tracks[2].ArrangementClips, c => c.Muted);

        // Tracks that only list device names still appear in the map.
        Assert.Equal("Drum Rack", Assert.Single(kick.Devices).Name);
    }

    [Fact]
    public async Task Device_chains_include_racks_and_same_named_devices_stay_distinct()
    {
        var (engine, _) = Open();
        var bass = (await engine.MapSetAsync()).Tracks.Single(t => t.Name == "Bass");

        Assert.Equal(["Bass Rack", "Compressor"], bass.Devices.Select(d => d.Name));
        var rack = bass.Devices[0];
        Assert.Equal(["Sub", "Top"], rack.Chains!.Select(c => c.Name));
        Assert.Equal(["Operator", "EQ Eight"], rack.Chains![0].Devices.Select(d => d.Name));
        Assert.Null(bass.Devices[1].Chains);

        var equalizers = Flatten(bass.Devices).Where(d => d.Name == "EQ Eight").ToList();
        Assert.Equal(2, equalizers.Count);
        Assert.NotEqual(equalizers[0].DeviceRef, equalizers[1].DeviceRef);
    }

    [Fact]
    public async Task The_map_pages_over_tracks_and_can_leave_devices_out()
    {
        var (engine, _) = Open();

        var first = await engine.MapSetAsync(limit: 4, includeDevices: false);
        Assert.Equal((6, 4, "4"), (first.TrackCount, first.Tracks.Count, first.NextCursor));
        Assert.All(first.Tracks, t => Assert.Empty(t.Devices));

        var second = await engine.MapSetAsync(first.NextCursor, 4);
        Assert.Equal(["A-Reverb", "Main"], second.Tracks.Select(t => t.Name));
        Assert.Equal(5, second.Tracks[0].Position);
        Assert.Null(second.NextCursor);

        Assert.Equal(ErrorCodes.InvalidArgument, (await Assert.ThrowsAsync<TaktverkException>(() => engine.MapSetAsync("x"))).Code);
    }

    [Fact]
    public async Task A_device_reports_parameter_identity_range_and_automation()
    {
        var (engine, adapter) = Open();
        var map = await engine.MapSetAsync();
        var bass = map.Tracks.Single(t => t.Name == "Bass");
        var equalizer = bass.Devices[0].Chains![0].Devices[1];

        var device = await engine.InspectDeviceAsync(map.SetRef, equalizer.DeviceRef);

        Assert.Equal(("EQ Eight", "Eq8", "Bass"), (device.Name, device.ClassName, device.TrackName));
        Assert.Equal(["Bass", "Bass Rack", "Sub", "EQ Eight"], device.Path);
        Assert.Equal(4, device.ParameterCount);
        var frequency = device.Parameters.Single(p => p.Name == "1 Frequency A");
        Assert.Equal((0.2, 0.0, 1.0, "active", "80.0 Hz"), (frequency.Value, frequency.Min, frequency.Max, frequency.Automation, frequency.Display));
        Assert.StartsWith("par:", frequency.ParameterRef);
        Assert.True(device.Parameters.Single(p => p.Name == "Device On").IsQuantized);
        var macro = device.Parameters.Single(p => p.Name == "Warmth");
        Assert.Equal(("Macro 1", false), (macro.OriginalName, macro.IsEnabled));
        Assert.Null(frequency.OriginalName);

        // Filtering by name, also by the original name of a renamed macro, and paging.
        var filtered = await engine.InspectDeviceAsync(map.SetRef, equalizer.DeviceRef, "macro");
        Assert.Equal((4, 1, "Warmth"), (filtered.ParameterCount, filtered.ParametersMatched, filtered.Parameters.Single().Name));
        var page = await engine.InspectDeviceAsync(map.SetRef, equalizer.DeviceRef, limit: 3);
        Assert.Equal((3, "3"), (page.Parameters.Count, page.NextCursor));
        Assert.Equal(0, adapter.WriteCount);
    }

    [Fact]
    public async Task Stale_and_foreign_references_are_refused_with_structured_errors()
    {
        var (engine, adapter) = Open();
        var map = await engine.MapSetAsync();
        var device = map.Tracks.Single(t => t.Name == "Bass").Devices[1].DeviceRef;

        Assert.Equal(ErrorCodes.StaleReference, (await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectDeviceAsync(map.SetRef, "dev:gone"))).Code);
        Assert.Equal(ErrorCodes.InvalidReference, (await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectDeviceAsync(map.SetRef, "trk:trkBass"))).Code);

        // A device removed by the user stops resolving.
        adapter.Edit(s => s.Tracks.Single(t => t.Id == "trkBass").DeviceChain.RemoveAt(1));
        Assert.Equal(ErrorCodes.StaleReference, (await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectDeviceAsync(map.SetRef, device))).Code);

        // After reopening the set, the old setRef is refused.
        adapter.Reopen();
        Assert.Equal(ErrorCodes.SetChanged, (await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectDeviceAsync(map.SetRef, device))).Code);
    }

    [Fact]
    public async Task The_map_and_the_session_view_share_set_and_track_references()
    {
        var (engine, _) = Open("acceptance-perc.json");
        var set = await engine.InspectSetAsync();
        var map = await engine.MapSetAsync();

        Assert.Equal(set.SetRef, map.SetRef);
        Assert.Equal(set.Tracks!.Select(t => t.TrackRef), map.Tracks.Select(t => t.TrackRef));
        Assert.Empty(map.Locators);
        Assert.Empty(map.ProposedSections);
    }

    [Fact]
    public async Task An_adapter_without_the_capability_says_so()
    {
        var (engine, adapter) = Open();
        adapter.Edit(s => s.DisabledCapabilities.AddRange([Capability.ReadArrangement, Capability.ReadDevices]));

        Assert.Equal(ErrorCodes.Unsupported, (await Assert.ThrowsAsync<TaktverkException>(() => engine.MapSetAsync())).Code);
        Assert.Equal(ErrorCodes.Unsupported, (await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectDeviceAsync("set:x", "dev:y"))).Code);
        Assert.DoesNotContain(Capability.ReadDevices, (await engine.GetCapabilitiesAsync()).Adapter.Capabilities);
    }
}
