# Contributing

## Build and test

You need the .NET SDK 10. No Ableton Live, MCP client account or private files are required.

```sh
dotnet test --filter "Category!=Live"
```

That builds everything and runs the suite: the acceptance cases against synthetic fixtures, the full flow through a real MCP stdio connection, and the Live adapter against a protocol fake. CI runs the same command on a clean machine.

Tests that need a running Ableton Live carry the trait `Category=Live` and are skipped unless `TAKTVERK_LIVE=1` is set. See the README for how to run them and never point them at a music project you care about.

## Layout

- `src/Taktverk.Core`: models, references, the recipe, the journal, the engine, and the two adapters (`FixtureAdapter`, `AbletonMcpBridgeAdapter`).
- `src/Taktverk.Server`: the MCP stdio server; thin wrappers over the engine.
- `tests/Taktverk.Tests`: tests. `fixtures/`: synthetic sets as JSON.

## Ground rules

- The engine reaches Live only through `ILiveAdapter`. Bridge-specific command names stay inside the adapter.
- Preview never writes. Every write path journals first, verifies by reading back and has a test with an injected fault.
- A capability an adapter cannot actually perform must not be reported. Unsupported requests fail with a structured error and zero writes.
- The core is client- and genre-neutral: no assumptions about drums, plugins or tempo. Add a fixture that shows a new case.
- New tool surface needs a scenario that requires it.
- Never commit private material: real sets, audio, journals, artist profiles, local paths, tokens.
