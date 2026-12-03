---
name: mixdown
description: Measure a mix export and A/B it before and after a change with Taktverk's audio measurements. Use when the producer asks how a mix measures, what a change did, or wants a before/after comparison ("vad gjorde ändringen", "jämför före och efter", "hur ligger mixen").
---

# Mixdown

Measures exported WAV files: peak, true peak, RMS, loudness, stereo correlation and level per frequency band. It does not judge the mix and it changes nothing in Live.

Example prompt (Swedish): "Jag har exporterat takt 33–48 före och efter att jag sänkte basen. Vad ändrades, och hur lyssnar jag rättvist på skillnaden?"

## Input

- One export to measure, or two exports of the same passage made with the same export settings, before and after a single change.
- The tempo, from `get_profile` (`tempo.use`) when the set is open, otherwise from the producer.

## Tool order

1. `get_profile`, for the tempo and saved mix preferences.
2. One file: `analyze_audio` with the tempo.
3. Two files: `compare_audio` with the tempo.
   - Read `alignment` first. If the files are not aligned, report the deviations and stop; ask for a new export.
   - Report what changed overall and per band, where in time (bar and beat) the change is largest, and the listening gain.
4. For kick and sub specifically, use the `low-end` skill.

Report numbers with their units as the tool gives them. Each band also carries its own left/right correlation; mention low bands that are far from 1 if the producer wants the low end in mono.

## Ask the producer when

- More than one thing changed between the exports. The comparison cannot tell the changes apart; ask which one they want to isolate.
- They ask whether the mix is "good" or "loud enough". Ask what they compare against: a reference track (`reference-analysis` skill) or a delivery requirement (`premaster` skill).

## Listening

Give the gain from `listeningMatch` and tell the producer to apply it to the "after" file when switching between the two, so that louder is not mistaken for better. Point to the bars where the change is largest.

## Demo

`WorkflowTests.Mixdown_compare_reports_the_band_that_changed_and_the_listening_gain` halves one band of a generated signal and checks that exactly that band is reported.
