# Taktverk

A local production assistant for Ableton Live. Taktverk is an MCP server that lets an AI client read a Live set, preview a musical change as a note diff, apply it as a **separate variation** next to the original, verify the result and take it back. It also measures exported audio: where kick and sub overlap, and what changed between two exports.

It is deliberately small: a few tools that give correct answers about a real set, instead of a large tool library.

> **Status: v0.1 pre-release.** The engine, the MCP server, the synthetic fixture adapter and the audio analysis are covered by the test suite. The Ableton Live adapter has passed the basic read, apply and restore flow against one Live installation, see [Verified combinations](#verified-combinations).

## What v0.1 does

- Reads the open set: tempo, time signature, tracks, devices, Session clips and their notes.
- Finds a specific clip even when several clips share a name. References carry ids, never bare names or indices.
- One recipe, `ghost_notes`: copy a four-bar 4/4 Session MIDI clip to an empty slot on the same track and add a few soft notes on a pitch the clip already uses. Give exact positions, or let a seed pick free grid positions in the last bar.
- `preview_variation` makes no writes. `apply_plan` re-checks every precondition, journals the request before the first write and reads the result back.
- A repeated `requestId` never writes twice, also after a server restart. After a timeout the outcome is reconciled against the set, never retried blindly.
- `restore_operation` deletes the created clip only while it still matches the receipt (notes, timing and name). If you have edited those, it is left alone. Changes to colour, envelopes or launch settings are not detected.

Audio analysis works on WAV files you export, without Live:

- `analyze_audio`: sample peak, true peak, RMS, integrated loudness, stereo correlation and level in seven frequency bands, for the whole passage and per time window.
- `analyze_low_end`: given a kick stem, a sub stem and optionally the mix of the same passage, the time intervals where both stems have energy in the same low band, whether they reinforce or cancel, how the mix differs from their sum, and how the low end develops after each kick.
- `compare_audio`: an A/B of two exports of the same passage, with the change per band and window, the residual, and the gain that level-matches them for listening.
- Length and timing are checked first and deviations are reported, never corrected. Every result states its units, bands, windows and method. An overlap is reported as a measurement; whether it is a problem is yours to judge by listening.

A read-only map of the set goes beyond Session clips:

- `map_set`: the producer's locators, sections proposed from where Arrangement clips start and end (kept apart and marked as derived), and per track its group, Arrangement clips and device chain including racks. Return tracks and the master are included.
- `inspect_device`: the parameters of one device with a reference, value, range, automation state and the value as Live displays it. Two devices with the same name have different references.

Two more changes follow the same preview, apply, verify and restore flow:

- `preview_transition`: reads 4, 8 or 16 bars of one MIDI track's Arrangement that end where a new section starts, and plans a transition as a **new Session clip** in an empty slot on the same track. `thin_out` removes the weakest notes, a quarter, half and three quarters per bar in the last three quarters of the stretch; `build_up` adds repeats on one pitch, denser and louder towards the end. Nothing is random, and the Arrangement itself is never changed: listen to the clip in Session View and drag it to the Arrangement if you keep it.
- `preview_parameter_change`: one device parameter, with the value before and after as Live displays them. It is refused when the parameter is automated, disabled, missing or the value is outside its range. `restore_operation` sets the old value back while the parameter still holds the applied value.

A local library index lets sounds be suggested with their source:

- `index_library`: indexes the preset and sample folders you name, and only those. It reads file names, sizes and paths, never file content, and keeps the index on your computer beside the journal.
- `search_library`: every hit states its source folder and path, whether the file still exists, and how many entries share its name, so you choose between presets with the same name and a preset that was moved after indexing is reported as missing rather than suggested.

An optional artist profile and project-local workflows:

- `get_profile` and `save_preference`: a hand-editable profile and notes per set. They offer starting points only; the open set's tempo and an explicit request always come first.
- Seven Claude Code skills in `.claude/skills/` for groove variation, low end, arrangement, sound design, mixdown, reference analysis and premaster. See [Workflows and the artist profile](#workflows-and-the-artist-profile).

Not in v0.1: writing to the Arrangement, changing automation, loading a preset or sample into Live, capturing audio from Live, other time signatures.

Taktverk works with Ableton Live only. External hardware and other DAWs are outside its scope.

## Requirements

- [.NET SDK 10](https://dotnet.microsoft.com/download) to build and test. Nothing else for the fixture mode.
- For Live: Ableton Live 12 and the separately installed [AbletonMCP remote script](https://github.com/wstierhout/ableton-live-mcp) (see [Using it with Ableton Live](#using-it-with-ableton-live)).

## Quick start without Live (fixture mode)

```sh
git clone <this repository> taktverk && cd taktverk
dotnet test --filter "Category!=Live"
dotnet publish src/Taktverk.Server -c Release -o dist/taktverk
```

Start the server on a synthetic set from any MCP client that speaks stdio:

```sh
dotnet dist/taktverk/Taktverk.Server.dll --adapter fixture --fixture fixtures/acceptance-perc.json \
  --fixture-state .taktverk/fixture-state.json --journal .taktverk/fixture-journal.db
```

For example with the MCP Inspector:

```sh
npx @modelcontextprotocol/inspector dotnet dist/taktverk/Taktverk.Server.dll \
  --adapter fixture --fixture fixtures/acceptance-perc.json --journal .taktverk/fixture-journal.db
```

Then call `inspect_set`, `preview_variation`, `apply_plan` and `inspect_clip`. The audio tools take the absolute path of any local WAV file and work in either adapter mode. With `--fixture-state` the changed set survives a restart; delete that file to start over.

Fixtures: `acceptance-perc.json` (145 BPM, two tracks with a clip named "Perc"), `piano-verse.json` (82 BPM melodic clip), `waltz-no-duplicate.json` (3/4 with duplication switched off, to show how limits are reported), `arrangement-map.json` (locators, a group, Arrangement clips with notes and a rack with parameters, for `map_set`, `inspect_device`, `preview_transition` and `preview_parameter_change`).

## Using it with Ableton Live

1. Install the AbletonMCP remote script as its own project describes and enable the **AbletonMCP** control surface in Live's settings. Taktverk does not ship or modify it. It connects to the script's local port and authenticates with the per-launch token the script writes to `~/.ableton-mcp/live-session.json`.
2. Build Taktverk: `dotnet publish src/Taktverk.Server -c Release -o dist/taktverk`.
3. Register the server with your MCP client. Copy [`.mcp.json.example`](.mcp.json.example) to `.mcp.json` in the project you start the client from and replace the placeholder path. In Claude Code, restart the session and approve the server.
4. Open a **separate test copy** of a set first. Ask, for example: *"Read my set. On the first track, make a four-bar variation of Perc in scene 2 with two ghost notes on the same hi-hat at bar 4 beat 3-and and 4-and. Show me what will change."*

Taktverk can run beside the AbletonMCP project's own MCP server. The remote script accepts at most 8 clients, so Taktverk releases its connection after two idle seconds. If connections are refused, close stale `mcp-server-ableton-live` processes or restart Live.

To listen: the original and the variation are on the same track, so launching one clip stops the other.

To check the low end, export the passage as described in [`docs/audio-export.md`](docs/audio-export.md) and ask, for example: *"Where do kick and sub overlap in these eight bars at 145 BPM?"* with the three file paths.

### Options

| Option | Environment variable | Default |
|---|---|---|
| `--adapter ableton-mcp\|fixture` | `TAKTVERK_ADAPTER` | `ableton-mcp` |
| `--fixture <file>` | `TAKTVERK_FIXTURE` | none (required for the fixture adapter) |
| `--fixture-state <file>` | `TAKTVERK_FIXTURE_STATE` | none (changes are kept in memory) |
| `--journal <file>` | `TAKTVERK_JOURNAL` | `~/.taktverk/journal.db` |
| `--library-index <file>` | `TAKTVERK_LIBRARY_INDEX` | `library-index.json` beside the journal |
| `--profile <file>` | `TAKTVERK_PROFILE` | `artist-profile.json` beside the journal |
| `--project-notes <file>` | `TAKTVERK_PROJECT_NOTES` | `project-notes.json` beside the journal |
| `--session-file <file>` | `TAKTVERK_SESSION_FILE` | `~/.ableton-mcp/live-session.json` |

With no options Taktverk needs no configuration: tempo, time signature, tracks and devices are read from the open set.

## Tools

Every tool returns `{ "result": … }` or `{ "error": { "code", "message", "details" } }` as structured content, with a published output schema.

| Tool | Input | Output |
|---|---|---|
| `get_capabilities` | none | adapter, versions, supported operations, recipes, conventions, limitations |
| `inspect_set` | `scope` (`tracks`\|`slots`), `trackRef`, `cursor`, `limit` | `setRef`, tempo, time signature, a page of tracks or slots with references, `nextCursor` |
| `inspect_clip` | `setRef`, `clipRef`, `includeNotes`, `noteLimit` | position, loop, fingerprint, pitches used, notes |
| `preview_variation` | `setRef`, `sourceClipRef`, `targetSlotRef`, `recipe`, `seed` | `planId`, preconditions, note diff, steps, expected result. No writes |
| `preview_transition` | `setRef`, `trackRef`, `targetSlotRef`, `endBar`, `style`, `bars`, `pitch` | `planId`, preconditions, source stretch, notes removed and added per bar, steps |
| `preview_parameter_change` | `setRef`, `deviceRef`, `parameterRef`, `value` | `planId`, preconditions, device path, value and display before and after |
| `index_library` | `folders` | per folder: presets, samples, skipped files; names shared by several presets |
| `search_library` | `query`, `kind`, `cursor`, `limit` | hits with source folder, relative path, `exists` and `sameNameCount`, `nextCursor` |
| `get_profile` | none | artist profile, notes for the open set, which tempo applies and why |
| `save_preference` | `text`, `scope` (`artist`\|`project`) | the file written, whether the sentence was new, the stored entries |
| `apply_plan` | `planId`, `requestId` | `applied` / `conflict` / `partial` / `unknown` / `failed`, step status, created reference or parameter outcome |
| `get_operation` | `requestId` | recorded status reconciled against the set, whether restore is available |
| `restore_operation` | `requestId` | `restored`, or a `conflict` error if the created clip or the parameter was changed since |
| `map_set` | `cursor`, `limit`, `includeDevices` | `setRef`, locators, proposed sections, a page of tracks with group, Arrangement clips and device chain, `nextCursor` |
| `inspect_device` | `setRef`, `deviceRef`, `query`, `cursor`, `limit` | device identity and path, a page of parameters with `parameterRef`, value, range, automation and display value |
| `analyze_audio` | `path`, `tempo`, `beatsPerBar`, `windowSeconds`, `startSeconds`, `durationSeconds`, `maxWindows` | file facts, method, overall levels, loudness, correlation, level and correlation per band, a list of windows |
| `analyze_low_end` | `kickPath`, `subPath`, `mixPath`, `tempo`, `beatsPerBar`, `thresholdDbfs`, `maxIntervals` | alignment report, kick onsets, overlap intervals per low band, interaction, mix versus sum, levels after onset |
| `compare_audio` | `beforePath`, `afterPath`, `tempo`, `beatsPerBar`, `windowSeconds`, `maxWindows` | alignment report, change in peak, RMS, loudness, correlation and each band, per-window changes, residual, listening gain, uncertainty |

Conventions: positions and lengths are quarter-note beats from the clip start; bar and beat are 1-based; pitch is MIDI 0–127 with C4 = 60 (Live's piano roll labels the same key C3); velocity is 1–127. A `setRef` and everything issued under it is valid for one opening of a set. Arrangement positions are beats from the start of the timeline; their bar and seconds assume the set's current tempo and time signature throughout. Audio levels are dBFS (a full-scale sine reads -3.01 dBFS RMS, -120 means silence), times are seconds from the start of the file, and bar and beat assume the file starts on bar 1 beat 1 at the tempo you give. Audio files are WAV, PCM 8/16/24/32 bit or float 32/64 bit, at most 300 s per call; results name files without their folder.

Error codes: `adapter_unavailable`, `invalid_argument`, `invalid_reference`, `stale_reference`, `ambiguous_reference`, `set_changed`, `unsupported`, `invalid_recipe`, `target_occupied`, `plan_not_found`, `request_id_reused`, `operation_not_found`, `conflict`, `internal_error`.

The same operations are available as a typed C# library (`Taktverk.Core.TaktverkEngine`) for composing them in code.

## Workflows and the artist profile

[`.claude/skills/`](.claude/skills) holds project-local Claude Code skills. Each one states its input, the order of tool calls, when Claude should ask for a musical choice and how the producer listens to the result, and each has an example prompt in Swedish and a demo that runs in the test suite.

| Skill | What it does | Demo |
|---|---|---|
| `groove-variation` | one or more variations of a MIDI clip, reproducible by seed | `fixtures/groove-132.json` |
| `low-end` | where kick and sub overlap, from exported stems | generated audio in `AudioTests` |
| `arrangement` | structure of the set and a transition into a section | `fixtures/arrangement-map.json` |
| `sound-design` | one parameter change with preview and undo; sounds from indexed folders | `fixtures/arrangement-map.json` |
| `mixdown` | measure an export and A/B it before and after a change | generated audio in `WorkflowTests` |
| `reference-analysis` | balance of an export against a reference track | generated audio in `WorkflowTests` |
| `premaster` | headroom, loudness and mono low end against given requirements | generated audio in `WorkflowTests` |

Claude Code loads the skills when it is started in this repository. To use them in another project, copy the folders into that project's `.claude/skills/`.

The artist profile is optional. It is a JSON file you edit by hand (start from [`examples/artist-profile.template.json`](examples/artist-profile.template.json)), stored beside the journal, with a second file of notes per set, keyed by the set's name. `get_profile` reads both. The profile only offers starting points: an explicit request comes first, then what the open set already is, so a set at 132 BPM stays at 132 BPM whatever the profile suggests. Without a profile nothing is assumed about genre, tempo or sound. `save_preference` adds one sentence when you ask for something to be remembered and keeps every other field as you wrote it, including fields Taktverk does not know. Comments in the file are read but lost when it is rewritten.

## Verified combinations

| Adapter | Environment | Result |
|---|---|---|
| `fixture` | .NET 10.0.102, macOS 27.2 (arm64), MCP C# SDK 2.4.0, protocol revisions 2026-07-28 and 2025-06-18 | Test suite passes, including the full flow over stdio |
| audio tools | Same environment, synthetic signals | Known sine level, band placement, silence, mono, opposite polarity, deliberate offset, inter-sample peak, loudness references (1 kHz sine at -23 dBFS stereo and 0 dBFS mono) and a synthetic kick/sub conflict found in the right band and bars. Not yet run on exports from a real project, and loudness is not checked against the EBU compliance files |
| library index | Same environment, temporary folders | Named folders only, source of each hit, presets sharing a name, a moved preset reported as missing, re-indexing. Not yet run on a real preset or sample library |
| profile and skills | Same environment, synthetic fixtures and generated audio | Two seeded variations of one groove differ and are reproduced by the same seeds; a 132 BPM set keeps its tempo with a 145 BPM profile; hand edits to the profile survive `save_preference`; an unreadable profile is never overwritten; each skill names only existing tools and an existing demo. The skills have not yet been run end to end by Claude against a real project, and no musical result has been judged by ear |
| `ableton-mcp` | Protocol fake modelled on AbletonMCP remote script 2.1.0 | Protocol test passes |
| `ableton-mcp` | Ableton Live 12.4.16 Suite, remote script 2.1.0, macOS 27.2 | Read, preview, apply, repeated request, stale-plan conflict, overwrite guard and restore pass on the test set (2026-12-03). Injected-fault cases are verified on the fixture only. `map_set` and `inspect_device` read that set correctly (nested racks, return tracks, master, parameter display values); locators and group tracks are covered by the fixture only, because the test set has none. A four-bar `thin_out` transition from a single Arrangement clip that plays one pass of its loop and one rack macro change were applied, read back and restored on the same set (2026-12-03); 8 and 16 bars, `build_up`, looped and multiple Arrangement clips, and every refusal case are verified on the fixture only |

How the Live adapter writes: it addresses the track and clip objects it has just read by Live object id, and runs the duplicate as one batch inside Live that first proves the target slot is empty, so an occupied slot is never overwritten. Remaining limit: a scene inserted or deleted in the instant between the last read and the write can shift the target row; the copy then lands in another empty slot and the operation is reported as failed or unknown rather than applied.

To verify against Live, open the test set described in [`docs/live-test-set.md`](docs/live-test-set.md) and run:

```sh
TAKTVERK_LIVE=1 dotnet test --filter "Category=Live"                        # read-only checks
TAKTVERK_LIVE=1 TAKTVERK_LIVE_WRITE=1 dotnet test --filter "Category=Live"  # also writes; test set only
```

The write test refuses to run unless the open set looks like that test set. Add `TAKTVERK_LIVE_KEEP=1` to leave the variation in place for listening.

## Uninstall

1. Remove the `taktverk` entry from your client's `.mcp.json` (or delete the file if it holds nothing else).
2. Delete `dist/` and, if you used them, `.taktverk/` in the project and `~/.taktverk/` (the journal, the library index, the artist profile and project notes).

Taktverk installs nothing into Live and changes no global client settings. The AbletonMCP remote script and its own MCP server are untouched and keep working as before.

## Private material

Artist profiles, journals, studio logs, local paths and real music projects stay out of Git and out of any package; `.gitignore` covers the defaults. [`examples/`](examples) holds a synthetic artist profile and an empty template. Your own profile and project notes live beside the journal, outside the repository.

## Components and licences

| Component | Use | Licence |
|---|---|---|
| [ModelContextProtocol](https://github.com/modelcontextprotocol/csharp-sdk) 2.4.0 | MCP server and test client | see package |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) 11.0.0 with SQLitePCLRaw and SQLite | journal | MIT / Apache-2.0 / public domain |
| [Microsoft.Extensions.Hosting](https://github.com/dotnet/runtime) 11.0.0 | host | MIT |
| [AbletonMCP remote script](https://github.com/wstierhout/ableton-live-mcp) | called over its local protocol; installed separately, **not distributed here** | MIT |

Check each package's licence at the version you build with before redistributing binaries. Taktverk's own code is released under the [MIT licence](LICENSE).
