---
name: groove-variation
description: Make one or more variations of a MIDI clip in Ableton Live with Taktverk, keeping the original groove. Use when the producer asks for a variation, ghost notes or "two versions of the same groove" ("gör en variation", "gör två variationer med samma grundgroove").
---

# Groove variation

Makes copies of a four-bar 4/4 MIDI clip in empty Session slots on the same track and adds a few soft notes to each copy. The original clip is never changed.

Example prompt (Swedish): "Gör två variationer av Groove med samma grundgroove och visa vad som ändras innan du skriver något."

## Input

- The clip to vary. If the name is not unique, ask which track.
- How many variations. Default one.
- Optional: exact positions ("the and of 3 and 4 in the last bar"), pitch, velocity range, grid.

## Tool order

1. `get_profile`. Use `tempo.use`; it is the open set's tempo whenever a set is open. Treat the profile's preferences and the project notes as starting points only. Never change the set's tempo.
2. `inspect_set`, then `inspect_set` with `scope: "slots"` for the track. Pick one empty slot per variation.
3. `inspect_clip` on the source to see which pitches it uses.
4. `preview_variation`, once per variation.
   - Exact positions given: pass them as `placements`.
   - Otherwise leave placements out and give each variation its own `seed` (1, 2, 3 ...). The same seed always gives the same notes.
   - If two previews come back with the same `expected.fingerprint`, use another seed for the second.
5. Show every diff, with the seed, and wait for the producer's go.
6. `apply_plan` for each plan, with a new `requestId` each.
7. `inspect_clip` on each created clip to confirm the note count.

After a timeout or an unclear answer, call `get_operation` with the same `requestId`. Do not apply again with a new one.

## Ask the producer when

- No empty slot is free on the track. Do not create scenes or move clips.
- The clip uses several pitches and it is not clear which one should carry the ghost notes.
- The request goes beyond adding notes (removing hits, changing timing). Say that this recipe only adds notes.

## Limits to state plainly

Four bars, 4/4, loop from the start of the clip. Seeded notes land in the last bar. Anything else comes back as `unsupported` with the reason; pass that on instead of working around it.

## Listening

Tell the producer which scenes hold the original and the variations, on which track. They launch the clips one after another in Session View and compare. To remove a variation they did not like, `restore_operation` with its `requestId`; it only deletes the clip while it is still as Taktverk left it.

Write down the seeds in the answer so the same variations can be made again.

## Demo

`fixtures/groove-132.json` is a 132 BPM set with one groove and three empty scenes. `WorkflowTests.Two_variations_of_the_same_groove_differ_and_can_be_reproduced` runs this order on it.
