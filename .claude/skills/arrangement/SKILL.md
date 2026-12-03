---
name: arrangement
description: Read the structure of the open Ableton Live set and build a transition into a section with Taktverk. Use when the producer asks for an overview of the arrangement, where sections start, or a build-up or breakdown before a drop ("visa arrangemanget", "gör en övergång in i droppet").
---

# Arrangement

Reads locators, Arrangement clips and tracks, and can turn the bars before a section into a transition clip. The Arrangement itself is never written to.

Example prompt (Swedish): "Visa hur arrangemanget är uppbyggt och gör en 16-takters övergång på hatsen in i droppet. Visa vad som ändras först."

## Input

- For an overview: nothing.
- For a transition: the track, the bar where the next section starts, the length (4, 8 or 16 bars) and the style (`thin_out` or `build_up`).

## Tool order

1. `get_profile`, for project notes about this set's structure.
2. `map_set`. Keep the producer's own locators apart from the sections Taktverk derives from clip boundaries; always say which is which.
3. For a transition: `inspect_set` with `scope: "slots"` on the track to find an empty Session slot.
4. `preview_transition` with the track, the slot, `endBar`, `style` and `bars`.
5. Show the diff per bar and wait for the producer's go.
6. `apply_plan` with a new `requestId`. After a timeout, `get_operation` with the same id.

## Ask the producer when

- The style is not given. `thin_out` removes the weakest notes, more towards the end; `build_up` adds repeats on one pitch, denser and louder towards the end. These are two fixed recipes; describe them and let the producer pick.
- `build_up` could use more than one pitch. The default is the most used one; name it and ask.
- There is no locator at the section start and the derived sections are ambiguous. Ask for the bar.
- The stretch holds audio clips. They are counted but not part of the transition; say so.

## Limits to state plainly

MIDI tracks in 4/4 only. The result is a new Session clip in an empty slot on the same track. Taktverk does not place it in the Arrangement.

## Listening

The new clip's bar 1 is the first bar of the stretch. The producer starts playback a few bars before the stretch and launches the clip at its first bar; a playing Session clip takes over that track from the Arrangement. "Back to Arrangement" returns the track. If they want to keep it they drag the clip to the Arrangement themselves; `restore_operation` removes it while it is unchanged.

Offer `save_preference` with `scope: "project"` only if the producer asks to remember something about this set.

## Demo

`fixtures/arrangement-map.json` has three locators, a group and Arrangement clips. `MapTests` and `TransitionAndParameterTests` run this order on it.
