using System.Text.Json;

namespace Taktverk.Core;

// A local index of preset and sample folders the producer has chosen. It lives beside the journal,
// never in the project, and nothing is read from disk until index_library is called.

public sealed record LibraryEntry(int Root, string RelativePath, string Name, string Kind, string Format, long Bytes);

public sealed record LibraryFile(int Version, List<string> Roots, List<string> IndexedUtc, List<LibraryEntry> Entries);

public sealed record LibraryRootReport(string Folder, int Presets, int Samples, int Skipped, bool Truncated);

public sealed record IndexLibraryResponse(
    IReadOnlyList<LibraryRootReport> Indexed, int TotalEntries, int NamesSharedByPresets, IReadOnlyList<string> Notes);

/// <summary>Source is where the suggestion comes from: the indexed folder and the path inside it.
/// SameNameCount above 1 means several presets or samples share the name and the producer must choose.</summary>
public sealed record LibraryHit(
    string Name, string Kind, string Format, string SourceFolder, string RelativePath, long Bytes,
    bool Exists, int SameNameCount);

public sealed record SearchLibraryResponse(
    string Query, int Matched, IReadOnlyList<LibraryHit> Hits, string? NextCursor,
    IReadOnlyList<string> IndexedFolders, IReadOnlyList<string> Notes);

public sealed class LibraryIndex(string path)
{
    public const int MaxEntriesPerFolder = 200_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".adg"] = "preset", [".adv"] = "preset", [".aupreset"] = "preset", [".vstpreset"] = "preset",
        [".fxp"] = "preset", [".fxb"] = "preset", [".nksf"] = "preset", [".h2p"] = "preset",
        [".wav"] = "sample", [".aif"] = "sample", [".aiff"] = "sample", [".flac"] = "sample", [".mp3"] = "sample", [".ogg"] = "sample",
    };
    private readonly Lock _gate = new();

    private LibraryFile Load()
    {
        if (!File.Exists(path)) return new LibraryFile(1, [], [], []);
        try { return JsonSerializer.Deserialize<LibraryFile>(File.ReadAllText(path), Json) ?? new LibraryFile(1, [], [], []); }
        catch (JsonException)
        {
            throw new TaktverkException(ErrorCodes.InvalidArgument, "The library index file is damaged. Delete it and call index_library again.");
        }
    }

    /// <summary>Scans the given folders and replaces what the index held for them. Other indexed folders are kept.</summary>
    public IndexLibraryResponse Index(IReadOnlyList<string> folders)
    {
        if (folders is not { Count: > 0 })
            throw new TaktverkException(ErrorCodes.InvalidArgument, "Give at least one folder to index.");
        var problems = new List<string>();
        var wanted = new List<string>();
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) problems.Add($"'{folder}' is not an absolute path.");
            else if (!Directory.Exists(folder)) problems.Add($"'{folder}' is not a folder that exists.");
            else wanted.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        }
        if (problems.Count > 0)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "Nothing was indexed.", problems);

        lock (_gate)
        {
            var file = Load();
            var reports = new List<LibraryRootReport>();
            foreach (var folder in wanted.Distinct(StringComparer.Ordinal))
            {
                var root = file.Roots.IndexOf(folder);
                if (root < 0)
                {
                    file.Roots.Add(folder);
                    file.IndexedUtc.Add("");
                    root = file.Roots.Count - 1;
                }
                file.Entries.RemoveAll(e => e.Root == root);
                int presets = 0, samples = 0, skipped = 0;
                var truncated = false;
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
                foreach (var found in new DirectoryInfo(folder).EnumerateFiles("*", options))
                {
                    if (!Kinds.TryGetValue(found.Extension, out var kind)) { skipped++; continue; }
                    if (presets + samples >= MaxEntriesPerFolder) { truncated = true; break; }
                    file.Entries.Add(new LibraryEntry(root, Path.GetRelativePath(folder, found.FullName), Path.GetFileNameWithoutExtension(found.Name),
                        kind, found.Extension.TrimStart('.').ToLowerInvariant(), found.Length));
                    if (kind == "preset") presets++; else samples++;
                }
                file.IndexedUtc[root] = DateTime.UtcNow.ToString("O");
                reports.Add(new LibraryRootReport(folder, presets, samples, skipped, truncated));
            }
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } parent) Directory.CreateDirectory(parent);
            File.WriteAllText(path, JsonSerializer.Serialize(file, Json));

            var shared = file.Entries.Where(e => e.Kind == "preset").GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Count(g => g.Count() > 1);
            var notes = new List<string>
            {
                "The index holds file names, sizes and paths only; no file content is read. It is stored on this computer beside the journal.",
            };
            if (shared > 0) notes.Add($"{shared} preset name(s) occur more than once. search_library lists every one with its source so the producer can choose.");
            if (reports.Any(r => r.Truncated)) notes.Add($"A folder held more than {MaxEntriesPerFolder} presets and samples; index a narrower folder to cover the rest.");
            return new IndexLibraryResponse(reports, file.Entries.Count, shared, notes);
        }
    }

    /// <summary>Every word of the query must occur in the name or the path. Each hit is checked on disk now,
    /// so a preset that was moved or deleted after indexing is reported as missing instead of suggested.</summary>
    public SearchLibraryResponse Search(string query, string? kind = null, string? cursor = null, int? limit = null)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "Give at least one word to search for.");
        if (kind is not (null or "preset" or "sample"))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "kind must be 'preset' or 'sample'.");
        var offset = 0;
        if (!string.IsNullOrEmpty(cursor) && (!int.TryParse(cursor, out offset) || offset < 0))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "cursor must be the nextCursor value from a previous search_library call.");
        var take = Math.Clamp(limit ?? 20, 1, 100);

        LibraryFile file;
        lock (_gate) file = Load();
        if (file.Roots.Count == 0)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "No folder has been indexed yet. Ask the producer which preset or sample folders to use and call index_library.");

        static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
        int Rank(LibraryEntry e) =>
            string.Equals(e.Name, query!.Trim(), StringComparison.OrdinalIgnoreCase) ? 0
            : e.Name.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 1
            : words.All(w => Has(e.Name, w)) ? 2 : 3;
        var matched = file.Entries
            .Where(e => (kind is null || e.Kind == kind) && words.All(w => Has(e.Name, w) || Has(e.RelativePath, w)))
            .OrderBy(Rank).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Root).ThenBy(e => e.RelativePath, StringComparer.Ordinal)
            .ToList();
        var counts = file.Entries.GroupBy(e => (e.Kind, Name: e.Name.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.Count());

        var hits = matched.Skip(offset).Take(take).Select(e => new LibraryHit(e.Name, e.Kind, e.Format, file.Roots[e.Root], e.RelativePath, e.Bytes,
            File.Exists(Path.Combine(file.Roots[e.Root], e.RelativePath)), counts[(e.Kind, e.Name.ToLowerInvariant())])).ToList();
        var notes = new List<string>();
        if (hits.Any(h => h.SameNameCount > 1))
            notes.Add("Some names occur more than once in the index. Name the source folder and path when suggesting one, and let the producer choose.");
        if (hits.Any(h => !h.Exists))
            notes.Add("Hits with exists=false were moved or deleted after indexing. Do not suggest them; call index_library again for that folder.");
        return new SearchLibraryResponse(query!, matched.Count, hits, offset + take < matched.Count ? (offset + take).ToString() : null, file.Roots, notes);
    }
}
