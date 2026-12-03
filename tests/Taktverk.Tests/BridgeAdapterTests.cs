using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taktverk.Core;

namespace Taktverk.Tests;

/// <summary>Runs the engine through AbletonMcpBridgeAdapter against a small stand-in for the AbletonMCP
/// remote script. This checks that the adapter speaks the protocol as read from the script's source;
/// it is not a substitute for verification against a running Live.</summary>
public sealed class BridgeAdapterTests
{
    [Fact]
    public async Task Engine_runs_the_acceptance_flow_through_the_bridge_protocol()
    {
        var work = Directory.CreateTempSubdirectory("taktverk-bridge-");
        using var bridge = new FakeBridge(Fixtures.PathOf("acceptance-perc.json"), work.FullName);
        using var adapter = new AbletonMcpBridgeAdapter(new BridgeOptions(SessionFile: bridge.SessionFile));
        using var journal = new Journal(Path.Combine(work.FullName, "journal.db"));
        try
        {
            var engine = new TaktverkEngine(adapter, journal);

            var capabilities = await engine.GetCapabilitiesAsync();
            Assert.Equal("12.4.16", capabilities.Adapter.Versions["live"]);
            Assert.Equal("2.1.0", capabilities.Adapter.Versions["remoteScript"]);

            var set = await engine.InspectSetAsync();
            Assert.Equal(145, set.Tempo);
            Assert.Equal("4/4", set.TimeSignature);
            var track = set.Tracks!.Single(t => t.Name == "Drums A");
            Assert.Equal(["Drum Rack"], track.Devices);
            var slots = await engine.InspectSetAsync("slots", track.TrackRef);
            Assert.Null(slots.Slots![1].Clip);

            var plan = await engine.PreviewVariationAsync(set.SetRef, track.Clips.Single().ClipRef, slots.Slots[1].SlotRef,
                new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 3.5, 45), new Placement(4, 4.5, 55)]));
            Assert.Equal(0, bridge.Writes);

            var applied = await engine.ApplyPlanAsync(plan.PlanId, "bridge-1");
            Assert.Equal(OperationStatus.Applied, applied.Status);
            Assert.Equal(2, bridge.Writes);
            Assert.Equal(18, (await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!)).NoteCount);

            var restored = await engine.RestoreOperationAsync("bridge-1");
            Assert.Equal(OperationStatus.Restored, restored.Status);
            Assert.Equal(3, bridge.Writes);

            // The duplicate is guarded inside the bridge: an occupied target is refused and left intact,
            // even though the fake (like Live) would overwrite it on a bare duplicate.
            var again = await engine.PreviewVariationAsync(set.SetRef, track.Clips.Single().ClipRef, slots.Slots[1].SlotRef,
                new RecipeRequest(GhostNotesRecipe.Name, Placements: [new Placement(4, 3.5, 45)]));
            await engine.ApplyPlanAsync(again.PlanId, "bridge-2");
            var occupant = (await adapter.ReadClipAsync(0, 1))!;
            await Assert.ThrowsAsync<IOException>(() => adapter.DuplicateClipAsync(0, 0, 1));
            Assert.Equal(Fingerprint.Of(occupant), Fingerprint.Of((await adapter.ReadClipAsync(0, 1))!));
            Assert.Equal(occupant.Id, (await adapter.ReadClipAsync(0, 1))!.Id);

            // A new launch of the script issues a new token: old references must stop resolving.
            bridge.Relaunch();
            adapter.Dispose();
            var ex = await Assert.ThrowsAsync<TaktverkException>(() => engine.InspectClipAsync(set.SetRef, track.Clips.Single().ClipRef));
            Assert.Equal(ErrorCodes.SetChanged, ex.Code);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            work.Delete(true);
        }
    }

    [Fact]
    public async Task A_missing_session_file_is_reported_as_adapter_unavailable()
    {
        using var adapter = new AbletonMcpBridgeAdapter(new BridgeOptions(SessionFile: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));
        var ex = await Assert.ThrowsAsync<TaktverkException>(() => adapter.ReadSetAsync());
        Assert.Equal(ErrorCodes.AdapterUnavailable, ex.Code);
        Assert.Contains(await adapter.DescribeAsync() is var info ? info.Limitations : [], l => l.StartsWith("Not connected"));
    }
}

/// <summary>Implements just the commands the adapter uses: hello, batch, lom_get, lom_call, clip_get_notes, clip_write_notes.</summary>
internal sealed class FakeBridge : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly FixtureFile _set;
    private readonly Dictionary<object, int> _ids = new(ReferenceEqualityComparer.Instance);
    private string _token = "";

    public string SessionFile { get; }
    public int Writes { get; private set; }

    public FakeBridge(string fixturePath, string folder)
    {
        _set = JsonSerializer.Deserialize<FixtureFile>(File.ReadAllText(fixturePath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        SessionFile = Path.Combine(folder, "live-session.json");
        _listener.Start();
        Relaunch();
        _ = AcceptAsync();
    }

    public void Relaunch()
    {
        _token = Guid.NewGuid().ToString("N");
        File.WriteAllText(SessionFile, new JsonObject
        {
            ["port"] = ((IPEndPoint)_listener.LocalEndpoint).Port, ["token"] = _token, ["script_version"] = "2.1.0", ["protocol_version"] = 2,
        }.ToJsonString());
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var authenticated = false;
        while (await reader.ReadLineAsync(_stop.Token) is { } line)
        {
            var request = JsonNode.Parse(line)!.AsObject();
            JsonObject reply;
            try
            {
                var type = request["type"]!.ToString();
                var parameters = request["params"]?.AsObject() ?? [];
                JsonNode result;
                if (type == "hello")
                {
                    if (parameters["token"]?.ToString() != _token) throw new InvalidOperationException("Invalid session token.");
                    authenticated = true;
                    result = new JsonObject { ["script_version"] = "2.1.0", ["protocol_version"] = 2 };
                }
                else if (!authenticated) throw new InvalidOperationException("Authentication required");
                else lock (_set) result = Run(type, parameters);
                reply = new JsonObject { ["status"] = "success", ["result"] = result };
            }
            catch (Exception ex) { reply = new JsonObject { ["status"] = "error", ["message"] = ex.Message }; }
            reply["id"] = request["id"]?.DeepClone();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
        }
    }

    private JsonNode Run(string type, JsonObject p)
    {
        switch (type)
        {
            case "batch":
                var results = new JsonArray();
                foreach (var command in p["commands"]!.AsArray())
                {
                    var step = new JsonObject { ["index"] = results.Count, ["type"] = command!["type"]!.ToString() };
                    try { step["result"] = Run(command["type"]!.ToString(), command["params"]!.AsObject()); step["status"] = "success"; }
                    catch (Exception ex) { step["status"] = "error"; step["message"] = ex.Message; }
                    results.Add(step);
                    if (step["status"]!.ToString() == "error" && p["stop_on_error"]?.GetValue<bool>() != false) break;
                }
                return new JsonObject { ["results"] = results };
            case "lom_get":
                var target = Resolve(p["path"]!.AsArray());
                var properties = p["properties"]!.AsArray().Select(x => x!.ToString()).ToArray();
                var ids = p["ids"]?.GetValue<bool>() != false;
                return target is System.Collections.IEnumerable list and not string
                    ? new JsonObject { ["items"] = new JsonArray([.. list.Cast<object?>().Select(i => (JsonNode)Pick(i, properties, ids))]) }
                    : Pick(target, properties, ids);
            case "lom_call":
                var path = p["path"]!.AsArray();
                var method = p["method"]!.ToString();
                if (path[0]!.ToString() == "live_app")
                    return new JsonObject { ["method"] = method, ["result"] = method switch { "get_major_version" => 12, "get_minor_version" => 4, _ => 16 } };
                var (slots, slot) = SlotAt(path);
                if (method == "duplicate_clip_to")
                {
                    var (targetSlots, to) = SlotAt(p["args"]![0]!["$ref"]!.AsArray());
                    var source = slots[slot] ?? throw new InvalidOperationException("No clip in that slot");
                    // Like Live: an occupied target is silently overwritten.
                    targetSlots[to] = new FixtureClip { Id = "copy" + Writes, Name = source.Name, Length = source.Length, Notes = [.. source.Notes] };
                }
                else if (method == "create_clip")
                {
                    if (slots[slot] is not null) throw new InvalidOperationException("This clip slot already has a clip");
                    slots[slot] = new FixtureClip { Id = "new" + Writes, Name = "", Length = p["args"]![0]!.GetValue<double>() };
                    _guardDelete = true;
                    return new JsonObject { ["method"] = method, ["result"] = null };
                }
                else if (method == "delete_clip")
                {
                    if (slots[slot] is null) throw new InvalidOperationException("No clip in that slot");
                    slots[slot] = null;
                    // The create/delete pair that guards a duplicate is not counted as a write of its own.
                    if (_guardDelete) { _guardDelete = false; return new JsonObject { ["method"] = method, ["result"] = null }; }
                }
                else throw new InvalidOperationException("Object has no method '" + method + "'");
                Writes++;
                return new JsonObject { ["method"] = method, ["result"] = null };
            case "clip_get_notes":
                var clip = ClipAt(p);
                return new JsonObject
                {
                    ["notes"] = new JsonArray([.. clip.Notes.Select(n => (JsonNode)new JsonObject
                    {
                        ["note_id"] = 1, ["pitch"] = n.Pitch, ["start_time"] = n.Start, ["duration"] = n.Duration, ["velocity"] = n.Velocity,
                        ["mute"] = n.Mute, ["probability"] = 1.0, ["velocity_deviation"] = 0.0, ["release_velocity"] = 64.0,
                    })]),
                };
            case "clip_write_notes":
                if (p["mode"]!.ToString() != "add") throw new InvalidOperationException("unsupported mode");
                ClipAt(p).Notes.AddRange(p["notes"]!.AsArray().Select(n => new Note(
                    n!["pitch"]!.GetValue<int>(), n["start_time"]!.GetValue<double>(), n["duration"]!.GetValue<double>(), n["velocity"]!.GetValue<double>())));
                Writes++;
                return new JsonObject { ["mode"] = "add" };
            default:
                throw new InvalidOperationException("Unknown command: " + type);
        }
    }

    private bool _guardDelete;

    private FixtureClip ClipAt(JsonObject p)
    {
        if (p["clip_path"] is JsonArray path)
            return path.Count == 2 ? (FixtureClip)ById(path[1]!) : SlotAt([.. path.Take(path.Count - 1).Select(t => t!.DeepClone())]) is var (slots, slot) && slots[slot] is { } found
                ? found : throw new InvalidOperationException("No clip in that slot");
        return _set.Tracks[p["track_index"]!.GetValue<int>()].Slots[p["clip_index"]!.GetValue<int>()] ?? throw new InvalidOperationException("No clip in that slot");
    }

    private object ById(JsonNode id) => _ids.FirstOrDefault(pair => pair.Value == id.GetValue<int>()).Key
        ?? throw new InvalidOperationException("Unknown id " + id);

    /// <summary>Resolves the three slot path shapes the adapter uses.</summary>
    private (List<FixtureClip?> Slots, int Slot) SlotAt(JsonArray path)
    {
        if (path[0]!.ToString() != "id")
            return (_set.Tracks[path[2]!.GetValue<int>()].Slots, path[4]!.GetValue<int>());
        var target = ById(path[1]!);
        if (target is FixtureTrack track) return (track.Slots, path[3]!.GetValue<int>());
        if (path[2]!.ToString() != "canonical_parent") throw new InvalidOperationException("Unsupported path");
        foreach (var candidate in _set.Tracks)
        {
            var index = candidate.Slots.FindIndex(c => ReferenceEquals(c, target));
            if (index >= 0) return (candidate.Slots, index);
        }
        throw new InvalidOperationException("The clip no longer exists");
    }

    private object? Resolve(JsonArray path)
    {
        var tokens = path.Select(t => t!.ToString()).ToArray();
        if (tokens[0] != "live_set") throw new InvalidOperationException("Unknown root");
        if (tokens.Length == 1) return _set;
        if (tokens[1] == "scenes") return _set.Scenes;
        if (tokens.Length == 2) return _set.Tracks;
        var track = _set.Tracks[int.Parse(tokens[2])];
        if (tokens[3] == "devices") return track.Devices.Select(d => new Device(d)).ToList();
        if (tokens.Length == 4) return track.Slots.Select(s => new Slot(s)).ToList();
        var slot = track.Slots[int.Parse(tokens[4])];
        return tokens.Length == 5 ? new Slot(slot) : slot;
    }

    private sealed record Device(string Name);
    private sealed record Slot(FixtureClip? Clip);

    private JsonObject Pick(object? target, string[] properties, bool ids)
    {
        var picked = new JsonObject();
        foreach (var property in properties)
        {
            picked[property] = (target, property) switch
            {
                (FixtureFile s, "tempo") => s.Tempo,
                (FixtureFile s, "signature_numerator") => s.Signature[0],
                (FixtureFile s, "signature_denominator") => s.Signature[1],
                (FixtureFile s, "name") => s.Name,
                (FixtureFile, "file_path") => "/fake/acceptance.als",
                (FixtureScene s, "name") => s.Name,
                (FixtureTrack t, "name") => t.Name,
                (FixtureTrack t, "has_midi_input") => t.Kind == "midi",
                (FixtureTrack, "is_foldable") => false,
                (Device d, "name") => d.Name,
                (Slot s, "has_clip") => s.Clip is not null,
                (FixtureClip c, "name") => c.Name,
                (FixtureClip c, "length" or "loop_end" or "end_marker") => c.Length,
                (FixtureClip, "loop_start" or "start_marker") => 0.0,
                (FixtureClip, "looping" or "is_midi_clip") => true,
                (FixtureClip, "signature_numerator" or "signature_denominator") => 4,
                _ => new JsonObject { ["$error"] = "no such property" },
            };
        }
        if (ids && target is not null and not Slot and not Device)
        {
            if (!_ids.TryGetValue(target, out var id)) _ids[target] = id = 1000 + _ids.Count;
            picked["$id"] = id;
        }
        return picked;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
