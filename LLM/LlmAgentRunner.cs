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
    private readonly LlmAgentImageReader _imageReader;
    private readonly Func<string, string, CancellationToken, Task<(bool Success, HttpStatusCode Status, string Body)>> _sendRequest;

    /// <summary>Most images worth reading in one loop. Each read is a full vision call.</summary>
    private const int MaxImageReadsPerLoop = 3;

    /// <summary>Hard cap on feedback ITEMS in one loop (independent of their size).</summary>
    private const int MaxFeedbackItems = 10;

    /// <summary>
    /// Slack above the producer's per-result cap in <see cref="CompactFeedbackItem"/>. Exists so
    /// the safety net can never be the thing that truncates a result the executor emitted whole.
    /// </summary>
    private const int SafetyNetChars = 2000;

    /// <summary>Extra headroom for loops that also read images (one short report per image).</summary>
    private const int FeedbackBudgetCharsWithImages = 8000;

    /// <summary>
    /// Rough chars-per-token used to turn the configured context window (a token count, because
    /// that is what the user knows from their server) into the char budgets this loop works in.
    /// Deliberately conservative: real text runs ~3.5-4 chars/token, minified or non-Latin text
    /// fewer, so an underestimate here only means trimming a little earlier.
    /// </summary>
    private const int CharsPerToken = 4;

    /// <summary>Smallest context window honoured, so a bad setting cannot starve the run.</summary>
    private const int MinContextTokens = 4096;

    public string LastAgentFinalResponse { get; private set; } = "";
    public LlmAgentRunReport? LastAgentRunReport { get; private set; }

    public LlmAgentRunner(LlmModelManager modelManager) : this(modelManager, PostLlmRequestAsync) { }

    internal LlmAgentRunner(LlmModelManager modelManager,
        Func<string, string, CancellationToken, Task<(bool Success, HttpStatusCode Status, string Body)>> sendRequest)
    {
        _modelManager = modelManager;
        _imageReader = new LlmAgentImageReader(modelManager);
        _sendRequest = sendRequest;
    }

    public async Task<List<FileOperation>> RunAgenticTaskAsync(
        List<ChatMessage> history,
        string currentDirectory,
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

        // Context accounting. LlmAgentContextTokens is the user's usable window in TOKENS;
        // everything below is derived from it in chars so the run cannot outgrow the model.
        // The window is split in two: half for the verbatim conversation, and the rest stays
        // available for the system prompt, the directory snapshot and this loop's tool results.
        int contextChars = Math.Clamp(settings.LlmAgentContextTokens, MinContextTokens, 4_000_000) * CharsPerToken;
        int historyBudgetChars = Math.Clamp(contextChars / 2, 16_000, 400_000);
        // Never below one maximum-size tool result, or the budget (not the producer) would be
        // the thing clipping results - which is exactly the bug this ceiling design removed.
        int feedbackBudgetChars = Math.Max(LlmExecutor.MaxToolResultChars, contextChars * 35 / 100);
        // A bigger window can afford to see more of the directory up front, which saves a
        // list_dir round trip; the snapshot stays bounded either way.
        int snapshotMaxEntries = Math.Clamp(contextChars / 300, 100, 500);

        // App-built snapshot injected at run start; refreshed after any write loop.
        // All disk-bound work below runs on a pool thread: this method is awaited from
        // the UI thread with no ConfigureAwait, so synchronous directory walks and file
        // reads here would otherwise block the message pump and freeze the whole window.
        string snapshot = await Task.Run(() => LlmPromptBuilder.BuildAgentSnapshot(currentDirectory, snapshotMaxEntries));
        bool snapshotDirty = false;

        // Bounded digest of older summaries dropped from the verbatim conversation.
        // Re-sent inside [Context refresh] messages (never in the system prompt, so the
        // system prefix stays cacheable).
        const int maxVerbatimTurns = 16; // assistant + user feedback pairs kept verbatim

        var conversation = new List<ConvEntry>(); // real message-shaped turns (bounded, append-only)
        int verbatimFeedbackChars = 0; // total chars of the kept feedback turns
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

        string basePrompt = LlmPromptBuilder.GetAgenticSystemPrompt();

        // Stable for the whole run: keeps the system prefix cacheable across loops.
        string systemContent = BuildSystemContent(basePrompt, currentDirectory);

        // Drops the oldest assistant+feedback pair until the verbatim history fits the
        // configured context window (or the turn cap, whichever bites first). Every dropped
        // message shifts the token prefix and forces the backend to reprocess, so this runs
        // only when there is actually something to drop.
        void TrimHistoryToBudget()
        {
            int verbatimTurns = conversation.Count(e => !e.IsContext && e.Role == "assistant");
            while (verbatimTurns > 0 &&
                   (verbatimTurns > maxVerbatimTurns || verbatimFeedbackChars > historyBudgetChars))
            {
                // Drop oldest assistant turn + its feedback turn, skipping context refreshes.
                int idx = conversation.FindIndex(e => !e.IsContext);
                if (idx < 0) break;
                conversation.RemoveAt(idx); // oldest assistant turn
                int after = idx;
                while (after < conversation.Count && conversation[after].IsContext) after++;
                if (after < conversation.Count)
                {
                    verbatimFeedbackChars -= conversation[after].MessageContent.Length;
                    conversation.RemoveAt(after); // its feedback turn
                }

                string dropped = turnSummaries.Count > 0 ? turnSummaries[0] : "(older loop)";
                if (turnSummaries.Count > 0) turnSummaries.RemoveAt(0);
                digestHistory.Enqueue(dropped);
                while (digestHistory.Count > maxDigestEntries)
                    digestHistory.Dequeue();

                verbatimTurns--;
            }
        }

        try
        {
            while (loopCount < maxLoops)
            {
                cancellationToken.ThrowIfCancellationRequested();
                loopCount++;
                TrimHistoryToBudget();

                // Refresh the snapshot if anything was written in a previous loop.
                bool snapshotRefreshed = snapshotDirty;
                if (snapshotRefreshed)
                {
                    snapshot = await Task.Run(() => LlmPromptBuilder.BuildAgentSnapshot(currentDirectory, snapshotMaxEntries));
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

                var requestData = BuildAgentRequest(
                    model,
                    messages,
                    LlmPromptBuilder.GetAgenticJsonSchema());

                string json = JsonSerializer.Serialize(requestData, new JsonSerializerOptions { WriteIndented = true });
                LlmDebugLogger.LogRequest("", $"Agent Loop {loopCount}", "", json);

                string responseString;
                try
                {
                    var (success, status, body) = await _sendRequest(requestUrl, json, cancellationToken);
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
                            var (textSuccess, _, textBody) = await _sendRequest(requestUrl, textJson, cancellationToken);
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
                                var (noSchemaSuccess, noSchemaStatus, noSchemaBody) = await _sendRequest(requestUrl, noSchemaJson, cancellationToken);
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
                    var repaired = await TryRepairAgentResponseAsync(requestUrl, model, contentStr, cancellationToken);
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

                // Vision commands (read_image) leave the text-only executor: they need their own
                // multimodal request. Running them first lets a batch that reads images and then
                // moves them act on what the vision pass reported.
                var imageCommands = commandsToExecute
                    .Where(c => string.Equals(c.Cmd, "read_image", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var textCommands = commandsToExecute
                    .Where(c => !string.Equals(c.Cmd, "read_image", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var imageFeedback = new List<string>();

                if (imageCommands.Count > 0)
                {
                    int read = Math.Min(imageCommands.Count, MaxImageReadsPerLoop);
                    progress?.Report($"🖼️ Reading {read} image(s) with the vision model...");
                    imageFeedback = await ReadImagesAsync(imageCommands.Take(read).ToList(), executor, requestUrl, model, cancellationToken);
                    if (imageCommands.Count > read)
                    {
                        imageFeedback.Add($"[read_image] Only {read} of {imageCommands.Count} requested images were read this loop (vision calls are expensive). Call read_image again for the rest.");
                    }
                }

                // Execute commands.
                int readOnlyCount = commandsToExecute.Count(c => IsReadOnlyAgentCommand(c.Cmd));
                totalCommands += commandsToExecute.Count;
                totalReadOnlyCommands += readOnlyCount;
                totalWriteCommands += commandsToExecute.Count - readOnlyCount;

                List<string> feedbackList = new List<string>(imageFeedback);
                int opRecordCount = 0;

                if (textCommands.Count > 0)
                {
                    progress?.Report($"⚙️ Executing {textCommands.Count} command(s)...");
                    // Command execution is synchronous disk work (directory walks, grep reads,
                    // writes, tag persistence). Run it off the UI thread so a large tree or a
                    // slow scan stays a slow loop instead of a frozen window. The executor is
                    // per-run and only touched from this loop, so no extra locking is needed.
                    try
                    {
                        var (executorFeedback, ops) = await Task.Run(() => executor.ExecuteAgenticCommands(textCommands));
                        allOps.AddRange(ops);
                        opRecordCount = ops.Count;
                        feedbackList.AddRange(executorFeedback);
                    }
                    catch
                    {
                        allOps.AddRange(executor.GetCompletedOperations());
                        throw;
                    }
                }

                bool anyWrite = textCommands.Any(c => !IsReadOnlyAgentCommand(c.Cmd));
                if (anyWrite)
                    snapshotDirty = true;

                string loopSummary = SummarizeCommands(commandsToExecute);

                runNotes.Add($"Loop {loopCount}: {loopSummary} ({opRecordCount} op record(s))");

                progress?.Report($"✅ Feedback received ({feedbackList.Count} items).");

                // An image report is the payload of its loop, so a loop that read images gets a
                // larger feedback budget than the text-only default.
                string feedback = BuildAgentFeedbackForHistory(
                    feedbackList,
                    feedbackBudgetChars + (imageFeedback.Count > 0 ? FeedbackBudgetCharsWithImages : 0));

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
                conversation.Add(new ConvEntry("user", new { role = "user", content = feedback }, messageContent: feedback));
                verbatimFeedbackChars += feedback.Length;
                turnSummaries.Add($"Loop {loopCount}: {loopSummary}");

                // History is trimmed BEFORE the next request, not after this one, so the guard
                // always sees what is actually about to be sent.
                TrimHistoryToBudget();
            }

        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Return the completed operations so the caller can register undo.
            stopReason = "Cancelled by the user.";
        }
        catch (Exception ex)
        {
            // Preserve completed writes even if a later step fails.
            stopReason = $"Agent stopped: {ex.Message}";
            LlmDebugLogger.LogError(stopReason);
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

    /// <summary>
    /// Runs the read_image commands of one loop. Each one is validated against the executor's
    /// path rules and then sent to the vision model as its own multimodal request; the returned
    /// reports become part of this loop's feedback text.
    /// </summary>
    private async Task<List<string>> ReadImagesAsync(
        List<LlmCommand> commands,
        LlmExecutor executor,
        string requestUrl,
        string model,
        CancellationToken cancellationToken)
    {
        var reports = new List<string>();

        foreach (var cmd in commands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!executor.TryResolveImageReadTarget(cmd.Path, out string fullPath, out string invalid))
                {
                    reports.Add(invalid);
                    continue;
                }

                reports.Add(await _imageReader.ReadImageAsync(fullPath, cmd.Question, requestUrl, model, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reports.Add($"[read_image {cmd.Path}] Error: {ex.Message}");
            }
        }

        return reports;
    }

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
                case "read_image":
                    parts.Add(string.IsNullOrWhiteSpace(cmd.Question)
                        ? $"read_image {cmd.Path}"
                        : $"read_image {cmd.Path} (\"{TruncateForSummary(cmd.Question, 60)}\")");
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

    private static string TruncateForSummary(string value, int max)
        => value.Length <= max ? value : value.Substring(0, max) + "...";

    private static List<LlmCommand> SummarizeCommandsForExecutor(List<LlmCommand> commands)
    {
        // Dedup identical commands (same cmd + same key args) — the model often repeats
        // the same command twice in one loop.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<LlmCommand>();
        foreach (var cmd in commands ?? new List<LlmCommand>())
        {
            if (cmd == null || string.IsNullOrWhiteSpace(cmd.Cmd)) continue;
            string key = $"{(cmd.Cmd ?? "").ToLowerInvariant()}|{cmd.Path}|{cmd.Root}|{cmd.Pattern}|{cmd.To}|{cmd.File}|{cmd.NewName}|{cmd.Name}|{(cmd.Tags != null ? string.Join(",", cmd.Tags) : "")}|{(cmd.Files != null ? string.Join(",", cmd.Files) : "")}|{cmd.Question}";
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

    /// <summary>
    /// Builds the user message that carries this loop's tool results.
    ///
    /// Budget accounting only: every item is already capped by the producer at
    /// <see cref="LlmExecutor.MaxToolResultChars"/>, so this never re-truncates a single result.
    /// The budget exists to stop a runaway batch (10 items x 24k) from eating the whole context
    /// window in one turn; when it bites, the note says so instead of silently cutting.
    /// </summary>
    private static string BuildAgentFeedbackForHistory(List<string> feedbackItems, int maxChars)
    {
        if (feedbackItems == null || feedbackItems.Count == 0)
            return "(no feedback)";

        var sb = new StringBuilder();
        sb.AppendLine("[Execution feedback for this loop]");
        int itemCount = 0;
        int totalChars = 0;

        foreach (var item in feedbackItems)
        {
            if (itemCount >= MaxFeedbackItems)
            {
                sb.AppendLine($"...({feedbackItems.Count - itemCount} more feedback item(s) not shown)");
                break;
            }

            string compact = CompactFeedbackItem(item);
            if (string.IsNullOrWhiteSpace(compact)) continue;

            if (totalChars + compact.Length > maxChars)
            {
                sb.AppendLine($"...(feedback truncated: the remaining {feedbackItems.Count - itemCount} item(s) did not fit in the {maxChars}-char budget for this loop. Nothing was lost on disk - re-run the command if you need them.)");
                break;
            }

            sb.AppendLine(compact);
            sb.AppendLine();
            totalChars += compact.Length;
            itemCount++;
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Tool results pass through unchanged. The ceiling here is only a safety net and is set
    /// ABOVE the producer's cap, so it can never silently re-truncate something a tool already
    /// promised in full. When it does have to cut, the tail is kept because that is where the
    /// next-page command and summary live.
    /// </summary>
    private static string CompactFeedbackItem(string item)
    {
        if (string.IsNullOrWhiteSpace(item)) return "";
        return LlmExecutor.CapToolResult(item.Trim(), LlmExecutor.MaxToolResultChars + SafetyNetChars);
    }
    private async Task<LlmAgentResponse?> TryRepairAgentResponseAsync(
        string requestUrl,
        string model,
        string rawResponseText,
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

            var repairData = BuildAgentRequest(
                model,
                repairMessages,
                LlmPromptBuilder.GetAgenticJsonSchema());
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
    /// Builds one agent request body. The output ceiling is optional on purpose: when the user
    /// leaves it at 0 the backend default applies, which is the right choice for servers that
    /// know better than to guess.
    /// </summary>
    private static object BuildAgentRequest(string model, object messages, object responseFormat)
    {
        int maxTokens = Math.Clamp(AppSettings.Current.LlmAgentMaxOutputTokens, 0, 131072);
        return maxTokens > 0
            ? new { model, messages, response_format = responseFormat, max_tokens = maxTokens, stream = false }
            : new { model, messages, response_format = responseFormat, stream = false };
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

        /// <summary>The turn's text, for size-based history accounting.</summary>
        public string MessageContent { get; }

        public ConvEntry(string role, object message, bool isContext = false, string? messageContent = null)
        {
            Role = role;
            Message = message;
            IsContext = isContext;
            MessageContent = messageContent ?? "";
        }
    }
}
