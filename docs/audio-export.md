# Exporting audio for the low-end check

`analyze_low_end` and `compare_audio` measure WAV files you export yourself. Taktverk does not capture audio from Live. The numbers are only comparable when every file covers exactly the same passage and went through the same export chain.

## Three files for "where do kick and sub overlap?"

Export the same eight bars three times:

1. **Kick**: the kick track solo.
2. **Sub**: the sub or bass track solo.
3. **Mix**: the mix or the bus that both go through, as you actually hear it.

In Live:

1. In Arrangement View, select the eight bars. Note the bar where the selection starts.
2. Choose *File → Export Audio/Video*. Keep these the same for all three files: the selection, sample rate, bit depth (24 bit or 32 bit float), and *Normalize* **off**.
3. For the stems, choose the track under *Rendered Track* (or solo it and render the main output). For the mix, render the main output or the bus.
4. Leave *Render as Loop* off unless you want tails folded back into the start, and use the same setting for all three.

## Write down what the export contains

The measurement cannot see these, so note them next to the files:

- start bar, tempo and time signature of the passage
- sample rate, bit depth and channels (mono or stereo)
- gain: fader positions, and whether the stems were rendered before or after the track and master faders
- routing: which bus the tracks go through
- **sidechain**: if the sub ducks from the kick, the sub stem must be exported with the kick still triggering the compressor. Listen to the exported sub stem and confirm the ducking is still there before you measure
- master effects: on or off, and the same for every file
- tails: whether reverb or release tails are cut at the end of the selection

Two solo stems can differ from the processed mix. `analyze_low_end` reports that difference per band as `mixMinusSumDb` instead of hiding it.

## What the tools check first

Before comparing, the tools report:

- different lengths, in samples and milliseconds (only the common length is then compared)
- different channel counts
- a timing offset, found by cross-correlation within ±200 ms. For `analyze_low_end` the two stems together are checked against the mix; an offset between the two stems themselves is not detected
- inverted polarity

Different sample rates are refused. Offsets are reported, never corrected.

## A/B: before and after a change

Export the same passage with the same settings before and after your change and give both files to `compare_audio`. The result holds the change per frequency band and per window at the original gain, the residual between the files, and `listeningMatch.gainDbForAfter`: the gain to put on the "after" file (for example with a Utility) so both play equally loud when you listen. The measurements never use that gain.

## What the numbers mean

- Levels are dBFS; a full-scale sine reads -3.01 dBFS RMS. -120 means silence.
- Bands: sub 20–60 Hz, bass 60–120 Hz, upper_bass 120–250 Hz, low_mid 250–500 Hz, mid 500–2000 Hz, high_mid 2–6 kHz, high 6–20 kHz. A tone near a band edge is shared between two bands.
- An overlap is a stretch where both stems are at or above `thresholdDbfs` (default -36) in the same band at the same time. `interactionDb` near +3 means the stems reinforce each other there, negative means they cancel.
- An overlap is a measurement. Whether it is a problem is for you to judge by listening.

Keep exports out of the repository; `*.wav` is ignored by default.
