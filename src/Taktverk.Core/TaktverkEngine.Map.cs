namespace Taktverk.Core;

public sealed partial class TaktverkEngine
{
    private const int ArrangementClipsPerTrack = 16;
    private const int MaxProposedSections = 48;

    private ISetMapAdapter MapAdapter => adapter as ISetMapAdapter
        ?? throw new TaktverkException(ErrorCodes.Unsupported, "This adapter cannot read Arrangement clips, locators or devices.");

    private async Task<SetMapState> ReadMapAsync(string capability, CancellationToken ct)
    {
        var info = await adapter.DescribeAsync(ct);
        if (!info.Capabilities.Contains(capability))
            throw new TaktverkException(ErrorCodes.Unsupported, $"The {info.Name} adapter does not support '{capability}'.");
        return await MapAdapter.ReadMapAsync(ct);
    }

    /// <summary>A map of the set: locators, proposed sections, and per track its group, Arrangement clips
    /// and device chain. Never writes.</summary>
    public async Task<MapSetResponse> MapSetAsync(string? cursor = null, int? limit = null, bool includeDevices = true, CancellationToken ct = default)
    {
        var map = await ReadMapAsync(Capability.ReadArrangement, ct);
        var offset = 0;
        if (!string.IsNullOrEmpty(cursor) && (!int.TryParse(cursor, out offset) || offset < 0))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "cursor must be the nextCursor value from a previous map_set call.");
        var take = Math.Clamp(limit ?? 20, 1, 100);
        TimelinePoint At(double beats) => Point(beats, map);

        var names = map.Tracks.ToDictionary(t => t.Id, t => t.Name);
        var tracks = map.Tracks.Skip(offset).Take(take).Select((t, i) => new MapTrackView(
            Refs.Track(t.Id), offset + i + 1, t.Name, t.Kind,
            t.GroupId is null ? null : Refs.Track(t.GroupId), t.GroupId is not null && names.TryGetValue(t.GroupId, out var group) ? group : null,
            t.ArrangementClips.Count,
            [.. t.ArrangementClips.OrderBy(c => c.Start).Take(ArrangementClipsPerTrack)
                .Select(c => new ArrangementClipView(Refs.Clip(c.Id), c.Name, c.IsMidi, At(c.Start), At(c.End), c.Muted))],
            Math.Max(0, t.ArrangementClips.Count - ArrangementClipsPerTrack),
            includeDevices ? [.. t.Devices.Select(ViewDevice)] : [])).ToList();

        var sections = ProposeSections(map);
        var end = map.Tracks.SelectMany(t => t.ArrangementClips).Select(c => c.End).DefaultIfEmpty(0).Max();
        string[] notes =
        [
            "Locators are the producer's own markers (source 'locator'). proposedSections are computed from where Arrangement clips start and end (source 'derived') and are only a suggestion.",
            "Bars and seconds assume the set's current tempo and time signature for the whole timeline; tempo automation and time-signature changes are not read.",
            "Device chains list racks and their chains. Use inspect_device with a deviceRef to read parameters.",
        ];
        return new MapSetResponse(Refs.SetOf(map.InstanceId), map.Name, map.Tempo, map.Signature.ToString(), At(end),
            [.. map.Locators.OrderBy(l => l.Time).Select(l => new LocatorView(l.Name, At(l.Time), "locator"))],
            [.. sections.Take(MaxProposedSections)], Math.Max(0, sections.Count - MaxProposedSections),
            map.Tracks.Count, tracks, offset + take < map.Tracks.Count ? (offset + take).ToString() : null, notes);
    }

    /// <summary>The parameters of one device, with identity, range and automation state. Never writes.</summary>
    public async Task<InspectDeviceResponse> InspectDeviceAsync(string setRef, string deviceRef, string? query = null, string? cursor = null, int? limit = null, CancellationToken ct = default)
    {
        var map = await ReadMapAsync(Capability.ReadDevices, ct);
        if (Refs.SetOf(map.InstanceId) != setRef)
            throw new TaktverkException(ErrorCodes.SetChanged, "The open set is not the one this reference was issued for. Call map_set again.");
        var offset = 0;
        if (!string.IsNullOrEmpty(cursor) && (!int.TryParse(cursor, out offset) || offset < 0))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "cursor must be the nextCursor value from a previous inspect_device call.");
        var take = Math.Clamp(limit ?? 32, 1, 128);

        var hit = FindDevice(map, deviceRef);
        var id = hit.Device.Id;
        var parameters = await MapAdapter.ReadParametersAsync(new DeviceLocation(hit.Track, hit.Steps, id), ct);
        var matched = string.IsNullOrWhiteSpace(query)
            ? parameters
            : [.. parameters.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || p.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase))];
        return new InspectDeviceResponse(setRef, deviceRef, hit.Device.Name, hit.Device.ClassName, hit.Device.Type, hit.Device.IsActive,
            Refs.Track(map.Tracks[hit.Track].Id), map.Tracks[hit.Track].Name, hit.Path,
            parameters.Count, matched.Count,
            [.. matched.Skip(offset).Take(take).Select(p => new ParameterView(Refs.Parameter(p.Id), p.Name,
                p.OriginalName.Length > 0 && p.OriginalName != p.Name ? p.OriginalName : null,
                p.Value, p.Min, p.Max, p.IsQuantized, p.IsEnabled, p.Automation, p.Display))],
            offset + take < matched.Count ? (offset + take).ToString() : null);
    }

    private sealed record DeviceHit(int Track, List<int> Steps, List<string> Path, DeviceState Device)
    {
        public DeviceLocation Location => new(Track, Steps, Device.Id);
    }

    private static DeviceHit FindDevice(SetMapState map, string deviceRef)
    {
        var id = Refs.DeviceId(deviceRef);
        var hits = new List<DeviceHit>();
        for (var t = 0; t < map.Tracks.Count; t++)
            Find(map.Tracks[t].Devices, [], [map.Tracks[t].Name], t);
        void Find(IReadOnlyList<DeviceState> devices, List<int> steps, List<string> path, int track)
        {
            for (var d = 0; d < devices.Count; d++)
            {
                List<int> here = [.. steps, d];
                List<string> named = [.. path, devices[d].Name];
                if (devices[d].Id == id) hits.Add(new DeviceHit(track, here, named, devices[d]));
                for (var c = 0; c < devices[d].Chains.Count; c++)
                    Find(devices[d].Chains[c].Devices, [.. here, c], [.. named, devices[d].Chains[c].Name], track);
            }
        }
        if (hits.Count == 0)
            throw new TaktverkException(ErrorCodes.StaleReference, $"No device matches {deviceRef}. It may have been removed. Call map_set again.");
        if (hits.Count > 1)
            throw new TaktverkException(ErrorCodes.AmbiguousReference, $"{deviceRef} matches {hits.Count} devices.");
        return hits[0];
    }

    private static DeviceView ViewDevice(DeviceState device) => new(
        Refs.Device(device.Id), device.Name, device.ClassName, device.Type, device.IsActive,
        device.Chains.Count == 0 && device.ChainsOmitted == 0 ? null
            : [.. device.Chains.Select(c => new ChainView(c.Name, [.. c.Devices.Select(ViewDevice)]))],
        device.ChainsOmitted);

    private static TimelinePoint Point(double beats, SetMapState map)
    {
        var (bar, beat) = Music.BarBeat(beats, map.Signature);
        return new TimelinePoint(Math.Round(beats, 4), bar, beat, Math.Round(beats * 60 / map.Tempo, 3));
    }

    /// <summary>Cuts the timeline wherever an unmuted Arrangement clip starts or ends and merges neighbours
    /// with the same set of sounding tracks.</summary>
    private static List<SectionView> ProposeSections(SetMapState map)
    {
        var clips = map.Tracks.SelectMany(t => t.ArrangementClips.Where(c => !c.Muted && c.End > c.Start).Select(c => (Track: t.Name, Clip: c))).ToList();
        var cuts = clips.SelectMany(x => new[] { x.Clip.Start, x.Clip.End }).Select(v => Math.Round(v, 4)).Distinct().Order().ToList();
        var beatsPerBar = map.Signature.Numerator * 4.0 / map.Signature.Denominator;
        var sections = new List<(double Start, double End, List<string> Tracks)>();
        for (var i = 0; i + 1 < cuts.Count; i++)
        {
            var middle = (cuts[i] + cuts[i + 1]) / 2;
            var active = clips.Where(x => x.Clip.Start <= middle && x.Clip.End > middle).Select(x => x.Track).Distinct().ToList();
            if (sections.Count > 0 && sections[^1].Tracks.SequenceEqual(active))
                sections[^1] = (sections[^1].Start, cuts[i + 1], active);
            else
                sections.Add((cuts[i], cuts[i + 1], active));
        }
        return [.. sections.Select(s => new SectionView(Point(s.Start, map), Point(s.End, map),
            Math.Round((s.End - s.Start) / beatsPerBar, 3), s.Tracks, "derived"))];
    }
}
