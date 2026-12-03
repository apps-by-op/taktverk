using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taktverk.Core;

public sealed record BridgeOptions(string? SessionFile = null, string Host = "127.0.0.1", TimeSpan? Timeout = null);

/// <summary>Talks to a separately installed AbletonMCP remote script (github.com/wstierhout/ableton-live-mcp)
/// over its local TCP protocol: newline-terminated JSON with a per-launch session token.
/// The script accepts several clients, so this runs beside the bridge's own MCP server.
/// Nothing of the bridge is redistributed; all of its command names stay inside this class.</summary>
public sealed class AbletonMcpBridgeAdapter(BridgeOptions? options = null) : ILiveAdapter, ISetMapAdapter, IArrangementAdapter, IParameterAdapter, IDisposable
{
    public const string TestedScriptVersion = "2.1.0";

    private readonly BridgeOptions _options = options ?? new BridgeOptions();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _client;
    private StreamReader? _reader;
    private Stream? _stream;
    private string _launchId = "";
    private JsonObject? _scriptInfo;
    private int _nextId;
    private int _useStamp;
    // Object ids from the most recent reads, so writes address the objects that were checked rather than positions.
    private readonly Dictionary<int, string> _trackIds = [];
    private readonly Dictionary<(int Track, int Slot), string> _clipIds = [];
    private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(2);

    private string SessionFile => _options.SessionFile
        ?? Environment.GetEnvironmentVariable("ABLETON_MCP_SESSION_FILE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ableton-mcp", "live-session.json");

    // ── ILiveAdapter ─────────────────────────────────────────────────────────

    public async Task<AdapterInfo> DescribeAsync(CancellationToken ct = default)
    {
        var versions = new Dictionary<string, string> { ["testedRemoteScript"] = TestedScriptVersion };
        var limitations = new List<string>
        {
            "Clips are created and changed in Session View only; the Arrangement is read, never written. Notes that start before the clip start are not read.",
            "A parameter is addressed by Live object id. Whether Live accepts a value is only known from reading it back; a device may snap it to a nearby step.",
            "The set map reads racks four levels deep, at most 16 chains per rack and about 300 devices in all; what is left out is counted in chainsOmitted. Tempo automation and time-signature changes on the timeline are not read.",
            "Writes address the track and clip objects that were just read, by Live object id. Duplication is guarded inside Live so an occupied target slot is never overwritten. A scene inserted or deleted in the instant before a write can still shift the target row; the result is then reported as failed or unknown, not applied.",
            "Each write is its own Undo step in Live; use restore_operation rather than Undo.",
            "The remote script accepts at most 8 clients; Taktverk releases its connection after two idle seconds.",
        };
        try
        {
            var live = await BatchAsync(false, ct,
                Call(["live_app"], "get_major_version"), Call(["live_app"], "get_minor_version"), Call(["live_app"], "get_bugfix_version"));
            versions["remoteScript"] = _scriptInfo?["script_version"]?.ToString() ?? "unknown";
            versions["bridgeProtocol"] = _scriptInfo?["protocol_version"]?.ToString() ?? "unknown";
            versions["live"] = string.Join(".", live.Select(r => r?["result"]?["result"]?.ToString() ?? "?"));
            if (versions["remoteScript"] != TestedScriptVersion)
                limitations.Insert(0, $"The installed remote script is {versions["remoteScript"]}; this adapter was written against {TestedScriptVersion}.");
        }
        catch (Exception ex) when (ex is TaktverkException or IOException or SocketException or InvalidOperationException)
        {
            limitations.Insert(0, $"Not connected to Live right now: {ex.Message}");
        }
        return new AdapterInfo("ableton-mcp-bridge", "live", versions, Capability.All, limitations,
            "Basic read, apply and restore verified against Live 12.4.16 with remote script 2.1.0; conflict and fault cases on the fixture only. See the README.");
    }

    public async Task<SetState> ReadSetAsync(CancellationToken ct = default)
    {
        var head = await BatchAsync(true, ct,
            Get(["live_set"], ["tempo", "signature_numerator", "signature_denominator", "name", "file_path"]),
            Get(["live_set", "scenes"], ["name"]),
            Get(["live_set", "tracks"], ["name", "has_midi_input", "is_foldable"]));
        var song = Result(head[0]);
        var scenes = Items(head[1]);
        var tracks = Items(head[2]);

        var detailCommands = new List<JsonObject>();
        for (var t = 0; t < tracks.Count; t++)
        {
            detailCommands.Add(Get(["live_set", "tracks", t, "clip_slots"], ["has_clip"], ids: false));
            detailCommands.Add(Get(["live_set", "tracks", t, "devices"], ["name"], ids: false));
        }
        var details = detailCommands.Count == 0 ? [] : await BatchAsync(true, ct, [.. detailCommands]);

        var clipCommands = new List<JsonObject>();
        var clipAt = new List<(int Track, int Slot)>();
        var hasClip = new List<List<bool>>();
        for (var t = 0; t < tracks.Count; t++)
        {
            var slots = Items(details[t * 2]).Select(s => s?["has_clip"]?.GetValueKind() == JsonValueKind.True).ToList();
            hasClip.Add(slots);
            for (var s = 0; s < slots.Count; s++)
            {
                if (!slots[s]) continue;
                clipCommands.Add(Get(["live_set", "tracks", t, "clip_slots", s, "clip"], ["name", "length", "is_midi_clip"]));
                clipAt.Add((t, s));
            }
        }
        var clips = clipCommands.Count == 0 ? [] : await BatchAsync(true, ct, [.. clipCommands]);
        var clipByPosition = clipAt.Select((at, i) => (at, Clip: Result(clips[i]))).ToDictionary(x => x.at, x => x.Clip);

        _trackIds.Clear();
        _clipIds.Clear();
        foreach (var (at, clip) in clipByPosition) _clipIds[at] = Id(clip);
        var trackStates = new List<TrackState>();
        for (var t = 0; t < tracks.Count; t++)
        {
            var track = tracks[t]!;
            _trackIds[t] = Id(track);
            var kind = IsTrue(track["is_foldable"]) ? "group" : IsTrue(track["has_midi_input"]) ? "midi" : "audio";
            var slotStates = hasClip[t].Select((present, s) => new SlotState(!present ? null : new ClipSummary(
                Id(clipByPosition[(t, s)]), Text(clipByPosition[(t, s)]["name"]), IsTrue(clipByPosition[(t, s)]["is_midi_clip"]),
                Number(clipByPosition[(t, s)]["length"])))).ToList();
            // Session slots always line up with scenes; trim defensively if the bridge truncated a long list.
            trackStates.Add(new TrackState(Id(track), Text(track["name"]), kind,
                [.. Items(details[t * 2 + 1]).Select(d => Text(d?["name"]))], [.. slotStates.Take(scenes.Count)]));
        }

        var name = Text(song["name"]);
        // The file path is deliberately not part of the identity: saving a set must not invalidate references.
        return new SetState($"{_launchId}|{Id(song)}", name.Length > 0 ? name : Refs.UnsavedSetName, Number(song["tempo"]),
            new TimeSignature((int)Number(song["signature_numerator"]), (int)Number(song["signature_denominator"])),
            [.. scenes.Select(s => new SceneState(Id(s!), Text(s!["name"])))], trackStates);
    }

    public async Task<ClipState?> ReadClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default)
    {
        JsonArray slotPath = ["live_set", "tracks", trackIndex, "clip_slots", slotIndex];
        var slot = await BatchAsync(true, ct, Get(slotPath, ["has_clip"], ids: false));
        if (!IsTrue(Result(slot[0])["has_clip"])) return null;

        JsonArray clipPath = ["live_set", "tracks", trackIndex, "clip_slots", slotIndex, "clip"];
        var read = await BatchAsync(false, ct,
            Get(clipPath, ["name", "length", "loop_start", "loop_end", "start_marker", "end_marker", "looping",
                "signature_numerator", "signature_denominator", "is_midi_clip"]),
            Command("clip_get_notes", new JsonObject { ["track_index"] = trackIndex, ["clip_index"] = slotIndex }));
        var clip = Result(read[0]);
        _clipIds[(trackIndex, slotIndex)] = Id(clip);
        var isMidi = IsTrue(clip["is_midi_clip"]);
        var notes = new List<Note>();
        if (isMidi)
        {
            foreach (var n in Result(read[1])["notes"]!.AsArray())
                notes.Add(new Note((int)Number(n!["pitch"]), Number(n["start_time"]), Number(n["duration"]), Number(n["velocity"]),
                    IsTrue(n["mute"]), Optional(n["probability"]), Optional(n["velocity_deviation"]), Optional(n["release_velocity"])));
        }
        return new ClipState(Id(clip), Text(clip["name"]), isMidi, Number(clip["length"]), Number(clip["loop_start"]), Number(clip["loop_end"]),
            Number(clip["start_marker"]), Number(clip["end_marker"]), IsTrue(clip["looping"]),
            new TimeSignature((int)Number(clip["signature_numerator"]), (int)Number(clip["signature_denominator"])), notes);
    }

    // ── ISetMapAdapter ───────────────────────────────────────────────────────

    private const int MaxRackDepth = 4;
    private const int MaxChainsPerRack = 16;
    private const int MaxMappedDevices = 300;
    private const int MaxDisplayLookups = 256;
    private static readonly string[] DeviceProperties = ["name", "class_name", "type", "is_active", "can_have_chains"];

    private sealed class DeviceNode(JsonNode json)
    {
        public JsonNode Json { get; } = json;
        public List<(string Id, string Name, List<DeviceNode> Devices)> Chains { get; } = [];
        public int ChainsOmitted { get; set; }

        public DeviceState ToState() => new(Id(Json), Text(Json["name"]), Text(Json["class_name"]), Text(Json["type"]?["$enum"]),
            IsTrue(Json["is_active"]), [.. Chains.Select(c => new ChainState(c.Id, c.Name, [.. c.Devices.Select(d => d.ToState())]))], ChainsOmitted);
    }

    private static JsonArray Items(JsonNode? step, bool tolerant) =>
        tolerant && step?["status"]?.ToString() != "success" ? [] : Items(step);

    public async Task<SetMapState> ReadMapAsync(CancellationToken ct = default)
    {
        var head = await BatchAsync(true, ct,
            Get(["live_set"], ["tempo", "signature_numerator", "signature_denominator", "name", "song_length"]),
            Get(["live_set", "cue_points"], ["name", "time"]),
            Get(["live_set", "tracks"], ["name", "has_midi_input", "is_foldable", "group_track"]),
            Get(["live_set", "return_tracks"], ["name"]),
            Get(["live_set", "master_track"], ["name"]));
        var song = Result(head[0]);

        var entries = new List<(JsonNode Json, string Kind, JsonArray Path)>();
        var regular = Items(head[2]);
        for (var t = 0; t < regular.Count; t++)
            entries.Add((regular[t]!, IsTrue(regular[t]!["is_foldable"]) ? "group" : IsTrue(regular[t]!["has_midi_input"]) ? "midi" : "audio",
                ["live_set", "tracks", t]));
        var returns = Items(head[3]);
        for (var t = 0; t < returns.Count; t++) entries.Add((returns[t]!, "return", ["live_set", "return_tracks", t]));
        entries.Add((Result(head[4]), "master", ["live_set", "master_track"]));

        // Group, return and master tracks have no Arrangement clips, so those steps may fail without failing the map.
        var detail = entries.Count == 0 ? [] : await BatchAsync(false, ct, [.. entries.SelectMany(e => new[]
        {
            Get([.. e.Path.Select(n => n!.DeepClone()), "devices"], DeviceProperties),
            Get([.. e.Path.Select(n => n!.DeepClone()), "arrangement_clips"], ["name", "start_time", "end_time", "is_midi_clip", "muted"]),
        })]);

        var roots = new List<List<DeviceNode>>();
        var level = new List<DeviceNode>();
        for (var e = 0; e < entries.Count; e++)
        {
            var devices = Items(detail[e * 2], tolerant: true).Select(d => new DeviceNode(d!)).ToList();
            roots.Add(devices);
            level.AddRange(devices);
        }
        var mapped = level.Count;
        for (var depth = 0; depth < MaxRackDepth && level.Count > 0; depth++)
        {
            var racks = level.Where(d => IsTrue(d.Json["can_have_chains"])).ToList();
            if (racks.Count == 0) break;
            var chainLists = await BatchAsync(false, ct, [.. racks.Select(r => Get(["id", JsonNode.Parse(Id(r.Json)), "chains"], ["name"]))]);
            var wanted = new List<(DeviceNode Rack, JsonNode Chain)>();
            for (var r = 0; r < racks.Count; r++)
            {
                var chains = Items(chainLists[r], tolerant: true);
                var total = chainLists[r]?["result"]?["length"] is JsonValue length && length.TryGetValue<int>(out var n) ? n : chains.Count;
                var take = Math.Min(chains.Count, MaxChainsPerRack);
                racks[r].ChainsOmitted = total - take;
                foreach (var chain in chains.Take(take)) wanted.Add((racks[r], chain!));
            }
            level = [];
            if (wanted.Count == 0) break;
            var chainDevices = await BatchAsync(false, ct, [.. wanted.Select(w => Get(["id", JsonNode.Parse(Id(w.Chain)), "devices"], DeviceProperties))]);
            for (var w = 0; w < wanted.Count; w++)
            {
                var devices = Items(chainDevices[w], tolerant: true).Select(d => new DeviceNode(d!)).ToList();
                if (mapped + devices.Count > MaxMappedDevices)
                {
                    wanted[w].Rack.ChainsOmitted++;
                    continue;
                }
                mapped += devices.Count;
                wanted[w].Rack.Chains.Add((Id(wanted[w].Chain), Text(wanted[w].Chain["name"]), devices));
                level.AddRange(devices);
            }
        }
        // Racks below the depth limit are listed without their chains.
        foreach (var rack in level.Where(d => IsTrue(d.Json["can_have_chains"]))) rack.ChainsOmitted = Math.Max(rack.ChainsOmitted, 1);

        var tracks = entries.Select((e, i) => new MapTrackState(Id(e.Json), Text(e.Json["name"]), e.Kind,
            e.Json["group_track"] is JsonObject group ? Id(group) : null,
            [.. Items(detail[i * 2 + 1], tolerant: true).Select(c => new ArrangementClipState(Id(c!), Text(c!["name"]), IsTrue(c["is_midi_clip"]),
                Number(c["start_time"]), Number(c["end_time"]), IsTrue(c["muted"])))],
            [.. roots[i].Select(d => d.ToState())])).ToList();

        var name = Text(song["name"]);
        return new SetMapState($"{_launchId}|{Id(song)}", name.Length > 0 ? name : Refs.UnsavedSetName, Number(song["tempo"]),
            new TimeSignature((int)Number(song["signature_numerator"]), (int)Number(song["signature_denominator"])),
            Optional(song["song_length"]) ?? 0,
            [.. Items(head[1]).Select(c => new LocatorState(Id(c!), Text(c!["name"]), Number(c["time"])))], tracks);
    }

    /// <summary>Reads by Live object id, so the parameters always belong to the device that was mapped.</summary>
    public async Task<IReadOnlyList<ParameterState>> ReadParametersAsync(DeviceLocation device, CancellationToken ct = default)
    {
        var read = await BatchAsync(false, ct, Get(["id", JsonNode.Parse(device.DeviceId), "parameters"],
            ["name", "original_name", "value", "min", "max", "is_quantized", "is_enabled", "automation_state"]));
        if (read[0]?["status"]?.ToString() != "success")
            throw new TaktverkException(ErrorCodes.StaleReference, "The device is no longer in the set. Call map_set again.");
        var items = Items(read[0]);
        // Live formats the value the way the device shows it (for example "19.9 kHz").
        var shown = items.Count == 0 ? [] : await BatchAsync(false, ct, [.. items.Take(MaxDisplayLookups).Select(p =>
            Call(["id", JsonNode.Parse(Id(p!))], "str_for_value", JsonValue.Create(Optional(p!["value"]) ?? 0)))]);
        return [.. items.Select((p, i) => new ParameterState(
            Id(p!), Text(p!["name"]), Text(p["original_name"]), Optional(p["value"]) ?? 0, Optional(p["min"]) ?? 0, Optional(p["max"]) ?? 0,
            IsTrue(p["is_quantized"]), IsTrue(p["is_enabled"]),
            (int)(Optional(p["automation_state"]) ?? 0) switch { 1 => "active", 2 => "overridden", _ => "none" },
            i < shown.Count && shown[i]?["status"]?.ToString() == "success" ? shown[i]!["result"]?["result"]?.ToString() : null))];
    }

    // ── IParameterAdapter ────────────────────────────────────────────────────

    public async Task<string?> DisplayForValueAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default)
    {
        var shown = await BatchAsync(false, ct, Call(["id", JsonNode.Parse(parameterId)], "str_for_value", JsonValue.Create(value)));
        return shown[0]?["status"]?.ToString() == "success" ? shown[0]!["result"]?["result"]?.ToString() : null;
    }

    public Task SetParameterAsync(DeviceLocation device, string parameterId, double value, CancellationToken ct = default) =>
        SendAsync(Set(["id", JsonNode.Parse(parameterId)], "value", JsonValue.Create(value)), ct);

    // ── IArrangementAdapter ──────────────────────────────────────────────────

    public async Task<ArrangementClipDetail> ReadArrangementClipAsync(int trackIndex, string clipId, CancellationToken ct = default)
    {
        var read = await BatchAsync(false, ct,
            Get(["id", JsonNode.Parse(clipId)], ["name", "start_time", "end_time", "start_marker", "loop_start", "loop_end", "looping",
                "signature_numerator", "signature_denominator", "is_midi_clip"]),
            Command("clip_get_notes", new JsonObject
            {
                ["clip_path"] = new JsonArray("id", JsonNode.Parse(clipId)), ["from_time"] = -16384.0, ["time_span"] = 1048576.0,
            }));
        if (read.Any(r => r?["status"]?.ToString() != "success"))
            throw new TaktverkException(ErrorCodes.StaleReference, "The Arrangement clip is no longer in the set or is not a MIDI clip. Call map_set again.");
        var clip = Result(read[0]);
        return new ArrangementClipDetail(clipId, Text(clip["name"]), Number(clip["start_time"]), Number(clip["end_time"]),
            Number(clip["start_marker"]), Number(clip["loop_start"]), Number(clip["loop_end"]), IsTrue(clip["looping"]),
            new TimeSignature((int)Number(clip["signature_numerator"]), (int)Number(clip["signature_denominator"])),
            [.. Result(read[1])["notes"]!.AsArray().Select(ToNote)]);
    }

    /// <summary>Live refuses to create a clip in an occupied slot, so nothing is ever overwritten.</summary>
    public async Task CreateClipAsync(int trackIndex, int slotIndex, double lengthBeats, string name, CancellationToken ct = default)
    {
        _clipIds.Remove((trackIndex, slotIndex));
        await BatchAsync(true, ct,
            Call(SlotPath(trackIndex, slotIndex), "create_clip", JsonValue.Create(lengthBeats)),
            Set([.. SlotPath(trackIndex, slotIndex).Select(n => n!.DeepClone()), "clip"], "name", JsonValue.Create(name)));
    }

    private static Note ToNote(JsonNode? n) => new((int)Number(n!["pitch"]), Number(n["start_time"]), Number(n["duration"]), Number(n["velocity"]),
        IsTrue(n["mute"]), Optional(n["probability"]), Optional(n["velocity_deviation"]), Optional(n["release_velocity"]));

    /// <summary>One batch, so it runs inside a single callback in Live with nothing able to interleave.
    /// Live's own duplicate overwrites an occupied target, so the batch first creates and deletes an empty
    /// clip there: Live refuses to create a clip in an occupied slot, which stops the batch before any harm.</summary>
    public async Task DuplicateClipAsync(int trackIndex, int fromSlot, int toSlot, CancellationToken ct = default)
    {
        _clipIds.Remove((trackIndex, toSlot));
        await BatchAsync(true, ct,
            Call(SlotPath(trackIndex, toSlot), "create_clip", JsonValue.Create(4.0)),
            Call(SlotPath(trackIndex, toSlot), "delete_clip"),
            Call(SlotOfClipPath(trackIndex, fromSlot), "duplicate_clip_to", new JsonObject { ["$ref"] = SlotPath(trackIndex, toSlot) }));
    }

    public Task AddNotesAsync(int trackIndex, int slotIndex, IReadOnlyList<Note> notes, CancellationToken ct = default) =>
        SendAsync(Command("clip_write_notes", new JsonObject
        {
            ["clip_path"] = ClipPath(trackIndex, slotIndex),
            ["mode"] = "add",
            ["notes"] = new JsonArray([.. notes.Select(n =>
            {
                var note = new JsonObject
                {
                    ["pitch"] = n.Pitch, ["start_time"] = n.Start, ["duration"] = n.Duration, ["velocity"] = n.Velocity, ["mute"] = n.Mute,
                };
                if (n.Probability is { } probability) note["probability"] = probability;
                if (n.VelocityDeviation is { } deviation) note["velocity_deviation"] = deviation;
                if (n.ReleaseVelocity is { } release) note["release_velocity"] = release;
                return (JsonNode)note;
            })]),
        }), ct);

    public async Task DeleteClipAsync(int trackIndex, int slotIndex, CancellationToken ct = default)
    {
        await SendAsync(Call(SlotOfClipPath(trackIndex, slotIndex), "delete_clip"), ct);
        _clipIds.Remove((trackIndex, slotIndex));
    }

    // ── Paths: by object id when the object was just read, by position otherwise ──

    private JsonArray SlotPath(int trackIndex, int slotIndex) => _trackIds.TryGetValue(trackIndex, out var id)
        ? ["id", JsonNode.Parse(id), "clip_slots", slotIndex]
        : ["live_set", "tracks", trackIndex, "clip_slots", slotIndex];

    private JsonArray ClipPath(int trackIndex, int slotIndex) => _clipIds.TryGetValue((trackIndex, slotIndex), out var id)
        ? ["id", JsonNode.Parse(id)]
        : [.. SlotPath(trackIndex, slotIndex).Select(n => n!.DeepClone()), "clip"];

    /// <summary>The slot that holds the clip that was read, wherever that clip now sits.</summary>
    private JsonArray SlotOfClipPath(int trackIndex, int slotIndex) => _clipIds.TryGetValue((trackIndex, slotIndex), out var id)
        ? ["id", JsonNode.Parse(id), "canonical_parent"]
        : SlotPath(trackIndex, slotIndex);

    // ── Command builders ─────────────────────────────────────────────────────

    private static JsonObject Command(string type, JsonObject parameters) => new() { ["type"] = type, ["params"] = parameters };

    private static JsonObject Get(JsonArray path, string[] properties, bool ids = true)
    {
        var parameters = new JsonObject { ["path"] = path, ["properties"] = new JsonArray([.. properties.Select(p => (JsonNode)p)]) };
        if (!ids) parameters["ids"] = false;
        return Command("lom_get", parameters);
    }

    private static JsonObject Set(JsonArray path, string property, JsonNode value) =>
        Command("lom_set", new JsonObject { ["path"] = path, ["property"] = property, ["value"] = value });

    private static JsonObject Call(JsonArray path, string method, params JsonNode[] args) =>
        Command("lom_call", new JsonObject { ["path"] = path, ["method"] = method, ["args"] = new JsonArray(args) });

    // ── Result readers ───────────────────────────────────────────────────────

    private static JsonObject Result(JsonNode? step) => step?["result"]?.AsObject()
        ?? throw new IOException("The bridge returned a step without a result.");

    private static JsonArray Items(JsonNode? step) => Result(step)["items"]?.AsArray()
        ?? throw new IOException("The bridge returned a list without items.");

    private static string Id(JsonNode node) => node["$id"]?.ToJsonString()
        ?? throw new IOException("The bridge did not return an object id.");

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static bool IsTrue(JsonNode? node) => node?.GetValueKind() == JsonValueKind.True;
    private static double Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number)
        ? number : throw new IOException($"The bridge returned '{node?.ToJsonString() ?? "null"}' where a number was expected.");
    private static double? Optional(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    // ── Transport ────────────────────────────────────────────────────────────

    /// <summary>Runs commands inside one main-thread callback in Live. With stopOnError, any failed step throws.</summary>
    private async Task<JsonArray> BatchAsync(bool stopOnError, CancellationToken ct, params JsonObject[] commands)
    {
        var reply = await SendAsync(Command("batch", new JsonObject
        {
            ["commands"] = new JsonArray([.. commands.Select(c => (JsonNode)c)]),
            ["stop_on_error"] = stopOnError,
        }), ct);
        var results = reply["results"]?.AsArray() ?? throw new IOException("The bridge returned a batch without results.");
        if (stopOnError && (results.Count != commands.Length || results.Any(r => r?["status"]?.ToString() != "success")))
        {
            var failed = results.FirstOrDefault(r => r?["status"]?.ToString() != "success");
            throw new IOException($"Bridge command failed: {failed?["message"]?.ToString() ?? "incomplete batch"}");
        }
        return results;
    }

    private async Task<JsonObject> SendAsync(JsonObject command, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.Timeout ?? TimeSpan.FromSeconds(10));
            try
            {
                if (_client is null) await ConnectAsync(timeout.Token);
                return await ExchangeAsync(command, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // Either way a reply may still be in flight, so this connection cannot be reused.
                Disconnect();
                if (ct.IsCancellationRequested) throw;
                throw new IOException("Timed out waiting for the Ableton bridge. A write may or may not have been applied.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException)
            {
                Disconnect();
                throw;
            }
        }
        finally
        {
            var stamp = ++_useStamp;
            _gate.Release();
            _ = CloseWhenIdleAsync(stamp);
        }
    }

    /// <summary>The remote script has few client slots, so the connection is not held while idle.</summary>
    private async Task CloseWhenIdleAsync(int stamp)
    {
        await Task.Delay(IdleClose);
        await _gate.WaitAsync();
        try { if (stamp == _useStamp) Disconnect(); }
        finally { _gate.Release(); }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        JsonNode session;
        try { session = JsonNode.Parse(await File.ReadAllTextAsync(SessionFile, ct))!; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new TaktverkException(ErrorCodes.AdapterUnavailable,
                $"Cannot read the AbletonMCP session file '{SessionFile}'. Start Ableton Live with the AbletonMCP control surface enabled.");
        }
        var token = session["token"]?.ToString() ?? "";
        var port = (int)(session["port"]?.GetValue<double>() ?? 9877);
        var client = new TcpClient { NoDelay = true };
        try { await client.ConnectAsync(_options.Host, port, ct); }
        catch (OperationCanceledException)
        {
            client.Dispose();
            throw;
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new TaktverkException(ErrorCodes.AdapterUnavailable,
                $"Ableton Live is not answering on {_options.Host}:{port} ({ex.SocketErrorCode}). Start Live with the AbletonMCP control surface enabled.");
        }
        _client = client;
        _stream = client.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false));
        // The token is new at every launch of the script, so its hash separates one opening of a set from the next.
        _launchId = Fingerprint.Hash(token, 16);
        try { _scriptInfo = await ExchangeAsync(Command("hello", new JsonObject { ["token"] = token }), ct); }
        catch (InvalidOperationException ex)
        {
            Disconnect();
            throw new TaktverkException(ErrorCodes.AdapterUnavailable, $"The AbletonMCP remote script refused the connection: {ex.Message}");
        }
        catch (IOException)
        {
            Disconnect();
            throw new TaktverkException(ErrorCodes.AdapterUnavailable,
                "The AbletonMCP remote script closed the connection during the handshake. It accepts at most 8 clients at a time: "
                + "close other sessions or stale mcp-server-ableton-live processes (or restart Live), then try again.");
        }
    }

    private async Task<JsonObject> ExchangeAsync(JsonObject command, CancellationToken ct)
    {
        var id = ++_nextId;
        command["id"] = id;
        await _stream!.WriteAsync(Encoding.UTF8.GetBytes(command.ToJsonString() + "\n"), ct);
        while (true)
        {
            var line = await _reader!.ReadLineAsync(ct) ?? throw new IOException("The Ableton bridge closed the connection.");
            if (JsonNode.Parse(line) is not JsonObject reply || reply["id"]?.GetValue<int>() != id) continue;
            if (reply["status"]?.ToString() != "success")
                throw new InvalidOperationException($"Ableton bridge error: {reply["message"]?.ToString() ?? "unknown error"}");
            return reply["result"]?.AsObject() ?? [];
        }
    }

    private void Disconnect()
    {
        _client?.Dispose();
        (_client, _stream, _reader) = (null, null, null);
    }

    public void Dispose() => Disconnect();
}
