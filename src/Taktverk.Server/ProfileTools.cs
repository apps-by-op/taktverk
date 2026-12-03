using System.ComponentModel;
using ModelContextProtocol.Server;
using Taktverk.Core;

namespace Taktverk.Server;

/// <summary>The producer's own starting points: a hand-editable artist profile and notes per set.</summary>
[McpServerToolType]
public sealed class ProfileTools(ProfileStore profile)
{
    [McpServerTool(Name = "get_profile", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Read the producer's artist profile, the notes kept for the open set and which tempo applies. The profile only offers starting points: an explicit request comes first, then what the open set already is, so the set's tempo is always the one to use. Without a profile nothing is assumed about genre, tempo or sound. Never writes.")]
    public Task<ToolResult<ProfileResponse>> GetProfile(CancellationToken ct = default) =>
        TaktverkTools.Run(() => profile.GetAsync(ct));

    [McpServerTool(Name = "save_preference", Destructive = false, Idempotent = true, UseStructuredContent = true)]
    [Description("Store one sentence the producer has asked to keep, either in the artist profile (scope 'artist') or in the notes for the open set (scope 'project'). Call it only when the producer asks to save something; never store a guess about their taste. The rest of the file is kept as it is, and the same sentence is not stored twice.")]
    public Task<ToolResult<SavePreferenceResponse>> SavePreference(
        [Description("The preference in the producer's own words, one sentence.")] string text,
        [Description("'artist' (default) for every project, or 'project' for the open set only.")] string? scope = null,
        CancellationToken ct = default) =>
        TaktverkTools.Run(() => profile.SaveAsync(text, scope, ct));
}
