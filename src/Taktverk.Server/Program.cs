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
// Each option can also be given as an environment variable: TAKTVERK_ADAPTER, TAKTVERK_FIXTURE,
// TAKTVERK_FIXTURE_STATE, TAKTVERK_JOURNAL, TAKTVERK_SESSION_FILE.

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

builder.Services.AddSingleton(adapter);
builder.Services.AddSingleton(new Journal(journalPath));
builder.Services.AddSingleton<TaktverkEngine>();
builder.Services
    .AddMcpServer(options => options.ServerInfo = new Implementation { Name = "taktverk", Version = TaktverkEngine.ServerVersion })
    .WithStdioServerTransport()
    .WithTools<TaktverkTools>()
    .WithTools<AudioTools>();

await builder.Build().RunAsync();
return 0;
