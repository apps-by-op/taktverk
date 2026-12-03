using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taktverk.Core;

// The artist profile is a JSON file the producer edits by hand; project notes are a second file keyed by
// set name. Both live beside the journal, never in the project. The profile only offers starting points:
// the open set and an explicit request always come first.

public sealed record ProfileDefaults(double? Tempo, IReadOnlyList<string> GenreHints, string? LowEnd);

/// <summary>Use is the tempo to work in. Source is "set" whenever a set is open, otherwise "profile" or "none".</summary>
public sealed record TempoChoice(double? Profile, double? Set, double? Use, string Source);

public sealed record ProjectNote(string Utc, string Text);

public sealed record ProjectNotesView(string? Project, IReadOnlyList<ProjectNote> Notes);

public sealed record ProfileResponse(
    bool Exists, string File, string? Name, ProfileDefaults Defaults, IReadOnlyList<string> Preferences,
    TempoChoice Tempo, ProjectNotesView Project, string ProjectNotesFile, IReadOnlyList<string> Precedence, IReadOnlyList<string> Notes);

public sealed record SavePreferenceResponse(
    string Scope, string File, bool Added, string? Project, IReadOnlyList<string> Entries, IReadOnlyList<string> Notes);

public sealed class ProfileStore(string profilePath, string notesPath, ILiveAdapter adapter)
{
    public const string ScopeArtist = "artist";
    public const string ScopeProject = "project";
    private const int MaxLength = 500;
    private static readonly JsonSerializerOptions Write = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly string[] Precedence =
    [
        "An explicit request in this conversation comes first.",
        "Then what the open set already is: its tempo, time signature and material are never changed to fit the profile.",
        "Then the notes for this project, then the artist profile. Both are starting points, not rules.",
    ];
    private readonly Lock _gate = new();

    /// <summary>The profile, the notes for the open set and which tempo applies. Works without Live.</summary>
    public async Task<ProfileResponse> GetAsync(CancellationToken ct = default)
    {
        var notes = new List<string>();
        SetState? set = null;
        try { set = await adapter.ReadSetAsync(ct); }
        catch (Exception ex) when (ex is TaktverkException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            notes.Add("No set could be read, so the set's tempo and project notes are not included.");
        }

        JsonObject? profile;
        lock (_gate) profile = Load(profilePath, "artist profile");
        var defaults = profile?["defaults"] as JsonObject;
        var tempo = Number(defaults?["tempo"]);
        var result = new ProfileDefaults(tempo, Strings(defaults?["genreHints"]), Text(defaults?["lowEnd"]));
        if (profile is null)
            notes.Add("There is no artist profile yet. Nothing is assumed about genre, tempo or sound. save_preference creates the file; it can also be written by hand from examples/artist-profile.template.json.");

        var project = ProjectKey(set);
        IReadOnlyList<ProjectNote> projectNotes = [];
        if (set is not null && project is null)
            notes.Add("The open set has no name yet, so it has no project notes. Save the set in Live first.");
        else if (project is not null)
            lock (_gate) projectNotes = ReadNotes(project);

        var choice = set is not null ? new TempoChoice(tempo, set.Tempo, set.Tempo, "set")
            : tempo is not null ? new TempoChoice(tempo, null, tempo, "profile")
            : new TempoChoice(null, null, null, "none");
        if (set is not null && tempo is not null && Math.Abs(tempo.Value - set.Tempo) > 1e-6)
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"The profile suggests {tempo:0.###} BPM but the open set is at {set.Tempo:0.###} BPM. Keep the set's tempo."));

        return new ProfileResponse(profile is not null, profilePath, Text(profile?["name"]), result, Strings(profile?["preferences"]),
            choice, new ProjectNotesView(project, projectNotes), notesPath, Precedence, notes);
    }

    /// <summary>Stores one sentence the producer asked to keep: in the artist profile, or in the notes for the open set.</summary>
    public async Task<SavePreferenceResponse> SaveAsync(string text, string? scope, CancellationToken ct = default)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new TaktverkException(ErrorCodes.InvalidArgument, "Give the preference as one sentence.");
        if (text.Length > MaxLength) throw new TaktverkException(ErrorCodes.InvalidArgument, $"Keep the preference under {MaxLength} characters.");
        scope ??= ScopeArtist;

        if (scope == ScopeArtist)
        {
            lock (_gate)
            {
                var profile = Load(profilePath, "artist profile") ?? new JsonObject
                {
                    ["name"] = "",
                    ["defaults"] = new JsonObject { ["tempo"] = null, ["genreHints"] = new JsonArray(), ["lowEnd"] = "" },
                    ["preferences"] = new JsonArray(),
                    ["precedence"] = "The open set's tempo and any explicit request always win over these defaults.",
                };
                if (profile["preferences"] is not JsonArray list)
                {
                    if (profile["preferences"] is not null)
                        throw new TaktverkException(ErrorCodes.InvalidArgument, $"'preferences' in {profilePath} is not a list. Fix the file by hand; nothing was written.");
                    profile["preferences"] = list = [];
                }
                var added = !Strings(list).Contains(text, StringComparer.OrdinalIgnoreCase);
                if (added)
                {
                    list.Add(text);
                    Save(profilePath, profile);
                }
                return new SavePreferenceResponse(ScopeArtist, profilePath, added, null, Strings(list),
                    [added ? "Saved. Everything else in the file is kept as it was." : "The profile already holds this preference; nothing was written."]);
            }
        }
        if (scope != ScopeProject)
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"scope must be '{ScopeArtist}' or '{ScopeProject}'.");

        var project = ProjectKey(await adapter.ReadSetAsync(ct))
            ?? throw new TaktverkException(ErrorCodes.InvalidArgument, "The open set has no name yet, so a note cannot be tied to it. Save the set in Live first.");
        lock (_gate)
        {
            var file = Load(notesPath, "project notes") ?? new JsonObject { ["version"] = 1, ["projects"] = new JsonObject() };
            if (file["projects"] is not JsonObject projects) file["projects"] = projects = [];
            if (projects[project] is not JsonArray list) projects[project] = list = [];
            var existing = ReadNotes(list);
            var added = !existing.Any(n => string.Equals(n.Text, text, StringComparison.OrdinalIgnoreCase));
            if (added)
            {
                list.Add(new JsonObject { ["utc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), ["text"] = text });
                Save(notesPath, file);
            }
            return new SavePreferenceResponse(ScopeProject, notesPath, added, project, [.. ReadNotes(list).Select(n => n.Text)],
                [added ? $"Saved for the set named '{project}'. Notes follow the set's name, so a renamed set starts without them."
                       : "This project already holds that note; nothing was written."]);
        }
    }

    private static string? ProjectKey(SetState? set) =>
        string.IsNullOrWhiteSpace(set?.Name) || set.Name == Refs.UnsavedSetName ? null : set.Name.Trim();

    private IReadOnlyList<ProjectNote> ReadNotes(string project) =>
        (Load(notesPath, "project notes")?["projects"] as JsonObject)?[project] is JsonArray list ? ReadNotes(list) : [];

    private static List<ProjectNote> ReadNotes(JsonArray list) =>
        [.. list.OfType<JsonObject>().Select(n => new ProjectNote(Text(n["utc"]) ?? "", Text(n["text"]) ?? "")).Where(n => n.Text.Length > 0)];

    private static JsonObject? Load(string path, string what)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), null, Lenient) as JsonObject
                ?? throw new JsonException("not an object");
        }
        catch (JsonException ex)
        {
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                $"The {what} file {path} is not valid JSON ({ex.Message}). Fix it by hand; it is never overwritten while it cannot be read.");
        }
    }

    private static void Save(string path, JsonObject content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content.ToJsonString(Write) + Environment.NewLine);
        File.Move(temporary, path, true);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim().Length > 0 ? text.Trim() : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) && number > 0 ? number : null;

    private static IReadOnlyList<string> Strings(JsonNode? node) =>
        node is JsonArray list ? [.. list.Select(Text).OfType<string>()] : [];
}
