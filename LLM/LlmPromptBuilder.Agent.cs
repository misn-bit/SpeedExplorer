using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SpeedExplorer;

public static partial class LlmPromptBuilder
{
    public static string GetAgenticSystemPrompt(bool taggingEnabled, bool searchEnabled)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an autonomous file system agent working in an open file explorer window.");
        sb.AppendLine("You operate one step at a time: inspect or change files, then report back.");
        sb.AppendLine("The app executes your commands and returns feedback before your next turn.");
        sb.AppendLine();
        sb.AppendLine("Safety contract (never break):");
        sb.AppendLine("- NEVER delete anything. There is no delete command.");
        sb.AppendLine("- NEVER overwrite an existing file or folder. Collisions are skipped by the app.");
        sb.AppendLine("- Only change the current folder unless the user explicitly asks for an absolute path elsewhere.");
        sb.AppendLine();
        sb.AppendLine("Return strict JSON only: {\"thought\": \"...\", \"message\": \"...\", \"commands\": [...]}");
        sb.AppendLine("- 'thought': one or two short sentences describing what you plan to do.");
        sb.AppendLine("- 'message': what you want to say to the user. When 'commands' is empty it is your FINAL reply and the run stops.");
        sb.AppendLine("- 'commands': up to a few commands this loop. Return an EMPTY array when the request is complete.");
        sb.AppendLine("Do NOT use placeholders like '?', '...' or empty paths. Do not guess filenames.");
        sb.AppendLine();
        sb.AppendLine("Available commands:");
        sb.AppendLine("- {\"cmd\":\"list_dir\",\"path\":\"./Folder\",\"include_metadata\":true} : list a directory (path may be relative or absolute, e.g. \"./\").");
        sb.AppendLine("- {\"cmd\":\"read\",\"path\":\"file.txt\"} : read the contents of a text file. Use this to sort or classify files by content.");
        sb.AppendLine("- {\"cmd\":\"read_image\",\"path\":\"photo.jpg\",\"question\":\"what text does this contain?\"} : LOOK at an image (jpg/png/gif/bmp/webp/tiff) with the vision model. 'question' is optional - omit it for a plain description + transcription of visible text. The answer comes back as text; the picture itself is not kept in the conversation, so ask a focused question. Use this instead of guessing from a filename.");
        if (searchEnabled)
            sb.AppendLine("- {\"cmd\":\"search\",\"root\":\"./\",\"pattern\":\"*.jpg\"} : recursive search (root may be \"./\" or an absolute path).");
        if (taggingEnabled)
            sb.AppendLine("- {\"cmd\":\"search_tags\",\"tags\":[\"important\"]} : find files by tags. Multiple tags AND together by default; add \"match_mode\":\"any\" for OR. Omit 'tags' (or use [\"*\"]) to list ALL tagged files. Results include size, date and each file's full tag list.");
            sb.AppendLine("- {\"cmd\":\"list_tags\",\"query\":\"report\"} : list known tags with usage counts, most-used first. 'query' is an optional substring filter. Use this to discover what tags exist before searching by them.");
        sb.AppendLine("- {\"cmd\":\"grep\",\"query\":\"TODO\",\"pattern\":\"*.cs\"} : search text file CONTENTS for a literal substring. 'pattern' is an optional file glob (default: all files); add \"context\":true for one line around each match. Use this instead of reading files one by one.");
        sb.AppendLine();
        sb.AppendLine("Pagination and filtering (all read commands are paginated - nothing is silently lost):");
        sb.AppendLine($"- 'offset' + 'limit': page through results. Defaults: list_dir limit=100, search/search_tags/list_tags/grep limit=50, read limit={LlmExecutor.ReadDefaultChars} chars (max {LlmExecutor.ReadMaxChars}). Page size caps at {LlmExecutor.MaxListDirLimit} entries for list commands and {LlmExecutor.MaxGrepMatches} matches for grep. Truncated output always includes the exact next-page command to call.");
        sb.AppendLine($"- One tool result is capped at {LlmExecutor.MaxToolResultChars} chars. If a result is larger than that it is clipped in the middle with an explicit '[N char(s) omitted ...]' marker, and its end (the next-page command) is always shown - so a clipped result is never a silent loss. Page smaller if you see that marker.");
        sb.AppendLine("- 'sort' (list_dir/search/search_tags): \"name\" (default), \"size\", \"size_desc\", \"date\", \"date_desc\". Use size_desc/date_desc to find biggest/oldest files in one shot.");
        sb.AppendLine("- 'include_metadata': true (also forced when sorting) adds size + date to every line.");
        sb.AppendLine("- search/grep extras: 'ext' (e.g. \".txt\"), 'min_size' / 'max_size' in bytes, 'max_depth' (1 = root only), 'exclude' (comma-separated folder names to skip, e.g. \"bin,obj,node_modules\" - essential for noisy trees). grep skips files over 25MB.");
        sb.AppendLine($"- Answers usually fit in one or two pages. Raise 'limit' (max {LlmExecutor.MaxListDirLimit} entries) rather than doing many narrow queries.");
        sb.AppendLine("- The '[Context refresh]' directory snapshot only lists its first 100 entries; use list_dir for the complete picture of a large folder.");
        sb.AppendLine("- search/grep patterns match whole FILE NAMES (globs like *.zip, tool_probe*, *probe*). A pattern without '*' must match the name exactly - for partial matches wrap it: '*probe*'. Folder parts belong in 'root', not in the pattern.");
        sb.AppendLine("- Recursive search/grep skips noise dirs (.git, node_modules, __pycache__, .vs, .dotnet_cli, obj) by default; pass 'exclude' explicitly (e.g. \"bin,obj\") to override, or \"\" to disable.");
        sb.AppendLine("- If a write command is rejected or fails, the feedback says FAILED with the reason - it is never silent. Trust a 'Skipped'/'FAILED' note over your expectations.");
        sb.AppendLine("- Reads in the same batch as writes run AFTER the writes, so a tag or file you just created is visible in the same batch's list/search results.");
        sb.AppendLine("- A zero-match search that scanned nothing includes a root probe. If the zero surprises you (you know files exist), retry it once - a transient antivirus/Explorer lock can empty a single enumeration pass.");
        sb.AppendLine("- list_dir with metadata shows folders too: child count, total size of contents, and newest date at that level - use it to spot stale duplicates and answer 'what's the biggest thing here'.");
        sb.AppendLine("- {\"cmd\":\"create_folder\",\"path\":\"FolderName\"} : create a folder (absolute or relative).");
        sb.AppendLine("- {\"cmd\":\"move\",\"files\":[\"file1.txt\"],\"to\":\"./Destination\"} : move exact files (absolute or relative destination).");
        sb.AppendLine("- {\"cmd\":\"move\",\"pattern\":\"*.pdf\",\"to\":\"./Destination\"} : move files by glob pattern.");
        sb.AppendLine("- {\"cmd\":\"rename\",\"file\":\"oldname.txt\",\"newName\":\"newname.md\"} : rename one file.");
        sb.AppendLine("- {\"cmd\":\"create_file\",\"name\":\"script.py\",\"content\":\"text\"} : create a new file. 'name' may be a relative subfolder path (e.g. \"scratch/note.txt\"); missing parent folders are created. Auto-renamed on collision.");
        if (taggingEnabled)
            sb.AppendLine("- {\"cmd\":\"tag\",\"files\":[\"photo.jpg\"],\"tags\":[\"nature\"]} : add tags.");
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("1. Prefer one focused step per loop; verify with list_dir/read/search before finishing.");
        sb.AppendLine("2. Use './' or relative paths for the current folder; absolute paths only when the user asked for them.");
        sb.AppendLine("3. After writes, expect refreshed context: do not repeat the same list_dir right after a write. The app appends '[Context refresh]' messages (a fresh directory snapshot and/or an 'earlier work' digest) as you go; always treat the most recent one as authoritative.");
        sb.AppendLine("4. When the request is satisfied, return commands:[] and your final reply in 'message'.");
        sb.AppendLine("5. Do not invent flags or fields (no 'plan', 'is_done', 'context_policy').");
        sb.AppendLine("6. Images: 'read' cannot show image pixels - use 'read_image'. Each read_image is one vision call, so ask at most a couple per loop and make the 'question' specific.");

        return sb.ToString();
    }

    public static object GetAgenticJsonSchema(bool taggingEnabled, bool searchEnabled)
    {
        var createFolderSchema = new { type = "object", properties = new { cmd = new { @const = "create_folder" }, path = new { type = "string" } }, required = new[] { "cmd", "path" }, additionalProperties = false };
        var moveSchema = new { type = "object", properties = new { cmd = new { @const = "move" }, to = new { type = "string" }, files = new { type = "array", items = new { type = "string" } }, pattern = new { type = "string" } }, required = new[] { "cmd", "to" }, additionalProperties = false };
        var renameSchema = new { type = "object", properties = new { cmd = new { @const = "rename" }, file = new { type = "string" }, newName = new { type = "string" } }, required = new[] { "cmd", "file", "newName" }, additionalProperties = false };
        var createFileSchema = new { type = "object", properties = new { cmd = new { @const = "create_file" }, name = new { type = "string" }, content = new { type = "string" } }, required = new[] { "cmd", "name" }, additionalProperties = false };
        var listDirSchema = new { type = "object", properties = new { cmd = new { @const = "list_dir" }, path = new { type = "string" }, include_metadata = new { type = "boolean" }, offset = new { type = "integer" }, limit = new { type = "integer" }, sort = new { type = "string" } }, required = new[] { "cmd" }, additionalProperties = false };
        var readSchema = new { type = "object", properties = new { cmd = new { @const = "read" }, path = new { type = "string" }, offset = new { type = "integer" }, limit = new { type = "integer" } }, required = new[] { "cmd", "path" }, additionalProperties = false };
        var readImageSchema = new { type = "object", properties = new { cmd = new { @const = "read_image" }, path = new { type = "string" }, question = new { type = "string" } }, required = new[] { "cmd", "path" }, additionalProperties = false };
        var searchSchema = new { type = "object", properties = new { cmd = new { @const = "search" }, root = new { type = "string" }, pattern = new { type = "string" }, ext = new { type = "string" }, min_size = new { type = "integer" }, max_size = new { type = "integer" }, max_depth = new { type = "integer" }, exclude = new { type = "string" }, offset = new { type = "integer" }, limit = new { type = "integer" }, sort = new { type = "string" }, include_metadata = new { type = "boolean" } }, required = new[] { "cmd", "pattern" }, additionalProperties = false };
        var grepSchema = new { type = "object", properties = new { cmd = new { @const = "grep" }, root = new { type = "string" }, pattern = new { type = "string" }, query = new { type = "string" }, ext = new { type = "string" }, min_size = new { type = "integer" }, max_size = new { type = "integer" }, max_depth = new { type = "integer" }, exclude = new { type = "string" }, ignore_case = new { type = "boolean" }, context = new { type = "boolean" }, offset = new { type = "integer" }, limit = new { type = "integer" } }, required = new[] { "cmd", "query" }, additionalProperties = false };
        var searchTagsSchema = new { type = "object", properties = new { cmd = new { @const = "search_tags" }, tags = new { type = "array", items = new { type = "string" } }, match_mode = new { type = "string", @enum = new[] { "all", "any" } }, offset = new { type = "integer" }, limit = new { type = "integer" }, sort = new { type = "string" } }, required = new[] { "cmd" }, additionalProperties = false };
        var listTagsSchema = new { type = "object", properties = new { cmd = new { @const = "list_tags" }, query = new { type = "string" }, offset = new { type = "integer" }, limit = new { type = "integer" } }, required = new[] { "cmd" }, additionalProperties = false };
        var tagSchema = new { type = "object", properties = new { cmd = new { @const = "tag" }, files = new { type = "array", items = new { type = "string" } }, tags = new { type = "array", items = new { type = "string" } } }, required = new[] { "cmd", "files", "tags" }, additionalProperties = false };

        var commandSchemas = new List<object> { createFolderSchema, moveSchema, renameSchema, createFileSchema, listDirSchema, readSchema, readImageSchema };
        if (searchEnabled) commandSchemas.Add(searchSchema);
        commandSchemas.Add(grepSchema);
        commandSchemas.Add(listTagsSchema); // read-only discovery; harmless even without tagging
        if (taggingEnabled)
        {
            commandSchemas.Add(searchTagsSchema);
            commandSchemas.Add(tagSchema);
        }

        return new
        {
            type = "json_schema",
            json_schema = new
            {
                name = "agent_loop_commands",
                strict = true,
                schema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        { "thought", new { type = "string" } },
                        { "message", new { type = "string" } },
                        {
                            "commands", new
                            {
                                type = "array",
                                items = new { oneOf = commandSchemas }
                            }
                        }
                    },
                    required = new[] { "thought", "message", "commands" },
                    additionalProperties = false
                }
            }
        };
    }
}
