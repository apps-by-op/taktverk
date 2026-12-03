# The Live test set

The integration tests that write to Live (`Category=Live` with `TAKTVERK_LIVE_WRITE=1`) only run on a set that looks like this. Build it once and save it under its own name; never use a music project.

1. A new Live Set at **145 BPM**, **4/4**, in Session View, with at most four tracks.
2. **Track 1 (MIDI):** load a drum kit where MIDI note 42 is mapped (closed hi-hat). In scene 1, create a **four-bar** MIDI clip named `Perc` with a note on pitch 42 at the start of every quarter note: 16 notes, velocity 90, length 0.25 beats. The loop must run from the clip start for 16 beats.
3. **Track 2 (MIDI):** in scene 1, a four-bar MIDI clip also named `Perc`, with a different pattern. The identical name is deliberate.
4. Leave **scene 2 on track 1 empty**. It is the only slot the tests write to.

Note that the clips are named `Perc`, not the tracks.

## What the write test checks

- Two previews give the same plan and write nothing.
- Applying the plan creates a copy in scene 2 with 18 notes: the 16 originals plus two on pitch 42 at beats 14.5 and 15.5 (bar 4, the "and" of 3 and of 4) with velocity 45 and 55. The original clip and track 2 are unchanged.
- Repeating the same request id writes nothing more.
- A second plan that was previewed before the apply is now stale: applying it gives `conflict` and writes nothing.
- A duplicate aimed straight at the occupied slot is refused inside Live and changes nothing.
- Restoring deletes the copy and leaves scene 2 empty.

With `TAKTVERK_LIVE_KEEP=1` the copy is left in place so you can listen: launch scene 1 for the original and scene 2 for the variation, then delete the copy by hand, or set `TAKTVERK_LIVE_CLEAN=1` on the next run to have an untouched leftover variation removed first.

The same set exists as a synthetic fixture in [`fixtures/acceptance-perc.json`](../fixtures/acceptance-perc.json).
