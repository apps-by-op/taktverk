using System.Text.Json;

namespace Taktverk.Core;

// JSON shape of a fixture set (see fixtures/*.json).
public sealed class FixtureFile
{
    public string Name { get; set; } = "fixture";
    public string? InstanceId { get; set; }
    public double Tempo { get; set; } = 120;
    public int[] Signature { get; set; } = [4, 4];
    public List<FixtureScene> Scenes { get; set; } = [];
    public List<FixtureTrack> Tracks { get; set; } = [];
    public List<string> DisabledCapabilities { get; set; } = [];
    public List<FixtureLocator> Locators { get; set; } = [];
    public List<FixtureTrack> Returns { get; set; } = [];
    public FixtureTrack? Master { get; set; }
}

public sealed class FixtureLocator
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double Time { get; set; }
}

public sealed class FixtureArrangementClip
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsMidi { get; set; } = true;
    public double Start { get; set; }
    public double End { get; set; }
    public bool Muted { get; set; }
    /// <summary>Clip-time position that plays at Start. Default 0.</summary>
    public double StartMarker { get; set; }
    public double? LoopStart { get; set; }
    public double? LoopEnd { get; set; }
    public bool Looping { get; set; }
    public int[]? Signature { get; set; }
    public List<Note> Notes { get; set; } = [];
}

public sealed class FixtureDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Type { get; set; } = "audio_effect";
    public bool IsActive { get; set; } = true;
    public List<FixtureChain> Chains { get; set; } = [];
    public List<FixtureParameter> Parameters { get; set; } = [];
}

public sealed class FixtureChain
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<FixtureDevice> Devices { get; set; } = [];
}

public sealed class FixtureParameter
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? OriginalName { get; set; }
    public double Value { get; set; }
    public double Min { get; set; }
    public double Max { get; set; } = 1;
    public bool IsQuantized { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string Automation { get; set; } = "none";
    public string? Display { get; set; }
}

public sealed class FixtureScene
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class FixtureTrack
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "midi";
    /// <summary>Device names. Leave empty when deviceChain describes the devices in full.</summary>
    public List<string> Devices { get; set; } = [];
    public List<FixtureDevice> DeviceChain { get; set; } = [];
    /// <summary>Id of the group track this track sits in.</summary>
    public string? Group { get; set; }
    public List<FixtureArrangementClip> Arrangement { get; set; } = [];
    /// <summary>One entry per scene; null is an empty slot.</summary>
    public List<FixtureClip?> Slots { get; set; } = [];
}

public sealed class FixtureClip
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsMidi { get; set; } = true;
    public double Length { get; set; } = 16;
    public double? LoopStart { get; set; }
    public double? LoopEnd { get; set; }
    public bool Looping { get; set; } = true;
    public int[]? Signature { get; set; }
    public List<Note> Notes { get; set; } = [];
}

/// <summary>A synthetic in-memory Live set. It is the adapter used in CI and by anyone without Live,
/// and it can inject faults so interrupted writes are testable.</summary>
public sealed class FixtureAdapter : ILiveAdapter, ISetMapAdapter, IArrangementAdapter, IParameterAdapter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly string? _statePath;
    private FixtureFile _state;

    public FixtureAdapter(FixtureFile fixture, string? statePath = null)
    {
        _statePath = statePath;
        _state = fixture;
        _state.InstanceId ??= Guid.NewGuid().ToString("N");
        Validate();
    }

    /// <summary>Loads a fixture. With a state path, an existing state file wins, so changes and the
    /// set identity survive a server restart; delete the file to start over.</summary>
    public static FixtureAdapter Load(string fixturePath, string? statePath = null)
    {
        var path = statePath is not null && File.Exists(statePath) ? statePath : fixturePath;
        var fixture = JsonSerializer.Deserialize<FixtureFile>(File.ReadAllText(path), Json)
            ?? throw new TaktverkException(ErrorCodes.InvalidArgument, $"'{path}' is not a fixture file.");
        var adapter = new FixtureAdapter(fixture, statePath);
        adapter.Persist();
        return adapter;
    }

    // ── Test controls ────────────────────────────────────────────────────────

    /// <summary>Number of mutating adapter calls that reached the set.</summary>
    public int WriteCount { get; private set; }
    public int ReadCount { get; private set; }

    /// <summary>Runs before every read; throw to simulate Live not answering.</summary>
    public Action? BeforeRead { get; set; }

    /// <summary>Runs before a write is performed; throw to simulate a failure with no effect.</summary>
    public Action<string>? BeforeWrite { get; set; }

    /// <summary>Runs after a write took effect; throw to simulate a lost reply.</summary>
    public Action<string>? AfterWrite { get; set; }

    /// <summary>Edits the set the way a user would, outside the adapter's write path.</summary>
    public void Edit(Action<FixtureFile> change)
    {
        lock (_gate) { change(_state); Validate(); Persist(); }
    }

    /// <summary>Simulates closing and reopening the set (or opening another one): every reference goes stale.</summary>
    public void Reopen() => Edit(s => s.InstanceId = Guid.NewGuid().ToString("N"));

    // ── ILiveAdapter ─────────────────────────────────────────────────────────

    public Task<AdapterInfo> DescribeAsync(CancellationToken ct = default) => Task.FromResult(new AdapterInfo(
        "fixture", "in-memory",
        new Dictionary<string, string> { ["fixture"] = _state.Name },
        [.. Capability.All.Except(_state.DisabledCapabilities)],
        ["Synthetic set: no audio and no Ableton Live involved."],
        "Covered by the automated test suite."));

    public Task<SetState> ReadSetAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            return Task.FromResult(new SetState(
                _state.InstanceId!, _state.Name, _state.Tempo, new TimeSignature(_state.Signature[0], _state.Signature[1]),
                [.. _state.Scenes.Select(s => new SceneState(s.Id, s.Name))],
                [.. _state.Tracks.Select(t => new TrackState(t.Id, t.Name, t.Kind, [.. DeviceNames(t)],
                    [.. t.Slots.Select(c => new SlotState(c is null ? null : new ClipSummary(c.Id, c.Name, c.IsMidi, c.Length)))]))]));
        }
    }

    private static IEnumerable<string> DeviceNames(FixtureTrack track) =>
        track.DeviceChain.Count > 0 ? track.DeviceChain.Select(d => d.Name) : track.Devices;

    // ── ISetMapAdapter ───────────────────────────────────────────────────────

    private IEnumerable<FixtureTrack> MapTracks() =>
        _state.Tracks.Concat(_state.Returns).Concat(_state.Master is null ? [] : [_state.Master]);

    private static List<FixtureDevice> Devices(FixtureTrack track) => track.DeviceChain.Count > 0
        ? track.DeviceChain
        : [.. track.Devices.Select((name, i) => new FixtureDevice { Id = $"{track.Id}-device{i + 1}", Name = name, Type = "unknown" })];

    private static DeviceState ToState(FixtureDevice device) => new(device.Id, device.Name, device.ClassName, device.Type, device.IsActive,
        [.. device.Chains.Select(c => new ChainState(c.Id, c.Name, [.. c.Devices.Select(ToState)]))]);

    public Task<SetMapState> ReadMapAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            MapTrackState Track(FixtureTrack t, string kind) => new(t.Id, t.Name, kind, t.Group,
                [.. t.Arrangement.Select(c => new ArrangementClipState(c.Id, c.Name, c.IsMidi, c.Start, c.End, c.Muted))],
                [.. Devices(t).Select(ToState)]);
            List<MapTrackState> tracks = [.. _state.Tracks.Select(t => Track(t, t.Kind)), .. _state.Returns.Select(t => Track(t, "return"))];
            if (_state.Master is { } master) tracks.Add(Track(master, "master"));
            var end = tracks.SelectMany(t => t.ArrangementClips).Select(c => c.End).DefaultIfEmpty(0).Max();
            return Task.FromResult(new SetMapState(_state.InstanceId!, _state.Name, _state.Tempo,
                new TimeSignature(_state.Signature[0], _state.Signature[1]), end,
                [.. _state.Locators.Select(l => new LocatorState(l.Id, l.Name, l.Time))], tracks));
        }
    }

    public Task<IReadOnlyList<ParameterState>> ReadParametersAsync(DeviceLocation device, CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            var devices = Devices(MapTracks().ElementAt(device.TrackIndex));
            FixtureDevice? found = null;
            for (var i = 0; i < device.Steps.Count; i += 2)
            {
                found = devices[device.Steps[i]];
                if (i + 1 < device.Steps.Count) devices = found.Chains[device.Steps[i + 1]].Devices;
            }
            if (found is null || found.Id != device.DeviceId)
                throw new TaktverkException(ErrorCodes.StaleReference, "The device moved while it was being read. Call map_set again.");
            return Task.FromResult<IReadOnlyList<ParameterState>>([.. found.Parameters.Select(p => new ParameterState(
                p.Id, p.Name, p.OriginalName ?? p.Name, p.Value, p.Min, p.Max, p.IsQuantized, p.IsEnabled, p.Automation, p.Display))]);
        }
    }

    private FixtureParameter Parameter(DeviceLocation device, string parameterId)
    {
        var devices = Devices(MapTracks().ElementAt(device.TrackIndex));
        FixtureDevice? found = null;
        for (var i = 0; i < device.Steps.Count; i += 2)
        {
            found = devices[device.Steps[i]];
            if (i + 1 < device.Steps.Count) devices = found.Chains[device.Steps[i + 1]].Devices;
        }
        return found?.Id == device.DeviceId && found.Parameters.FirstOrDefault(p => p.Id == parameterId) is { } parameter
            ? parameter
            : throw new InvalidOperationException("The parameter is no longer there.");
    }

    private static string Display(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    // ── IParameterAdapter ────────────────────────────────────────────────────

    public Task<string?> DisplayForValueAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            Parameter(device, parameterId);
            return Task.FromResult<string?>(Display(value));
        }
    }

    public Task SetParameterAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default) =>
        Write(Capability.WriteParameters, () =>
        {
            var parameter = Parameter(device, parameterId);
            parameter.Value = value;
            parameter.Display = Display(value);
        });

    // ── IArrangementAdapter ──────────────────────────────────────────────────

    public Task<ArrangementClipDetail> ReadArrangementClipAsync(int trackIndex, string clipId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            var c = MapTracks().ElementAt(trackIndex).Arrangement.FirstOrDefault(x => x.Id == clipId)
                ?? throw new TaktverkException(ErrorCodes.StaleReference, "The Arrangement clip is no longer there. Call map_set again.");
            return Task.FromResult(new ArrangementClipDetail(c.Id, c.Name, c.Start, c.End, c.StartMarker,
                c.LoopStart ?? 0, c.LoopEnd ?? c.StartMarker + (c.End - c.Start), c.Looping,
                c.Signature is { } s ? new TimeSignature(s[0], s[1]) : new TimeSignature(_state.Signature[0], _state.Signature[1]),
                [.. c.Notes]));
        }
    }

    public Task CreateClipAsync(int trackIndex, int slotIndex, double lengthBeats, string name, CancellationToken ct = default) =>
        Write(Capability.CreateClip, () =>
        {
            if (Slot(trackIndex, slotIndex) is not null) throw new InvalidOperationException("The target slot is not empty.");
            _state.Tracks[trackIndex].Slots[slotIndex] = new FixtureClip
            {
                Id = "c" + Guid.NewGuid().ToString("N")[..10], Name = name, IsMidi = true, Length = lengthBeats, Signature = [4, 4],
            };
        });

    public Task<ClipState?> ReadClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default)
    {
        lock (_gate)
        {
            BeforeRead?.Invoke();
            ReadCount++;
            var clip = Slot(trackIndex, slotIndex);
            return Task.FromResult(clip is null ? null : new ClipState(
                clip.Id, clip.Name, clip.IsMidi, clip.Length, clip.LoopStart ?? 0, clip.LoopEnd ?? clip.Length, 0, clip.Length, clip.Looping,
                clip.Signature is { } s ? new TimeSignature(s[0], s[1]) : new TimeSignature(_state.Signature[0], _state.Signature[1]),
                [.. clip.Notes]));
        }
    }

    public Task DuplicateClipAsync(int trackIndex, int fromSlot, int toSlot, CancellationToken ct = default) =>
        Write(Capability.DuplicateClip, () =>
        {
            var source = Slot(trackIndex, fromSlot) ?? throw new InvalidOperationException("The source slot is empty.");
            if (Slot(trackIndex, toSlot) is not null) throw new InvalidOperationException("The target slot is not empty.");
            _state.Tracks[trackIndex].Slots[toSlot] = new FixtureClip
            {
                Id = "c" + Guid.NewGuid().ToString("N")[..10], Name = source.Name, IsMidi = source.IsMidi, Length = source.Length,
                LoopStart = source.LoopStart, LoopEnd = source.LoopEnd, Looping = source.Looping, Signature = source.Signature,
                Notes = [.. source.Notes],
            };
        });

    public Task AddNotesAsync(int trackIndex, int slotIndex, IReadOnlyList<Note> notes, CancellationToken ct = default) =>
        Write(Capability.WriteNotes, () =>
        {
            var clip = Slot(trackIndex, slotIndex) ?? throw new InvalidOperationException("The slot is empty.");
            clip.Notes.AddRange(notes);
        });

    public Task DeleteClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default) =>
        Write(Capability.DeleteClip, () =>
        {
            if (Slot(trackIndex, slotIndex) is null) throw new InvalidOperationException("The slot is empty.");
            _state.Tracks[trackIndex].Slots[slotIndex] = null;
        });

    private Task Write(string capability, Action change)
    {
        lock (_gate)
        {
            if (_state.DisabledCapabilities.Contains(capability))
                throw new TaktverkException(ErrorCodes.Unsupported, $"The fixture adapter has '{capability}' disabled.");
            BeforeWrite?.Invoke(capability);
            change();
            WriteCount++;
            Persist();
            AfterWrite?.Invoke(capability);
        }
        return Task.CompletedTask;
    }

    private FixtureClip? Slot(int trackIndex, int slotIndex)
    {
        if (trackIndex < 0 || trackIndex >= _state.Tracks.Count || slotIndex < 0 || slotIndex >= _state.Tracks[trackIndex].Slots.Count)
            throw new InvalidOperationException($"No slot at track {trackIndex}, slot {slotIndex}.");
        return _state.Tracks[trackIndex].Slots[slotIndex];
    }

    private void Validate()
    {
        if (_state.Signature.Length != 2)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "Fixture signature must be [numerator, denominator].");
        var ids = _state.Tracks.Select(t => t.Id).Concat(_state.Scenes.Select(s => s.Id)).ToList();
        if (ids.Any(id => string.IsNullOrEmpty(id) || id.Contains('/')) || ids.Distinct().Count() != ids.Count)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "Fixture track and scene ids must be unique, non-empty and free of '/'.");
        foreach (var track in _state.Tracks)
        {
            while (track.Slots.Count < _state.Scenes.Count) track.Slots.Add(null);
            if (track.Slots.Count > _state.Scenes.Count)
                throw new TaktverkException(ErrorCodes.InvalidArgument, $"Fixture track '{track.Name}' has more slots than there are scenes.");
        }
    }

    private void Persist()
    {
        if (_statePath is null) return;
        if (Path.GetDirectoryName(Path.GetFullPath(_statePath)) is { } folder) Directory.CreateDirectory(folder);
        File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, Json));
    }
}
