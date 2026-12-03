using System.ComponentModel;
using ModelContextProtocol.Server;
using Taktverk.Core;

namespace Taktverk.Server;

/// <summary>A local index of preset and sample folders the producer has pointed out. Live is not involved.</summary>
[McpServerToolType]
public sealed class LibraryTools(LibraryIndex library)
{
    [McpServerTool(Name = "index_library", Idempotent = true, UseStructuredContent = true)]
    [Description("Index preset and sample folders the producer has explicitly chosen, so sounds can be suggested with their source. Reads file names, sizes and paths only, never file content, and stores the index on this computer. Calling it again for a folder replaces that folder's entries. Never index a folder the producer did not name.")]
    public Task<ToolResult<IndexLibraryResponse>> IndexLibrary(
        [Description("Absolute paths of the folders to index.")] string[] folders) =>
        TaktverkTools.Run(() => Task.Run(() => library.Index(folders)));

    [McpServerTool(Name = "search_library", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Search the indexed preset and sample folders by words in the name or path. Every hit states its source folder and path, whether the file still exists, and how many entries share its name. When several share a name, show them and let the producer choose; never suggest a hit whose file no longer exists.")]
    public Task<ToolResult<SearchLibraryResponse>> SearchLibrary(
        [Description("Words that must all occur in the name or path, e.g. 'sub bass'.")] string query,
        [Description("'preset' or 'sample'. Default both.")] string? kind = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        [Description("Hits per page, 1–100. Default 20.")] int? limit = null) =>
        TaktverkTools.Run(() => Task.Run(() => library.Search(query, kind, cursor, limit)));
}
