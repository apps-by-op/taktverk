---
name: reference-analysis
description: Compare the producer's own mix export with a reference track using Taktverk's audio measurements. Use when the producer asks how their track measures against a reference ("jämför med referensen", "hur ligger min mix mot den här låten").
---

# Reference analysis

Measures two different pieces of music with the same method and compares their balance. It says how they differ, not which is right.

Example prompt (Swedish): "Jämför droppet i min export med droppet i referensen. Var skiljer sig balansen mest?"

## Input

- The producer's export and the reference, as local WAV files.
- Which passage of each to compare, in seconds. Compare like with like: drop against drop, not intro against drop. Ask if it is not given.

## Tool order

1. `get_profile`, for saved preferences about references.
2. `analyze_audio` on the producer's passage (`startSeconds`, `durationSeconds`).
3. `analyze_audio` on the reference passage, with the same length.
4. Compare:
   - Loudness and true peak, as they are.
   - Balance: for each band, subtract the file's own overall RMS from the band level, then compare those figures between the files. This removes the level difference, so a louder reference does not read as more of everything.
   - Correlation overall and in the low bands.
5. Present a small table per band and name the two or three largest differences.

Do not use `compare_audio` here. It is for two exports of the same passage and will report the files as misaligned.

## Ask the producer when

- The differences could be taste. A reference with more sub is not a fault in their mix; ask which differences they want to close.
- The reference is mastered and their export is not. Say that loudness and peak will differ for that reason alone, and that the balance figures are the comparable part.
- The reference is an MP3 or another format. Taktverk reads WAV; ask for a WAV and note that a lossy source has less top end.

## Listening

Give the gain that brings the reference to the same integrated loudness as the producer's passage (the difference in LUFS) and tell them to apply it while switching between the two. Then name the bands to listen to, with their frequency ranges.

## Demo

`WorkflowTests.Reference_analysis_compares_balance_independent_of_level` builds a reference that is 6 dB louder with 6 dB more sub relative to its mid, and checks that both figures come out separately.
