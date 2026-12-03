using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Taktverk.Core;
using Taktverk.Server;

// Taktverk MCP server (stdio).
//   --adapter ableton-mcp            (default) talk to a running Live through the AbletonMCP remote script
//   --adapter fixture --fixture <file.json> [--fixture-state <file.json>]
//   --journal <file.db>              (default ~/.taktverk/journal.db)
//   --session-file <file.json>       override the AbletonMCP session file location
//   --library-index <file.json>      (default library-index.json beside the journal)
//   --profile <file.json>            (default artist-profile.json beside the journal)
//   --project-notes <file.json>      (default project-notes.json beside the journal)
// Each option can also be given as an environment variable: TAKTVERK_ADAPTER, TAKTVERK_FIXTURE,
// TAKTVERK_FIXTURE_STATE, TAKTVERK_JOURNAL, TAKTVERK_SESSION_FILE, TAKTVERK_LIBRARY_INDEX,
// TAKTVERK_PROFILE, TAKTVERK_PROJECT_NOTES.

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

string? Setting(string name) =>
    builder.Configuration[name] ?? Environment.GetEnvironmentVariable("TAKTVERK_" + name.Replace('-', '_').ToUpperInvariant());

var adapterName = Setting("adapter") ?? "ableton-mcp";
ILiveAdapter adapter;
switch (adapterName)
{
    case "fixture":
        var fixture = Setting("fixture");
        if (string.IsNullOrEmpty(fixture))
        {
            Console.Error.WriteLine("taktverk: --adapter fixture needs --fixture <file.json>.");
            return 2;
        }
        adapter = FixtureAdapter.Load(fixture, Setting("fixture-state"));
        break;
    case "ableton-mcp":
        adapter = new AbletonMcpBridgeAdapter(new BridgeOptions(SessionFile: Setting("session-file")));
        break;
    default:
        Console.Error.WriteLine($"taktverk: unknown adapter '{adapterName}'. Use 'ableton-mcp' or 'fixture'.");
        return 2;
}

var journalPath = Setting("journal")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".taktverk", "journal.db");

var dataFolder = Path.GetDirectoryName(Path.GetFullPath(journalPath)) ?? ".";

builder.Services.AddSingleton(adapter);
builder.Services.AddSingleton(new Journal(journalPath));
builder.Services.AddSingleton(new LibraryIndex(Setting("library-index") ?? Path.Combine(dataFolder, "library-index.json")));
builder.Services.AddSingleton(new ProfileStore(
    Setting("profile") ?? Path.Combine(dataFolder, "artist-profile.json"),
    Setting("project-notes") ?? Path.Combine(dataFolder, "project-notes.json"), adapter));
builder.Services.AddSingleton<TaktverkEngine>();
// The output schemas list every property as required, so a null must be written as null, not left out:
// clients that validate structured content against the schema reject an answer with a missing property.
var toolJson = new JsonSerializerOptions(ModelContextProtocol.McpJsonUtilities.DefaultOptions)
{
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
};

builder.Services
    .AddMcpServer(options => options.ServerInfo = new Implementation { Name = "taktverk", Version = TaktverkEngine.ServerVersion })
    .WithStdioServerTransport()
    .WithTools<TaktverkTools>(toolJson)
    .WithTools<AudioTools>(toolJson)
    .WithTools<LibraryTools>(toolJson)
    .WithTools<ProfileTools>(toolJson);

await builder.Build().RunAsync();
return 0;
