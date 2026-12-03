---
name: premaster
description: Check a premaster export against the delivery requirements before it goes to mastering, using Taktverk's audio measurements. Use when the producer asks whether an export is ready for mastering or has enough headroom ("är premastern klar", "kolla headroom innan master").
---

# Premaster

Measures the file that will be sent to mastering and holds the numbers against requirements the producer or the mastering engineer has given. Taktverk has no built-in targets.

Example prompt (Swedish): "Kolla min premaster. Mastringen vill ha minst 3 dB headroom och lågänden i mono."

## Input

- The premaster export as a local WAV file, the whole track.
- The requirements: peak headroom, any loudness expectation, mono low end, sample rate and bit depth. Take them from the request, then from `get_profile`; if neither has them, ask. Do not invent a target.

## Tool order

1. `get_profile`, for saved delivery preferences (for example "low end in mono").
2. `analyze_audio` on the file. For tracks longer than five minutes, measure in passages with `startSeconds` and `durationSeconds` and report the highest peak found.
3. Hold each requirement against the measurement:
   - Headroom: `truePeakDbtp` and `samplePeakDbfs`.
   - Loudness: `integratedLufs`, reported as measured.
   - Mono low end: the `correlation` of the `sub` and `bass` bands. Close to 1 is mono; say how far off they are.
   - Format: sample rate and bit depth from `file`.
   - Windows where the peak sits at the same ceiling for long stretches suggest a limiter is still on; say what you see and ask.
4. List what meets the requirement, what does not, and what could not be checked.

## Ask the producer when

- No requirement is known for a figure. Report the number and ask what it should be held against.
- A figure fails. Ask whether they want to fix it in the mix (then `mixdown` to compare before and after) or check with the mastering engineer first.

## Limits to state plainly

Taktverk measures level, loudness, band balance and correlation. It does not detect clipping inside the mix, clicks, DC offset or dither, and it does not replace listening through the whole file.

## Listening

Give the times of the loudest windows and of any window with low correlation in the bass, so the producer can check those spots in mono before sending.

## Demo

`WorkflowTests.Premaster_numbers_show_headroom_and_a_wide_low_end` builds one file whose sub is out of phase between the channels and one that is mono, and checks headroom and the per-band correlation of both.
