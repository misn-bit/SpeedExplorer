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
        sb.AppendLine("- {\"cmd\":\"read\",\"path\":\"file.txt\"} : read the contents of a text file (capped). Use this to sort or classify files by content.");
        if (searchEnabled)
            sb.AppendLine("- {\"cmd\":\"search\",\"root\":\"./\",\"pattern\":\"*.jpg\"} : recursive search (root may be \"./\" or an absolute path).");
        if (taggingEnabled)
            sb.AppendLine("- {\"cmd\":\"search_tags\",\"tags\":[\"important\"]} : find files by tags.");
        sb.AppendLine("- {\"cmd\":\"create_folder\",\"path\":\"FolderName\"} : create a folder (absolute or relative).");
        sb.AppendLine("- {\"cmd\":\"move\",\"files\":[\"file1.txt\"],\"to\":\"./Destination\"} : move exact files (absolute or relative destination).");
        sb.AppendLine("- {\"cmd\":\"move\",\"pattern\":\"*.pdf\",\"to\":\"./Destination\"} : move files by glob pattern.");
        sb.AppendLine("- {\"cmd\":\"rename\",\"file\":\"oldname.txt\",\"newName\":\"newname.md\"} : rename one file.");
        sb.AppendLine("- {\"cmd\":\"create_file\",\"name\":\"script.py\",\"content\":\"text\"} : create a new file (auto-renamed if one exists).");
        if (taggingEnabled)
            sb.AppendLine("- {\"cmd\":\"tag\",\"files\":[\"photo.jpg\"],\"tags\":[\"nature\"]} : add tags.");
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("1. Prefer one focused step per loop; verify with list_dir/read/search before finishing.");
        sb.AppendLine("2. Use './' or relative paths for the current folder; absolute paths only when the user asked for them.");
        sb.AppendLine("3. After writes, expect refreshed context: do not repeat the same list_dir right after a write. The app appends '[Context refresh]' messages (a fresh directory snapshot and/or an 'earlier work' digest) as you go; always treat the most recent one as authoritative.");
        sb.AppendLine("4. When the request is satisfied, return commands:[] and your final reply in 'message'.");
        sb.AppendLine("5. Do not invent flags or fields (no 'plan', 'is_done', 'context_policy').");

        return sb.ToString();
    }

    public static object GetAgenticJsonSchema(bool taggingEnabled, bool searchEnabled)
    {
        var createFolderSchema = new { type = "object", properties = new { cmd = new { @const = "create_folder" }, path = new { type = "string" } }, required = new[] { "cmd", "path" }, additionalProperties = false };
        var moveSchema = new { type = "object", properties = new { cmd = new { @const = "move" }, to = new { type = "string" }, files = new { type = "array", items = new { type = "string" } }, pattern = new { type = "string" } }, required = new[] { "cmd", "to" }, additionalProperties = false };
        var renameSchema = new { type = "object", properties = new { cmd = new { @const = "rename" }, file = new { type = "string" }, newName = new { type = "string" } }, required = new[] { "cmd", "file", "newName" }, additionalProperties = false };
        var createFileSchema = new { type = "object", properties = new { cmd = new { @const = "create_file" }, name = new { type = "string" }, content = new { type = "string" } }, required = new[] { "cmd", "name" }, additionalProperties = false };
        var listDirSchema = new { type = "object", properties = new { cmd = new { @const = "list_dir" }, path = new { type = "string" }, include_metadata = new { type = "boolean" } }, required = new[] { "cmd" }, additionalProperties = false };
        var readSchema = new { type = "object", properties = new { cmd = new { @const = "read" }, path = new { type = "string" } }, required = new[] { "cmd", "path" }, additionalProperties = false };
        var searchSchema = new { type = "object", properties = new { cmd = new { @const = "search" }, root = new { type = "string" }, pattern = new { type = "string" } }, required = new[] { "cmd", "pattern" }, additionalProperties = false };
        var searchTagsSchema = new { type = "object", properties = new { cmd = new { @const = "search_tags" }, tags = new { type = "array", items = new { type = "string" } } }, required = new[] { "cmd", "tags" }, additionalProperties = false };
        var tagSchema = new { type = "object", properties = new { cmd = new { @const = "tag" }, files = new { type = "array", items = new { type = "string" } }, tags = new { type = "array", items = new { type = "string" } } }, required = new[] { "cmd", "files", "tags" }, additionalProperties = false };

        var commandSchemas = new List<object> { createFolderSchema, moveSchema, renameSchema, createFileSchema, listDirSchema, readSchema };
        if (searchEnabled) commandSchemas.Add(searchSchema);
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
