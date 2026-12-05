using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer;

/// <summary>
/// Manages the autonomous execution loop for file-related operations.
///
/// Design (pi-style):
/// - The app builds the initial directory snapshot at run start (capped) and injects it into the
///   system prompt. It is refreshed after any loop that executed a mutating command, never after
///   read-only loops. The model still has list_dir/read/search to inspect state itself.
/// - The model returns strict JSON {thought, message, commands[]}. There is no is_done flag:
///   returning an empty commands array is the natural signal that the task is complete.
/// - History is a real message-shaped conversation: system + user objective + per-loop
///   (assistant turn -> user feedback) pairs, compacted to keep short local context windows small.
/// - Max loops is a pure safety limiter, not a completion signal.
///
/// Prompt-cache friendliness:
/// - The system message is byte-identical across loops (base prompt + directory only), and
///   the conversation is strictly append-only. Backends like llama-server reuse the KV cache
///   for the longest matching token prefix, so each loop only prefills the newly appended
///   message instead of reprocessing the whole prompt.
/// - Volatile context (fresh directory snapshot, older-loop digests) therefore rides along
///   as trailing "[Context refresh]" user messages, appended only when it actually changes.
/// - Trimming old verbatim turns is the one prefix-breaking operation, so it is rare
///   (generous cap) and always mirrored into the digest that gets re-sent afterwards.
/// </summary>
public class LlmAgentRunner
{
    private readonly LlmModelManager _modelManager;

    public string LastAgentFinalResponse { get; private set; } = "";
    public LlmAgentRunReport? LastAgentRunReport { get; private set; }

    public LlmAgentRunner(LlmModelManager modelManager)
    {
        _modelManager = modelManager;
    }

    public async Task<List<FileOperation>> RunAgenticTaskAsync(
        List<ChatMessage> history,
        string currentDirectory,
        bool taggingEnabled,
        bool searchEnabled,
        LlmExecutor executor,
        IProgress<string>? progress,
        string apiUrl,
        string? modelOverride = null,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Current;
        int maxLoops = Math.Clamp(settings.LlmAgentMaxLoops, 1, 100);
        string model = string.IsNullOrWhiteSpace(modelOverride) ? settings.LlmModelName : modelOverride;
        string requestUrl = LlmModelManager.GetCompletionsApiUrl(settings.LlmChatApiUrl, apiUrl);

        string userObjective = history
            .LastOrDefault(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
            ?.Content?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(userObjective))
            userObjective = "(no user request provided)";

        LastAgentFinalResponse = "";
        LastAgentRunReport = null;

        // App-built snapshot injected at run start; refreshed after any write loop.
        // All disk-bound work below runs on a pool thread: this method is awaited from
        // the UI thread with no ConfigureAwait, so synchronous directory walks and file
        // reads here would otherwise block the message pump and freeze the whole window.
        string snapshot = await Task.Run(() => LlmPromptBuilder.BuildAgentSnapshot(currentDirectory));
        bool snapshotDirty = false;

        // Bounded digest of older summaries dropped from the verbatim conversation.
        // Re-sent inside [Context refresh] messages (never in the system prompt, so the
        // system prefix stays cacheable).
        const int maxVerbatimTurns = 16; // assistant + user feedback pairs kept verbatim

        var conversation = new List<ConvEntry>(); // real message-shaped turns (bounded, append-only)
        var turnSummaries = new List<string>(); // per-assistant-turn loop summary (bounded)
        var digestHistory = new Queue<string>(); // older summaries (bounded)
        bool contextSent = false; // has a [Context refresh] message been appended yet?
        int lastDigestSent = 0; // digest queue length when it was last included in a refresh

        var allOps = new List<FileOperation>();
        var runNotes = new List<string>();
        bool completed = false;
        string stopReason = "";
        string finalMessage = "";
        string lastSentSignature = ""; // signature of the commands sent in the previous loop
        int loopCount = 0;
        int totalCommands = 0;
        int totalReadOnlyCommands = 0;
        int totalWriteCommands = 0;

        string basePrompt = LlmPromptBuilder.GetAgenticSystemPrompt(taggingEnabled, searchEnabled);

        // Stable for the whole run: keeps the system prefix cacheable across loops.
        string systemContent = BuildSystemContent(basePrompt, currentDirectory);

        while (loopCount < maxLoops)
        {
            cancellationToken.ThrowIfCancellationRequested();
            loopCount++;

            // Refresh the snapshot if anything was written in a previous loop.
            bool snapshotRefreshed = snapshotDirty;
            if (snapshotRefreshed)
            {
                snapshot = await Task.Run(() => LlmPromptBuilder.BuildAgentSnapshot(currentDirectory));
                snapshotDirty = false;
            }

            // Append volatile context as a trailing message instead of mutating the
            // system prompt, and only when it actually changed. This keeps every
            // request a strict prefix-extension of the previous one so the backend
            // can reuse its KV cache instead of reprocessing the whole prompt.
            bool includeSnapshot = !contextSent || snapshotRefreshed;
            bool includeDigest = digestHistory.Count > lastDigestSent;
            if (includeSnapshot || includeDigest)
            {
                var ctxParts = new List<string>();
                if (includeSnapshot)
                    ctxParts.Add("[Current Directory Snapshot]\n" + snapshot);
                if (includeDigest)
                    ctxParts.Add("[Earlier work in this run]\n" + BuildDigest(digestHistory));
                conversation.Add(new ConvEntry("user", new { role = "user", content = "[Context refresh]\n" + string.Join("\n\n", ctxParts) }, isContext: true));
                contextSent = true;
                lastDigestSent = digestHistory.Count;
            }

            var messages = new List<object>
            {
                new { role = "system", content = systemContent },
                new { role = "user", content = userObjective }
            };
            messages.AddRange(conversation.Select(e => e.Message));

            progress?.Report($"[Loop {loopCount}/{maxLoops}] Thinking...");

            var requestData = new
            {
                model = model,
                messages = messages,
                response_format = LlmPromptBuilder.GetAgenticJsonSchema(taggingEnabled, searchEnabled),
                stream = false
            };

            string json = JsonSerializer.Serialize(requestData, new JsonSerializerOptions { WriteIndented = true });
            LlmDebugLogger.LogRequest("", $"Agent Loop {loopCount}", "", json);

            string responseString;
            try
            {
                var (success, status, body) = await PostLlmRequestAsync(requestUrl, json, cancellationToken);
                responseString = body;
                LlmDebugLogger.LogResponse(responseString);

                if (!success)
                {
                    bool retried = false;
                    if (status == HttpStatusCode.BadRequest || IsLikelyChannelError(responseString))
                    {
                        // Retry once as plain text for backends that reject structured output variants.
                        var textRequestData = new
                        {
                            model = model,
                            messages = messages,
                            response_format = new { type = "text" },
                            stream = false
                        };
                        string textJson = JsonSerializer.Serialize(textRequestData, new JsonSerializerOptions { WriteIndented = true });
                        var (textSuccess, _, textBody) = await PostLlmRequestAsync(requestUrl, textJson, cancellationToken);
                        responseString = textBody;
                        LlmDebugLogger.LogResponse(responseString);
                        if (textSuccess)
                        {
                            retried = true;
                        }
                        else
                        {
                            // Retry once without any response_format.
                            var noSchemaRequestData = new { model = model, messages = messages, stream = false };
                            string noSchemaJson = JsonSerializer.Serialize(noSchemaRequestData, new JsonSerializerOptions { WriteIndented = true });
                            var (noSchemaSuccess, noSchemaStatus, noSchemaBody) = await PostLlmRequestAsync(requestUrl, noSchemaJson, cancellationToken);
                            responseString = noSchemaBody;
                            LlmDebugLogger.LogResponse(responseString);
                            retried = noSchemaSuccess;
                            if (!retried)
                                status = noSchemaStatus;
                        }
                    }

                    if (!retried)
                    {
                        stopReason = $"API failed: {status}";
                        LlmDebugLogger.LogError($"Agent loop API failed: {status} - {responseString}");
                        progress?.Report($"[Error] {stopReason}");
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                stopReason = $"Network error: {ex.Message}";
                progress?.Report($"[Error] {stopReason}");
                break;
            }

            string contentStr = LlmModelManager.ExtractAssistantContent(responseString);
            if (string.IsNullOrWhiteSpace(contentStr))
                contentStr = responseString;

            LlmAgentResponse agentResp;
            try
            {
                agentResp = LlmParsers.ParseAgenticResponse(contentStr);
            }
            catch (Exception ex)
            {
                progress?.Report("[Repair] Agent returned malformed JSON. Attempting repair...");
                var repaired = await TryRepairAgentResponseAsync(requestUrl, model, contentStr, taggingEnabled, searchEnabled, cancellationToken);
                if (repaired != null)
                {
                    agentResp = repaired;
                    progress?.Report("[Repair] Recovered agent response.");
                }
                else
                {
                    stopReason = $"Agent returned invalid JSON: {ex.Message}";
                    progress?.Report($"[Error] {stopReason}");
                    break;
                }
            }

            if (!string.IsNullOrEmpty(agentResp.Thought))
                progress?.Report($"💡 Thought: {agentResp.Thought}");

            var commandsToExecute = SummarizeCommandsForExecutor(agentResp.Commands);

            if (commandsToExecute.Count == 0)
            {
                // Natural termination: the model returned no commands -> task is done.
                completed = true;
                finalMessage = (agentResp.Message ?? "").Trim();
                stopReason = "Agent reported the task complete.";
                progress?.Report("✨ [Agent finished successfully]");
                runNotes.Add($"Loop {loopCount}: task complete (model returned no commands).");
                break;
            }

            // Execute commands.
            int readOnlyCount = commandsToExecute.Count(c => IsReadOnlyAgentCommand(c.Cmd));
            totalCommands += commandsToExecute.Count;
            totalReadOnlyCommands += readOnlyCount;
            totalWriteCommands += commandsToExecute.Count - readOnlyCount;

            progress?.Report($"⚙️ Executing {commandsToExecute.Count} command(s)...");
            // Command execution is synchronous disk work (directory walks, grep reads,
            // writes, tag persistence). Run it off the UI thread so a large tree or a
            // slow scan stays a slow loop instead of a frozen window. The executor is
            // per-run and only touched from this loop, so no extra locking is needed.
            var (feedbackList, ops) = await Task.Run(() => executor.ExecuteAgenticCommands(commandsToExecute));
            allOps.AddRange(ops);

            bool anyWrite = commandsToExecute.Any(c => !IsReadOnlyAgentCommand(c.Cmd));
            if (anyWrite)
                snapshotDirty = true;

            string feedback = BuildAgentFeedbackForHistory(feedbackList);
            string loopSummary = SummarizeCommands(commandsToExecute);

            runNotes.Add($"Loop {loopCount}: {loopSummary} ({ops.Count} op record(s))");

            progress?.Report($"✅ Feedback received ({feedbackList.Count} items).");

            // Real per-loop turn in history. Include the commands the model sent
            // so the next loop sees what it already did (and avoids repeating it).
            var turnParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(agentResp.Thought))
                turnParts.Add($"Thought: {agentResp.Thought}");
            if (!string.IsNullOrWhiteSpace(loopSummary) && !string.Equals(loopSummary, "no commands", StringComparison.OrdinalIgnoreCase))
                turnParts.Add($"Sent: {loopSummary}");
            string assistantTurn = turnParts.Count > 0 ? string.Join(" ", turnParts) : "(no thought)";

            // Guard against the model repeating the exact same command(s) back-to-back:
            // tell it plainly what came back so it changes what it does.
            if (!string.IsNullOrWhiteSpace(loopSummary) && loopSummary == lastSentSignature)
            {
                feedback += "\n[Notice] You sent this exact command(s) in the immediately previous loop. The feedback above is what came back. Change your approach, or return commands:[] with your final message.";
            }
            lastSentSignature = loopSummary;

            conversation.Add(new ConvEntry("assistant", new { role = "assistant", content = assistantTurn }));
            conversation.Add(new ConvEntry("user", new { role = "user", content = feedback }));
            turnSummaries.Add($"Loop {loopCount}: {loopSummary}");

            // Bounded history: summarize older turns into the digest. NOTE: every dropped
            // message shifts the token prefix and forces the backend to reprocess, so we
            // count real turns (context refresh messages don't count) and the cap is
            // generous enough that typical runs never trim at all.
            int verbatimTurns = conversation.Count(e => !e.IsContext && e.Role == "assistant");
            while (verbatimTurns > maxVerbatimTurns)
            {
                // Drop oldest assistant turn + its feedback turn, skipping context refreshes.
                int idx = conversation.FindIndex(e => !e.IsContext);
                if (idx < 0) break;
                conversation.RemoveAt(idx); // oldest assistant turn
                int after = idx;
                while (after < conversation.Count && conversation[after].IsContext) after++;
                if (after < conversation.Count) conversation.RemoveAt(after); // its feedback turn
                string dropped = turnSummaries.Count > 0 ? turnSummaries[0] : "(older loop)";
                if (turnSummaries.Count > 0) turnSummaries.RemoveAt(0);
                digestHistory.Enqueue(dropped);
                // Trim digest queue.
                while (digestHistory.Count > maxDigestEntries)
                    digestHistory.Dequeue();
                verbatimTurns--;
            }
        }

        if (!completed && string.IsNullOrEmpty(stopReason))
        {
            if (loopCount >= maxLoops)
            {
                stopReason = $"Reached max step limit ({maxLoops}) without the model reporting completion.";
                progress?.Report($"🛑 [{stopReason}]");
            }
            else
            {
                stopReason = "Loop ended unexpectedly.";
            }
        }

        if (string.IsNullOrWhiteSpace(finalMessage))
        {
            finalMessage = BuildAgentFallbackResponse(allOps.Count, completed, stopReason);
        }

        LastAgentFinalResponse = finalMessage;
        LastAgentRunReport = new LlmAgentRunReport
        {
            Request = userObjective,
            Model = model,
            LoopsUsed = loopCount,
            MaxLoops = maxLoops,
            Completed = completed,
            CommandsExecuted = totalCommands,
            ReadOnlyCommandsExecuted = totalReadOnlyCommands,
            WriteCommandsExecuted = totalWriteCommands,
            UndoOperationRecords = allOps.Count,
            StopReason = stopReason,
            Events = runNotes,
            ModelSummary = finalMessage,
            FinishedUtc = DateTime.UtcNow.ToString("o")
        };

        if (!string.IsNullOrWhiteSpace(stopReason))
            LlmDebugLogger.LogError($"Agent loop finished: {stopReason}");

        return allOps;
    }

    // ----- helpers -----

    private static string BuildSystemContent(string basePrompt, string currentDirectory)
    {
        // Deliberately contains NOTHING volatile (no snapshot, no digests) so it is
        // byte-identical on every loop of a run and the backend can reuse its KV cache.
        var sb = new StringBuilder();
        sb.Append(basePrompt.TrimEnd());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("Current directory: " + currentDirectory);
        return sb.ToString();
    }

    private static string BuildDigest(Queue<string> digestHistory)
    {
        // Older summaries dropped from the verbatim conversation, oldest first.
        return string.Join("\n", digestHistory.TakeLast(maxDigestEntries));
    }

    private static string BuildAgentFallbackResponse(int operationCount, bool completed, string stopReason)
    {
        string opsText = operationCount > 0
            ? $"{operationCount} file operation record(s) were made."
            : "No file changes were made.";
        if (completed)
        {
            return $"Done — {opsText}";
        }
        if (!string.IsNullOrWhiteSpace(stopReason))
        {
            return $"Stopped — {opsText} Reason: {stopReason}";
        }
        return $"Stopped — {opsText}";
    }

    private static string SummarizeCommands(List<LlmCommand> commands)
    {
        if (commands == null || commands.Count == 0) return "no commands";
        var parts = new List<string>();
        foreach (var cmd in commands.Take(6))
        {
            string name = (cmd.Cmd ?? "?").ToLowerInvariant();
            switch (name)
            {
                case "move":
                    string moveDesc = !string.IsNullOrWhiteSpace(cmd.Pattern)
                        ? $"pattern '{cmd.Pattern}'"
                        : $"{cmd.Files?.Count ?? 0} file(s)";
                    parts.Add($"move {moveDesc} -> {cmd.To}");
                    break;
                case "rename":
                    parts.Add($"rename {cmd.File} -> {cmd.NewName}");
                    break;
                case "create_folder":
                    parts.Add($"create_folder {cmd.Path}");
                    break;
                case "create_file":
                    parts.Add($"create_file {cmd.Name}");
                    break;
                case "list_dir":
                    parts.Add($"list_dir {cmd.Path ?? "./"}");
                    break;
                case "read":
                    parts.Add($"read {cmd.Path}");
                    break;
                case "search":
                    parts.Add($"search {cmd.Pattern ?? "?"}");
                    break;
                case "search_tags":
                    parts.Add($"search_tags [{(cmd.Tags != null && cmd.Tags.Count > 0 ? string.Join(",", cmd.Tags) : "*")}]{(cmd.MatchMode == "any" ? " (any)" : "")}");
                    break;
                case "list_tags":
                    parts.Add($"list_tags{(string.IsNullOrWhiteSpace(cmd.Query) ? "" : $" '{cmd.Query}'")}");
                    break;
                case "tag":
                    parts.Add($"tag {cmd.Files?.Count ?? 0} file(s)");
                    break;
                default:
                    parts.Add(name);
                    break;
            }
        }
        if (commands.Count > 6) parts.Add($"+{commands.Count - 6} more");
        return string.Join("; ", parts);
    }

    private static List<LlmCommand> SummarizeCommandsForExecutor(List<LlmCommand> commands)
    {
        // Dedup identical commands (same cmd + same key args) — the model often repeats
        // the same command twice in one loop.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<LlmCommand>();
        foreach (var cmd in commands ?? new List<LlmCommand>())
        {
            if (cmd == null || string.IsNullOrWhiteSpace(cmd.Cmd)) continue;
            string key = $"{(cmd.Cmd ?? "").ToLowerInvariant()}|{cmd.Path}|{cmd.Root}|{cmd.Pattern}|{cmd.To}|{cmd.File}|{cmd.NewName}|{cmd.Name}|{(cmd.Tags != null ? string.Join(",", cmd.Tags) : "")}|{(cmd.Files != null ? string.Join(",", cmd.Files) : "")}";
            if (!seen.Add(key)) continue;
            result.Add(cmd);
        }
        return result;
    }

    private static bool IsReadOnlyAgentCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return false;
        return LlmParsers.IsReadOnlyAgentCommand(cmd);
    }

    private static bool IsLikelyChannelError(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText)) return false;
        var lower = responseText.ToLowerInvariant();
        return lower.Contains("reasoning") ||
               lower.Contains("channel") ||
               lower.Contains("thinking") ||
               lower.Contains("stream_options");
    }

    private static string BuildAgentFeedbackForHistory(List<string> feedbackItems)
    {
        if (feedbackItems == null || feedbackItems.Count == 0)
            return "(no feedback)";

        var sb = new StringBuilder();
        sb.AppendLine("[Execution feedback for this loop]");
        int itemCount = 0;
        int totalChars = 0;

        foreach (var item in feedbackItems)
        {
            if (itemCount >= 10)
            {
                sb.AppendLine($"...({feedbackItems.Count - itemCount} more feedback item(s) not shown)");
                break;
            }

            string compact = CompactFeedbackItem(item);
            if (string.IsNullOrWhiteSpace(compact)) continue;

            if (totalChars + compact.Length > 6000)
            {
                sb.AppendLine("...(feedback truncated)");
                break;
            }

            sb.AppendLine(compact);
            sb.AppendLine();
            totalChars += compact.Length;
            itemCount++;
        }

        return sb.ToString().TrimEnd();
    }

    private static string CompactFeedbackItem(string item)
    {
        if (string.IsNullOrWhiteSpace(item)) return "";

        string trimmed = item.Trim();

        // For read results, keep the whole thing (cap at 3000 chars).
        if (trimmed.StartsWith("[read", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Length > 3000 ? trimmed.Substring(0, 3000) + "...(truncated)" : trimmed;
        }

        // For list_dir / search / search_tags dumps: keep the header AND the
        // actual entries (bounded) plus the summary line — the model needs to
        // see WHAT it listed, not just the total count.
        if (trimmed.StartsWith("[list_dir", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("[search", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("[summary]", StringComparison.OrdinalIgnoreCase))
        {
            var lines = trimmed.Split('\n');
            string? summaryLine = null;
            var entryLines = new List<string>();

            foreach (var line in lines)
            {
                var t = line.Trim();
                if (t.StartsWith("[summary]", StringComparison.OrdinalIgnoreCase))
                {
                    summaryLine = t;
                    continue;
                }
                entryLines.Add(line);
            }

            var sb = new StringBuilder();
            const int maxEntries = 40;
            int shown = 0;
            foreach (var line in entryLines)
            {
                if (shown >= maxEntries)
                {
                    sb.AppendLine($"...({entryLines.Count - shown} more line(s) not shown)");
                    break;
                }
                sb.AppendLine(line);
                shown++;
            }
            if (!string.IsNullOrWhiteSpace(summaryLine))
                sb.AppendLine(summaryLine);

            var result = sb.ToString().TrimEnd();
            return result.Length > 2500 ? result.Substring(0, 2500) + "...(truncated)" : result;
        }

        return trimmed.Length > 800 ? trimmed.Substring(0, 800) + "..." : trimmed;
    }
    private async Task<LlmAgentResponse?> TryRepairAgentResponseAsync(
        string requestUrl,
        string model,
        string rawResponseText,
        bool taggingEnabled,
        bool searchEnabled,
        CancellationToken cancellationToken)
    {
        try
        {
            // A short repair prompt with the model's own malformed output as evidence.
            var repairMessages = new List<object>
            {
                new { role = "system", content = "You repair malformed agent JSON. Reply with ONLY valid JSON: {\"thought\": \"...\", \"message\": \"...\", \"commands\": [...]}. Use the user's original intent and the malformed output below." },
                new { role = "user", content = $"Malformed output:\n{rawResponseText}" }
            };

            var repairData = new
            {
                model = model,
                messages = repairMessages,
                response_format = LlmPromptBuilder.GetAgenticJsonSchema(taggingEnabled, searchEnabled),
                stream = false
            };
            string repairJson = JsonSerializer.Serialize(repairData, new JsonSerializerOptions { WriteIndented = true });

            var (success, status, responseString) = await PostLlmRequestAsync(requestUrl, repairJson, cancellationToken);
            LlmDebugLogger.LogResponse(responseString);

            if (!success)
            {
                LlmDebugLogger.LogError($"Agent repair API failed: {status} - {responseString}");
                return null;
            }

            string contentStr = LlmModelManager.ExtractAssistantContent(responseString);
            if (string.IsNullOrWhiteSpace(contentStr))
                contentStr = responseString;

            return LlmParsers.ParseAgenticResponse(contentStr);
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Agent repair exception: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Per-request deadline for agent-loop HTTP calls. The shared HttpClient is
    /// configured with an infinite timeout, so without this a stalled or dead backend
    /// would hang the whole run forever with nothing to abort it.
    /// </summary>
    private const int AgentRequestTimeoutSeconds = 300;

    /// <summary>
    /// Posts one JSON body to the LLM backend with its own bounded timeout, linked to
    /// the caller's cancellation token. A backend that stops answering surfaces as a
    /// TimeoutException instead of an endless wait.
    /// </summary>
    private static async Task<(bool Success, HttpStatusCode Status, string Body)> PostLlmRequestAsync(
        string requestUrl, string json, CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(AgentRequestTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await LlmModelManager.HttpClient.PostAsync(requestUrl, content, linked.Token);
            string body = await response.Content.ReadAsStringAsync(linked.Token);
            return (response.IsSuccessStatusCode, response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"LLM request timed out after {AgentRequestTimeoutSeconds}s with no response from the backend.");
        }
    }

    private const int maxDigestEntries = 12;

    /// <summary>
    /// One entry of the append-only conversation. Context refresh messages are marked
    /// so history trimming can skip them and keep assistant/feedback pairs aligned.
    /// </summary>
    private sealed class ConvEntry
    {
        public string Role { get; }
        public object Message { get; }
        public bool IsContext { get; }

        public ConvEntry(string role, object message, bool isContext = false)
        {
            Role = role;
            Message = message;
            IsContext = isContext;
        }
    }
}
