using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taktverk.Core;
using Taktverk.Core.Audio;

namespace Taktverk.Tests;

/// <summary>Stage 5: the artist profile, project notes and the tool order each project skill follows, run on
/// synthetic fixtures and generated audio.</summary>
public sealed class WorkflowTests : IDisposable
{
    private const int Rate = 48000;
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("taktverk-workflow-");
    private readonly List<Journal> _journals = [];

    private string ProfilePath => Path.Combine(_work.FullName, "state", "artist-profile.json");
    private string NotesPath => Path.Combine(_work.FullName, "state", "project-notes.json");

    private TaktverkEngine Engine(FixtureAdapter adapter, string journal = "journal.db")
    {
        var opened = new Journal(Path.Combine(_work.FullName, journal));
        _journals.Add(opened);
        return new TaktverkEngine(adapter, opened);
    }

    private ProfileStore Profile(ILiveAdapter adapter) => new(ProfilePath, NotesPath, adapter);

    private void WriteProfile(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath)!);
        File.WriteAllText(ProfilePath, json);
    }

    private string Save(string name, params float[][] channels)
    {
        var path = Path.Combine(_work.FullName, name);
        WavFile.Write(path, Rate, channels, 32);
        return path;
    }

    private static float[] Mix(params float[][] parts) =>
        [.. Enumerable.Range(0, parts[0].Length).Select(i => parts.Sum(p => p[i]))];

    private static double Band(AudioOverall overall, string band) => overall.Bands.Single(b => b.Band == band).RmsDbfs;

    public void Dispose()
    {
        foreach (var journal in _journals) journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _work.Delete(true);
    }

    // ── Acceptance: two variations of one groove, and a 132 BPM set keeps its tempo ──────────────

    private static readonly RecipeRequest Seeded = new(GhostNotesRecipe.Name, Pitch: 42, Count: 2, Grid: 0.25);

    /// <summary>The groove-variation skill: read the profile, find the clip and two empty slots, preview with
    /// two seeds, apply both.</summary>
    private async Task<(InspectClipResponse First, InspectClipResponse Second, InspectClipResponse Source)> TwoVariationsAsync(string journal)
    {
        var adapter = Fixtures.Load("groove-132.json");
        var engine = Engine(adapter, journal);
        var set = await engine.InspectSetAsync();
        var track = set.Tracks!.Single();
        var slots = (await engine.InspectSetAsync("slots", track.TrackRef)).Slots!;
        var source = track.Clips.Single().ClipRef;

        var created = new List<InspectClipResponse>();
        foreach (var (seed, scene) in new[] { (1L, 2), (2L, 3) })
        {
            var preview = await engine.PreviewVariationAsync(set.SetRef, source, slots.Single(s => s.Scene == scene).SlotRef, Seeded, seed);
            var applied = await engine.ApplyPlanAsync(preview.PlanId, $"variation-{seed}");
            Assert.Equal("applied", applied.Status);
            created.Add(await engine.InspectClipAsync(set.SetRef, applied.CreatedClipRef!));
        }
        Assert.Equal(132, (await engine.InspectSetAsync()).Tempo);
        return (created[0], created[1], await engine.InspectClipAsync(set.SetRef, source));
    }

    [Fact]
    public async Task Two_variations_of_the_same_groove_differ_and_can_be_reproduced()
    {
        var (first, second, source) = await TwoVariationsAsync("one.db");

        // Both keep the whole groove and add two soft notes each, in different places.
        Assert.Equal(40, source.NoteCount);
        Assert.Equal((42, 42), (first.NoteCount, second.NoteCount));
        foreach (var variation in new[] { first, second })
            Assert.All(source.Notes!, n => Assert.Contains(n, variation.Notes!));
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.All(first.Notes!.Except(source.Notes!), n => Assert.True(n is { Pitch: 42, Bar: 4, Velocity: >= 40 and <= 60 }, n.ToString()));

        // A fresh set, journal and engine with the same seeds give the same two clips.
        var (firstAgain, secondAgain, _) = await TwoVariationsAsync("two.db");
        Assert.Equal(first.Notes, firstAgain.Notes);
        Assert.Equal(second.Notes, secondAgain.Notes);
        Assert.Equal((first.Fingerprint, second.Fingerprint), (firstAgain.Fingerprint, secondAgain.Fingerprint));
    }

    [Fact]
    public async Task A_set_at_132_bpm_keeps_its_tempo_whatever_the_profile_suggests()
    {
        WriteProfile("""
            {
              "name": "Test Artist",
              "defaults": { "tempo": 145, "genreHints": ["hypnotic techno"], "lowEnd": "mono below 120 Hz" },
              "preferences": ["Ghost notes no louder than velocity 60"]
            }
            """);
        var adapter = Fixtures.Load("groove-132.json");
        var profile = await Profile(adapter).GetAsync();

        Assert.True(profile.Exists);
        Assert.Equal((145, 132, 132, "set"), (profile.Tempo.Profile, profile.Tempo.Set, profile.Tempo.Use, profile.Tempo.Source));
        Assert.Equal(["hypnotic techno"], profile.Defaults.GenreHints);
        Assert.Equal("mono below 120 Hz", profile.Defaults.LowEnd);
        Assert.Contains(profile.Notes, n => n.Contains("Keep the set's tempo"));

        await TwoVariationsAsync("tempo.db");
        Assert.Equal(132, (await adapter.ReadSetAsync()).Tempo);
        Assert.Equal(0, adapter.WriteCount);
    }

    // ── Artist profile and project notes ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Without_a_profile_nothing_is_assumed()
    {
        var profile = await Profile(Fixtures.Load("piano-verse.json")).GetAsync();

        Assert.False(profile.Exists);
        Assert.Null(profile.Name);
        Assert.Null(profile.Defaults.Tempo);
        Assert.Empty(profile.Defaults.GenreHints);
        Assert.Empty(profile.Preferences);
        Assert.Equal((null, 82, 82, "set"), (profile.Tempo.Profile, profile.Tempo.Set, profile.Tempo.Use, profile.Tempo.Source));
        Assert.False(File.Exists(ProfilePath));
    }

    [Fact]
    public async Task A_saved_preference_is_written_back_and_hand_edits_are_kept()
    {
        // Written by hand: a comment, a trailing comma and a field Taktverk does not know.
        WriteProfile("""
            {
              // my own notes
              "name": "Test Artist",
              "defaults": { "tempo": 145, "genreHints": ["hypnotic techno"], "lowEnd": "mono", },
              "preferences": ["Keep the kick dry"],
              "studio": { "monitors": "nearfield" }
            }
            """);
        var store = Profile(Fixtures.Load("groove-132.json"));

        var saved = await store.SaveAsync("  Hats never louder than velocity 100 ", null);
        Assert.True(saved.Added);
        Assert.Equal(["Keep the kick dry", "Hats never louder than velocity 100"], saved.Entries);
        Assert.False((await store.SaveAsync("hats never louder than velocity 100", "artist")).Added);

        var file = JsonNode.Parse(File.ReadAllText(ProfilePath))!;
        Assert.Equal("nearfield", (string?)file["studio"]!["monitors"]);
        Assert.Equal(145, (double)file["defaults"]!["tempo"]!);
        Assert.Equal(2, file["preferences"]!.AsArray().Count);
        Assert.Equal(saved.Entries, (await Profile(Fixtures.Load("groove-132.json")).GetAsync()).Preferences);
    }

    [Fact]
    public async Task The_first_saved_preference_creates_the_profile_without_inventing_defaults()
    {
        var store = Profile(Fixtures.Load("groove-132.json"));
        await store.SaveAsync("Low end in mono", "artist");

        var profile = await store.GetAsync();
        Assert.True(profile.Exists);
        Assert.Equal(["Low end in mono"], profile.Preferences);
        Assert.Null(profile.Defaults.Tempo);
        Assert.Null(profile.Defaults.LowEnd);
        Assert.Empty(profile.Defaults.GenreHints);
    }

    [Fact]
    public async Task A_profile_that_cannot_be_read_is_reported_and_never_overwritten()
    {
        WriteProfile("{ \"name\": \"Test Artist\", \"preferences\": [");
        var before = File.ReadAllText(ProfilePath);
        var store = Profile(Fixtures.Load("groove-132.json"));

        Assert.Equal(ErrorCodes.InvalidArgument, (await Assert.ThrowsAsync<TaktverkException>(() => store.GetAsync())).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, (await Assert.ThrowsAsync<TaktverkException>(() => store.SaveAsync("Anything", null))).Code);
        Assert.Equal(before, File.ReadAllText(ProfilePath));

        foreach (var bad in new[] { "", "   ", new string('x', 501) })
            await Assert.ThrowsAsync<TaktverkException>(() => store.SaveAsync(bad, "project"));
        await Assert.ThrowsAsync<TaktverkException>(() => store.SaveAsync("Fine", "everyone"));
    }

    [Fact]
    public async Task Project_notes_are_kept_apart_from_the_profile_and_from_other_sets()
    {
        var groove = Profile(Fixtures.Load("groove-132.json"));
        var piano = Profile(Fixtures.Load("piano-verse.json"));

        var saved = await groove.SaveAsync("The break starts at bar 33", "project");
        Assert.Equal(("project", "groove-132", true), (saved.Scope, saved.Project, saved.Added));
        Assert.False((await groove.SaveAsync("The break starts at bar 33", "project")).Added);
        await piano.SaveAsync("Keep the verse sparse", "project");

        Assert.False(File.Exists(ProfilePath));
        var fromGroove = await groove.GetAsync();
        Assert.Equal("groove-132", fromGroove.Project.Project);
        Assert.Equal(["The break starts at bar 33"], fromGroove.Project.Notes.Select(n => n.Text));
        Assert.Equal(["Keep the verse sparse"], (await piano.GetAsync()).Project.Notes.Select(n => n.Text));
        Assert.Empty(fromGroove.Preferences);
    }

    [Fact]
    public async Task An_unsaved_set_has_no_project_notes_to_mix_up_with_another()
    {
        var adapter = Fixtures.Load("groove-132.json");
        adapter.Edit(s => s.Name = Refs.UnsavedSetName);
        var store = Profile(adapter);

        var error = await Assert.ThrowsAsync<TaktverkException>(() => store.SaveAsync("The break starts at bar 33", "project"));
        Assert.Contains("Save the set in Live first", error.Message);
        Assert.False(File.Exists(NotesPath));
        var profile = await store.GetAsync();
        Assert.Null(profile.Project.Project);
        Assert.Contains(profile.Notes, n => n.Contains("no name yet"));
        Assert.Equal(132, profile.Tempo.Use);
    }

    // ── The audio workflows, on generated signals ────────────────────────────────────────────────

    /// <summary>Premaster and mixdown read the same analyze_audio numbers: headroom, loudness and whether
    /// the low bands are mono.</summary>
    [Fact]
    public void Premaster_numbers_show_headroom_and_a_wide_low_end()
    {
        // 50 Hz out of phase between the channels, 1 kHz in phase: a low end that cancels in mono.
        float[] lowLeft = AudioTests.Sine(50, 0.25, 4), lowRight = AudioTests.Sine(50, 0.25, 4, Math.PI);
        var mid = AudioTests.Sine(1000, 0.25, 4);
        var wide = AudioAnalyzer.Analyze(Save("wide.wav", Mix(lowLeft, mid), Mix(lowRight, mid))).Overall;
        var mono = AudioAnalyzer.Analyze(Save("mono.wav", Mix(lowLeft, mid), Mix(lowLeft, mid))).Overall;

        Assert.Equal(-1, wide.Bands.Single(b => b.Band == "sub").Correlation!.Value, 2);
        Assert.Equal(1, wide.Bands.Single(b => b.Band == "mid").Correlation!.Value, 2);
        Assert.Equal(1, mono.Bands.Single(b => b.Band == "sub").Correlation!.Value, 2);
        Assert.Null(wide.Bands.Single(b => b.Band == "high").Correlation);
        Assert.InRange(wide.Correlation!.Value, -0.05, 0.05);

        // Two sines of 0.25 peak at 0.5 at most: about 6 dB of headroom, and the level is the same in both.
        Assert.InRange(mono.TruePeakDbtp, -7.5, -6.0);
        Assert.Equal(mono.RmsDbfs, wide.RmsDbfs, 1);
        Assert.NotNull(mono.IntegratedLufs);

        // A mono file has no stereo image to report.
        Assert.All(AudioAnalyzer.Analyze(Save("single.wav", mid)).Overall.Bands, b => Assert.Null(b.Correlation));
    }

    /// <summary>Reference analysis: analyze both files, then compare each band relative to the file's own
    /// loudness so a louder reference does not read as "more of everything".</summary>
    [Fact]
    public void Reference_analysis_compares_balance_independent_of_level()
    {
        // The reference is 6 dB louder overall and has 6 dB more sub relative to its mid.
        var own = AudioAnalyzer.Analyze(Save("own.wav", Mix(AudioTests.Sine(50, 0.1, 4), AudioTests.Sine(1000, 0.1, 4)))).Overall;
        var reference = AudioAnalyzer.Analyze(Save("reference.wav", Mix(AudioTests.Sine(50, 0.4, 4), AudioTests.Sine(1000, 0.2, 4)))).Overall;

        double Balance(AudioOverall o, string band) => Band(o, band) - Band(o, "mid");
        Assert.Equal(6.02, Band(reference, "mid") - Band(own, "mid"), 1);
        Assert.Equal(6.02, Balance(reference, "sub") - Balance(own, "sub"), 1);
        Assert.True(reference.IntegratedLufs > own.IntegratedLufs);
    }

    /// <summary>Mixdown: export before and after one change, compare, listen level-matched.</summary>
    [Fact]
    public void Mixdown_compare_reports_the_band_that_changed_and_the_listening_gain()
    {
        float[] low = AudioTests.Sine(50, 0.2, 4), mid = AudioTests.Sine(1000, 0.2, 4);
        var before = Save("before.wav", Mix(low, mid));
        var after = Save("after.wav", Mix([.. low.Select(x => x * 0.5f)], mid));

        var result = AudioAnalyzer.Compare(before, after);
        Assert.True(result.Alignment.Aligned);
        Assert.Equal(-6.02, result.BandChanges.Single(b => b.Band == "sub").ChangeDb, 1);
        Assert.Equal(0, result.BandChanges.Single(b => b.Band == "mid").ChangeDb, 1);
        Assert.True(result.ListeningMatch.GainDbForAfter > 0);
    }

    // ── The project skills themselves ────────────────────────────────────────────────────────────

    /// <summary>Every skill states its input, tool order, when to ask, how to listen and its demo, carries a
    /// Swedish prompt, and only names tools the server has.</summary>
    [Fact]
    public async Task Every_project_skill_has_its_parts_and_names_only_real_tools()
    {
        var operations = (await Engine(Fixtures.Load("groove-132.json")).GetCapabilitiesAsync()).SupportedOperations.ToHashSet();
        var folder = Path.Combine(Fixtures.Root, ".claude", "skills");
        var skills = Directory.GetDirectories(folder).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(["arrangement", "groove-variation", "low-end", "mixdown", "premaster", "reference-analysis", "sound-design"], skills);

        foreach (var skill in skills)
        {
            var text = File.ReadAllText(Path.Combine(folder, skill!, "SKILL.md"));
            Assert.StartsWith($"---\nname: {skill}\ndescription: ", text);
            foreach (var part in new[] { "Example prompt (Swedish): \"", "## Input", "## Tool order", "## Ask the producer when", "## Listening", "## Demo" })
                Assert.True(text.Contains(part), $"{skill} lacks '{part}'");

            var named = Regex.Matches(text, "`([a-z]+(?:_[a-z]+)+)`").Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.Contains("get_profile", named);
            Assert.All(named.Where(n => n is not ("thin_out" or "build_up")), n => Assert.True(operations.Contains(n), $"{skill} names '{n}', which is not a tool"));

            // Demos point at fixtures and tests that exist.
            foreach (Match file in Regex.Matches(text, "`((?:fixtures|docs)/[^`]+)`"))
                Assert.True(File.Exists(Path.Combine(Fixtures.Root, file.Groups[1].Value)), $"{skill} points at {file.Groups[1].Value}");
            foreach (Match test in Regex.Matches(text, @"`([A-Z]\w+Tests)(?:\.(\w+))?`"))
            {
                var source = File.ReadAllText(Path.Combine(Fixtures.Root, "tests", "Taktverk.Tests", test.Groups[1].Value + ".cs"));
                if (test.Groups[2].Success) Assert.Contains(test.Groups[2].Value + "(", source);
            }
        }
    }
}
