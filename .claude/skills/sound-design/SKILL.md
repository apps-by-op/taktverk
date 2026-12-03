---
name: sound-design
description: Change one device parameter in the open Ableton Live set with a preview and a way back, and suggest presets or samples from the producer's indexed folders, using Taktverk. Use when the producer asks to tweak a device or macro, or to find a sound ("dra ner cutoff lite", "hitta en sub i mina presets").
---

# Sound design

One parameter at a time, shown before it is written and read back after. Suggestions for sounds come only from folders the producer has pointed out.

Example prompt (Swedish): "Sänk Squash-makrot på trumracket till ungefär hälften och visa värdet före och efter. Jag vill kunna ångra."

## Input

- The device and parameter, by name, and the wanted value or direction.
- For a sound search: words to search for, and which folders may be indexed if none are yet.

## Tool order, parameter change

1. `get_profile`, for saved preferences about sound.
2. `map_set` to find the device. If several devices share the name, list them with their tracks.
3. `inspect_device`, with `query` for the parameter name. Read value, range, the value as Live displays it, and whether the parameter is stepped, disabled or automated.
4. `preview_parameter_change`. `value` is in the parameter's own range, not the displayed unit; say what the display will read.
5. Show before and after and wait for the producer's go.
6. `apply_plan` with a new `requestId`. Report the value read back.
7. To undo: `restore_operation`. It only sets the old value back while the parameter still holds the applied value.

## Tool order, finding a sound

1. `search_library`. If nothing is indexed, ask which folders to index and call `index_library` with exactly those.
2. Give each hit with its source folder and path. Skip hits whose file no longer exists, and say so.
3. When several presets share a name, list them all and let the producer choose.

Loading a preset or sample into Live is not part of Taktverk. The producer drags it in.

## Ask the producer when

- The request is relative ("a bit darker"). Propose one concrete value and say why; do not apply before they agree.
- The parameter is automated. Taktverk refuses to write it; ask whether they want to change the automation themselves.
- The device or parameter is missing, for example a plug-in that did not load. Report it; do not look for a substitute.

## Listening

Tell the producer which track and device changed, and that undo is available. For an audible A/B, they export the passage before and after and the `mixdown` skill compares the two files.

## Demo

`fixtures/arrangement-map.json` has a rack and an automated parameter. `TransitionAndParameterTests` covers the change, the refusals (automated, disabled, out of range, missing plug-in) and the restore; `LibraryTests` covers source, duplicate names and a moved preset.
