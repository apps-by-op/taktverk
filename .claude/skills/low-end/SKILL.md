---
name: low-end
description: Find where kick and sub or bass overlap, from exported WAV stems, using Taktverk's measurements. Use when the producer asks about kick and sub, low-end clashes, phase or mud in the bass ("var krockar kick och sub", "kolla lågänden").
---

# Low end

Measures exported audio. It does not listen to Live and it changes nothing.

Example prompt (Swedish): "Här är kick, sub och mix från takt 33 till 40. Var krockar kicken och subben, och vad ska jag lyssna efter?"

## Input

- A kick stem and a sub or bass stem of the same passage, exported with the same start, length and sample rate. `docs/audio-export.md` describes the export.
- The mix or bus of the same passage. Optional, but without it the timing of the stems cannot be checked.
- The tempo. Take it from `get_profile` (`tempo.use`) or `inspect_set` when the set is open; otherwise ask.

## Tool order

1. `get_profile`, for the tempo and for any low-end preference the producer has saved.
2. `analyze_low_end` with the stems, the mix and the tempo.
3. Read `alignment` first. If it is not aligned, report the deviations and stop: the numbers after it cannot be trusted. Ask for a new export.
4. Report per band: where both have energy (bar and beat), whether they reinforce or cancel (`interactionDb`), and how the mix differs from the sum of the stems.
5. Only if the producer wants a change: use the `sound-design` skill for one parameter at a time, then export again and run `compare_audio` on the old and new mix.

## Ask the producer when

- An overlap shows up. An overlap is a measurement, not a fault; a kick and a sub that reinforce each other may be exactly what they want. Ask whether it sounds like a problem before proposing anything.
- There are several ways to solve it (shorter kick, sidechain, moving the sub's note, filtering). Name them and let the producer choose.
- The threshold seems wrong for the material (very quiet or very loud stems).

## Listening

Give the bar and beat of the strongest overlaps and say what to listen for there: a longer or boomier tail, a thinner hit (cancellation), or a level jump. Suggest soloing kick and sub together over those bars, then flipping the sub's polarity once to hear the difference.

## Demo

`AudioTests` builds a kick and a sub that share 48 Hz in bars 5 and 6 only and checks that exactly those bars are reported, in phase and out of phase.
