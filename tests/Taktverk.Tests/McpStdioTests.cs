using System.Text.Json;
using ModelContextProtocol.Client;
using Xunit.Abstractions;

namespace Taktverk.Tests;

/// <summary>Case H: a general MCP client starts the server in fixture mode over stdio and runs the whole
/// read → preview → apply → read-back flow with no Live, no Claude and no user files.</summary>
public sealed class McpStdioTests(ITestOutputHelper output)
{
    [Fact]
    public async Task H_A_generic_mcp_client_can_list_tools_and_run_the_full_flow()
    {
        var work = Directory.CreateTempSubdirectory("taktverk-mcp-");
        try
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "taktverk",
                Command = "dotnet",
                Arguments =
                [
                    Path.Combine(AppContext.BaseDirectory, "Taktverk.Server.dll"),
                    "--adapter", "fixture",
                    "--fixture", Fixtures.PathOf("acceptance-perc.json"),
                    "--journal", Path.Combine(work.FullName, "journal.db"),
                ],
            });
            await using var client = await McpClient.CreateAsync(transport);

            output.WriteLine($"Negotiated MCP protocol revision: {client.NegotiatedProtocolVersion}");
            Assert.False(string.IsNullOrEmpty(client.NegotiatedProtocolVersion));

            var tools = await client.ListToolsAsync();
            Assert.Equal(
                ["analyze_audio", "analyze_low_end", "apply_plan", "compare_audio", "get_capabilities", "get_operation", "inspect_clip", "inspect_device", "inspect_set", "map_set", "preview_variation", "restore_operation"],
                tools.Select(t => t.Name).Order());
            Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));

            var set = await CallAsync(client, "inspect_set");
            var setRef = set.GetProperty("setRef").GetString()!;
            Assert.Equal(145, set.GetProperty("tempo").GetDouble());
            var track = set.GetProperty("tracks")[0];
            var clipRef = track.GetProperty("clips")[0].GetProperty("clipRef").GetString()!;
            var slots = await CallAsync(client, "inspect_set", new() { ["scope"] = "slots", ["trackRef"] = track.GetProperty("trackRef").GetString() });
            var slotRef = slots.GetProperty("slots")[1].GetProperty("slotRef").GetString()!;

            var preview = await CallAsync(client, "preview_variation", new()
            {
                ["setRef"] = setRef,
                ["sourceClipRef"] = clipRef,
                ["targetSlotRef"] = slotRef,
                ["recipe"] = new Dictionary<string, object?>
                {
                    ["name"] = "ghost_notes",
                    ["placements"] = new object[]
                    {
                        new Dictionary<string, object?> { ["bar"] = 4, ["beat"] = 3.5, ["velocity"] = 45 },
                        new Dictionary<string, object?> { ["bar"] = 4, ["beat"] = 4.5, ["velocity"] = 55 },
                    },
                },
            });
            Assert.Equal(18, preview.GetProperty("diff").GetProperty("noteCountAfter").GetInt32());

            var applied = await CallAsync(client, "apply_plan", new() { ["planId"] = preview.GetProperty("planId").GetString(), ["requestId"] = "mcp-1" });
            Assert.Equal("applied", applied.GetProperty("status").GetString());

            var copy = await CallAsync(client, "inspect_clip", new() { ["setRef"] = setRef, ["clipRef"] = applied.GetProperty("createdClipRef").GetString() });
            Assert.Equal(18, copy.GetProperty("noteCount").GetInt32());

            // Errors are structured, not exceptions.
            var error = await CallRawAsync(client, "inspect_clip", new() { ["setRef"] = setRef, ["clipRef"] = "clip:nope" });
            Assert.Equal("stale_reference", error.GetProperty("error").GetProperty("code").GetString());

            // The map shares references with inspect_set.
            var map = await CallAsync(client, "map_set");
            Assert.Equal(setRef, map.GetProperty("setRef").GetString());
            Assert.Equal(2, map.GetProperty("trackCount").GetInt32());

            // The audio tools work on local files, without the adapter.
            var wav = Path.Combine(work.FullName, "tone.wav");
            Taktverk.Core.Audio.WavFile.Write(wav, 48000, [AudioTests.Sine(1000, 0.5, 1.0)]);
            var audio = await CallAsync(client, "analyze_audio", new() { ["path"] = wav });
            Assert.Equal(-9.03, audio.GetProperty("overall").GetProperty("rmsDbfs").GetDouble(), 1);
            var missing = await CallRawAsync(client, "analyze_audio", new() { ["path"] = Path.Combine(work.FullName, "missing.wav") });
            Assert.Equal("invalid_argument", missing.GetProperty("error").GetProperty("code").GetString());
        }
        finally { work.Delete(true); }
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        var envelope = await CallRawAsync(client, tool, arguments);
        Assert.False(envelope.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null, envelope.ToString());
        return envelope.GetProperty("result");
    }

    private static async Task<JsonElement> CallRawAsync(McpClient client, string tool, Dictionary<string, object?>? arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.NotNull(result.StructuredContent);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }
}
