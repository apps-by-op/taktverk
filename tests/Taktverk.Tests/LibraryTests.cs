using Taktverk.Core;

namespace Taktverk.Tests;

/// <summary>Stage 4: an index of chosen preset and sample folders, with source, duplicate names and moved files.</summary>
public sealed class LibraryTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("taktverk-library-");
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_work.FullName, name)).FullName;
    private LibraryIndex Open() => new(Path.Combine(_work.FullName, "state", "library-index.json"));

    public void Dispose() => _work.Delete(true);

    private static string Touch(string folder, string relative)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [Fact]
    public void Indexing_reads_only_the_named_folders_and_search_states_the_source()
    {
        var presets = Folder("Presets");
        var samples = Folder("Samples");
        var other = Folder("Not indexed");
        Touch(presets, "Bass/Deep Sub.adg");
        Touch(presets, "Bass/Rubber Bass.adv");
        Touch(presets, "notes.txt");
        Touch(samples, "Kicks/Kick Deep 01.wav");
        Touch(other, "Secret Sub.adg");

        var library = Open();
        var indexed = library.Index([presets, samples]);
        Assert.Equal([(2, 0, 1), (0, 1, 0)], indexed.Indexed.Select(r => (r.Presets, r.Samples, r.Skipped)));
        Assert.Equal(3, indexed.TotalEntries);

        var found = library.Search("sub");
        var hit = Assert.Single(found.Hits);
        Assert.Equal(("Deep Sub", "preset", "adg", presets, Path.Combine("Bass", "Deep Sub.adg"), true, 1),
            (hit.Name, hit.Kind, hit.Format, hit.SourceFolder, hit.RelativePath, hit.Exists, hit.SameNameCount));

        // Words may match the name or the folder, name matches first; kind narrows the search.
        Assert.Equal(["Rubber Bass", "Deep Sub"], library.Search("bass").Hits.Select(h => h.Name));
        Assert.Equal(["Kick Deep 01"], library.Search("deep", "sample").Hits.Select(h => h.Name));
        Assert.Empty(library.Search("secret").Hits);

        // The index survives a restart, and indexing again replaces the folder's entries.
        File.Delete(Path.Combine(presets, "Bass", "Rubber Bass.adv"));
        Assert.Equal(2, Open().Search("bass").Matched);
        Assert.Equal(2, Open().Index([presets]).TotalEntries);
        Assert.Equal(["Deep Sub"], Open().Search("bass").Hits.Select(h => h.Name));
    }

    [Fact]
    public void Presets_with_the_same_name_are_all_listed_for_the_producer_to_choose()
    {
        var first = Folder("Pack A");
        var second = Folder("Pack B");
        Touch(first, "Pads/Warm Pad.adg");
        Touch(second, "Warm Pad.adg");
        Touch(second, "Warm Pad.wav");

        var library = Open();
        Assert.Equal(1, library.Index([first, second]).NamesSharedByPresets);

        var found = library.Search("warm pad", "preset");
        Assert.Equal([first, second], found.Hits.Select(h => h.SourceFolder));
        Assert.All(found.Hits, h => Assert.Equal(2, h.SameNameCount));
        Assert.Contains(found.Notes, n => n.Contains("let the producer choose"));
        // The sample with the same name is a different kind and does not count as a duplicate preset.
        Assert.Equal(1, library.Search("warm pad", "sample").Hits.Single().SameNameCount);
    }

    [Fact]
    public void A_moved_preset_is_reported_as_missing_until_the_folder_is_indexed_again()
    {
        var presets = Folder("Presets");
        var original = Touch(presets, "Leads/Acid Lead.adg");
        var library = Open();
        library.Index([presets]);

        Directory.CreateDirectory(Path.Combine(presets, "Archive"));
        File.Move(original, Path.Combine(presets, "Archive", "Acid Lead.adg"));

        var stale = library.Search("acid");
        Assert.False(Assert.Single(stale.Hits).Exists);
        Assert.Contains(stale.Notes, n => n.Contains("moved or deleted"));

        library.Index([presets]);
        var fresh = Assert.Single(library.Search("acid").Hits);
        Assert.True(fresh.Exists);
        Assert.Equal(Path.Combine("Archive", "Acid Lead.adg"), fresh.RelativePath);
    }

    [Fact]
    public void Bad_input_is_refused_with_a_reason()
    {
        var library = Open();
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => library.Search("kick")).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => library.Index([])).Code);

        var missing = Assert.Throws<TaktverkException>(() => library.Index(["relative/folder", Path.Combine(_work.FullName, "nope")]));
        Assert.Equal(2, missing.Details.Count);

        library.Index([Folder("Presets")]);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => library.Search("  ")).Code);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Throws<TaktverkException>(() => library.Search("kick", "loop")).Code);
        Assert.Equal(0, library.Search("kick").Matched);
    }
}
