using System.Collections.Generic;
using System.Linq;

namespace SpeedExplorer;

public static class LlmProviders
{
    public const string LmStudio = "LM Studio";
    public const string LlamaCpp = "llama.cpp";

    public static bool IsLlamaCpp(string? provider) =>
        string.Equals(provider, LlamaCpp, System.StringComparison.OrdinalIgnoreCase);
}

public struct LlmImageStats
{
    public string Path;
    public int OrigW;
    public int OrigH;
    public int NewW;
    public int NewH;
    public long Bytes;
    /// <summary>
    /// MIME type of the prepared payload. Converted payloads are always image/jpeg; files
    /// passed through untouched keep their source format (image/jpeg or image/png).
    /// </summary>
    public string MimeType;

    public LlmImageStats()
    {
        Path = string.Empty;
        OrigW = 0;
        OrigH = 0;
        NewW = 0;
        NewH = 0;
        Bytes = 0;
        MimeType = "image/jpeg";
    }
}

/// <summary>
/// Which settings slot a model choice is read from and written back to.
/// <see cref="Main"/> is the single model that does all work by default (agent, chat,
/// batch, translation and - unless an OCR model is configured - image reading).
/// <see cref="Ocr"/> is the optional dedicated vision model used only for reading
/// text/images when the user has explicitly set one.
/// </summary>
public enum LlmModelPurpose
{
    Main,
    Ocr
}

/// <summary>
/// Whether a model is known (from the provider catalog) to accept images.
/// Unknown is the common case for local servers that don't report capabilities;
/// callers treat it as "try it and see" rather than as a refusal.
/// </summary>
public enum VisionSupport
{
    Unknown,
    Yes,
    No
}

public sealed class LlmModelInfo
{
    public string Id { get; set; } = "";
    public bool IsLoaded { get; set; }
    public bool IsVision { get; set; }
    public List<string> LoadedInstanceIds { get; set; } = new();
}

public sealed class LlmModelCatalog
{
    public List<LlmModelInfo> AvailableModels { get; set; } = new();
    public List<LlmModelInfo> LoadedModels => AvailableModels.Where(m => m.IsLoaded).ToList();
}

public sealed class LlmImageTextBlock
{
    public string Text { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; }
    public float H { get; set; }
    public float FontSize { get; set; }
}

public sealed class LlmImageTextResult
{
    public string FullText { get; set; } = "";
    public string DetectedLanguage { get; set; } = "";
    public List<LlmImageTextBlock> Blocks { get; set; } = new();
}

public sealed class LlmTextTranslationResult
{
    public string TranslatedFullText { get; set; } = "";
    public List<string> Translations { get; set; } = new();
    public string TargetLanguage { get; set; } = "";
}

public sealed class LlmAgentRunReport
{
    public string Request { get; set; } = "";
    public string Model { get; set; } = "";
    public int LoopsUsed { get; set; }
    public int MaxLoops { get; set; }
    public bool Completed { get; set; }
    public int CommandsExecuted { get; set; }
    public int ReadOnlyCommandsExecuted { get; set; }
    public int WriteCommandsExecuted { get; set; }
    public int UndoOperationRecords { get; set; }
    public string StopReason { get; set; } = "";
    public List<string> Events { get; set; } = new();
    public string ModelSummary { get; set; } = "";
    public string FinishedUtc { get; set; } = "";
}

public class LlmAgentResponse
{
    public string? Thought { get; set; }
    public string? Message { get; set; }
    public List<LlmCommand> Commands { get; set; } = new();
}

public class LlmCommand
{
    public string Cmd { get; set; } = "";
    public string? Name { get; set; }       // For create_file name
    public string? Path { get; set; }       // For create_folder path (absolute or relative)
    public string? Root { get; set; }       // For search root director
    public string? Pattern { get; set; }    // For move by pattern
    public string? To { get; set; }         // Destination for move
    public string? File { get; set; }       // Single file for rename
    public string? NewName { get; set; }    // New name for rename
    public string? Content { get; set; }    // Content for create_file
    public bool IncludeMetadata { get; set; } // For list_dir
    public int? Offset { get; set; }        // Pagination cursor for list_dir/search/search_tags/read
    public int? Limit { get; set; }         // Page size for list_dir/search/search_tags; char cap for read (max 12000)
    public string? Sort { get; set; }       // For list_dir/search/search_tags: name|size|date|size_desc|date_desc
    public int? MinSize { get; set; }       // For search/search_tags: minimum file size in bytes
    public int? MaxSize { get; set; }       // For search/search_tags: maximum file size in bytes
    public string? Ext { get; set; }        // For search: filter results by extension (e.g. ".txt" or "txt")
    public string? Query { get; set; }      // For grep: literal case-insensitive substring to search file contents
    public string? Question { get; set; }   // For read_image: what to look for in the image (optional free-form question)
    public int? MaxDepth { get; set; }      // For search/grep: max folder depth below root (1 = files in root only)
    public string? Exclude { get; set; }    // For search/grep: comma-separated directory names to skip (e.g. "bin,obj,.git")
    public bool IgnoreCase { get; set; } = true; // For grep
    public bool Context { get; set; }       // For grep: include one line of context around each match
    public List<string>? Tags { get; set; } // Tags for tag command
    public List<string>? Files { get; set; } // Files to move or tag
    public string? MatchMode { get; set; } // For search_tags/list_tags: "all" (default, AND) or "any" (OR)
}
