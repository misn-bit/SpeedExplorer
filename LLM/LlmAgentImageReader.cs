using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer;

/// <summary>
/// Lets the agent LOOK at images.
///
/// The agent loop itself stays a text-only conversation (system + objective + append-only
/// turns), which keeps the backend's prompt/KV cache reusable across loops. Image reading is
/// therefore a side request: this service sends one multimodal completion for a single image
/// and returns the answer as plain text, which the loop injects into its execution feedback.
/// The picture itself is not kept in the conversation - only its report is.
///
/// Payload sizing reuses the app's vision pixel budget (Settings -> Vision Max Pixel Budget),
/// the same budget the Image Viewer's OCR/translation already sends through, with a smaller
/// retry ladder for backends that reject the first attempt.
/// </summary>
public class LlmAgentImageReader
{
    /// <summary>
    /// Cap on one image report. Image reports share the loop's feedback budget with the
    /// executor's results, so a long answer is trimmed rather than crowding out everything else;
    /// the report says the model can re-ask with a different question for more detail.
    /// </summary>
    private const int MaxReportChars = 1500;

    /// <summary>
    /// Per-request deadline for an image read. Longer than a text loop because a vision pass
    /// plus OCR on a local model is much heavier work than one JSON turn.
    /// </summary>
    private const int ImageRequestTimeoutSeconds = 600;

    private readonly LlmModelManager _modelManager;

    public LlmAgentImageReader(LlmModelManager modelManager)
    {
        _modelManager = modelManager;
    }

    /// <summary>
    /// Reads one image and returns the report text the agent loop puts into its feedback.
    /// Never throws for expected problems (bad path, no vision support, backend error):
    /// each case returns a self-explaining [read_image ...] message so the model can decide
    /// what to do next instead of the run aborting.
    /// </summary>
    public async Task<string> ReadImageAsync(
        string imagePath,
        string? question,
        string apiUrl,
        string modelId,
        CancellationToken cancellationToken = default)
    {
        string displayName = SafeRelativeName(imagePath);

        if (string.IsNullOrWhiteSpace(imagePath))
            return "[read_image] Missing file path ('path').";

        // The agent's model is assumed to be able to see images; only refuse when the catalog
        // positively says it cannot, so a text-only setup gets an honest reason, not a hang.
        var support = LlmModelManager.GetVisionSupport(modelId, apiUrl, AppSettings.Current.LlmProvider);
        if (support == VisionSupport.No)
        {
            string message =
                $"[read_image {displayName}] The current model '{modelId}' is not vision-capable, so this image cannot be read. " +
                "Tell the user to switch the main model to a vision model (or open the image in the Image Viewer for OCR). " +
                "Do not retry with the same model.";
            LlmDebugLogger.LogExecution(message, false);
            return message;
        }

        if (!File.Exists(imagePath))
            return $"[read_image {displayName}] File not found: {imagePath}";

        var settings = AppSettings.Current;
        long budget = LlmImageProcessor.GetConfiguredVisionMaxPixels();
        string requestUrl = LlmModelManager.GetCompletionsApiUrl(settings.LlmChatApiUrl, apiUrl);

        // Retry ladder: the configured budget first, then progressively cheaper payloads for
        // backends that fail to process the image (OOM, unsupported format, oversized tensor).
        var attempts = new List<(long MaxPixels, int Quality)>
        {
            (budget, 85),
            (Math.Min(budget, 1024L * 1024L), 70),
            (768L * 768L, 60),
            (512L * 512L, 50)
        };

        string lastError = "";
        foreach (var (maxPixels, quality) in attempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            byte[] imageBytes;
            LlmImageStats stats;
            try
            {
                (imageBytes, stats) = LlmImageProcessor.PrepareImageForVision(imagePath, maxPixels, quality);
            }
            catch (Exception ex)
            {
                // Undecodable/corrupt image: no point retrying at another size.
                string message = $"[read_image {displayName}] Could not decode this image: {ex.Message}";
                LlmDebugLogger.LogError(message);
                return message;
            }

            string base64 = Convert.ToBase64String(imageBytes);
            var requestBody = new
            {
                model = modelId,
                messages = new object[]
                {
                    new { role = "system", content = (object)SystemPrompt },
                    new
                    {
                        role = "user",
                        content = (object)new List<object>
                        {
                            new { type = "text", text = BuildUserPrompt(question) },
                            new { type = "image_url", image_url = new { url = $"data:{stats.MimeType};base64,{base64}" } }
                        }
                    }
                },
                stream = false
            };

            string requestJson = JsonSerializer.Serialize(requestBody, new JsonSerializerOptions { WriteIndented = true });
            LlmDebugLogger.LogRequest(
                Path.GetDirectoryName(imagePath) ?? "",
                BuildUserPrompt(question),
                SystemPrompt,
                requestJson,
                new[] { imagePath },
                new[] { stats });

            try
            {
                using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(ImageRequestTimeoutSeconds));

                var response = await LlmModelManager.HttpClient.PostAsync(requestUrl, content, timeoutCts.Token);
                string responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                LlmDebugLogger.LogResponse(responseText);

                if (!response.IsSuccessStatusCode && LlmModelManager.IsModelUnloadedError(responseText))
                {
                    if (await _modelManager.TryRecoverVisionModelAsync(requestUrl, modelId, "Agent read_image", cancellationToken))
                    {
                        using var retryContent = new StringContent(requestJson, Encoding.UTF8, "application/json");
                        using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        retryCts.CancelAfter(TimeSpan.FromSeconds(ImageRequestTimeoutSeconds));
                        response = await LlmModelManager.HttpClient.PostAsync(requestUrl, retryContent, retryCts.Token);
                        responseText = await response.Content.ReadAsStringAsync(retryCts.Token);
                        LlmDebugLogger.LogResponse(responseText);
                    }
                }

                if (!response.IsSuccessStatusCode)
                {
                    lastError = $"{(int)response.StatusCode}: {Truncate(responseText, 400)}";
                    if (!LlmModelManager.IsFailedToProcessImageError(response.StatusCode, responseText))
                    {
                        // Not an image-payload problem: a smaller retry won't help.
                        break;
                    }

                    LlmDebugLogger.LogExecution(
                        $"Agent read_image: backend rejected the image at {maxPixels}px q{quality}; retrying smaller",
                        false);
                    continue;
                }

                string text = LlmModelManager.ExtractAssistantContent(responseText);
                if (string.IsNullOrWhiteSpace(text))
                {
                    lastError = "the model returned an empty response";
                    break;
                }

                return BuildReport(imagePath, stats, modelId, question, text);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex is TimeoutException
                    ? ex.Message
                    : $"{ex.GetType().Name}: {ex.Message}";
                LlmDebugLogger.LogError($"Agent read_image failed for {imagePath}: {lastError}");
                break;
            }
        }

        string failure =
            $"[read_image {displayName}] The vision request failed ({lastError}). " +
            "The image could not be read; do not assume anything about its contents.";
        LlmDebugLogger.LogError(failure);
        return failure;
    }

    private const string SystemPrompt =
        "You are the vision capability of a file system agent. You are shown one image from the user's file system.\n" +
        "Answer in plain text (no JSON). Be concrete and factual: describe what the image actually shows, and transcribe " +
        "text you can read in it when that text is relevant to the question.\n" +
        "If the image is a photo, screenshot, diagram or document, say which and summarise its content. " +
        "Never invent text that is not legible; if text is unreadable, say so.";

    private static string BuildUserPrompt(string? question)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(question))
        {
            sb.Append("Question about this image: ").Append(question!.Trim()).AppendLine();
            sb.AppendLine("Answer that question first, then add any other detail from the image that seems relevant.");
        }
        else
        {
            sb.AppendLine("Describe this image, and transcribe any text visible in it.");
        }

        sb.AppendLine("Keep the answer under 250 words. Plain text only.");
        return sb.ToString();
    }

    private static string BuildReport(string imagePath, LlmImageStats stats, string modelId, string? question, string answer)
    {
        var sb = new StringBuilder();
        sb.Append("[read_image ").Append(SafeRelativeName(imagePath)).AppendLine("]");
        sb.Append("(")
          .Append(stats.OrigW).Append('x').Append(stats.OrigH)
          .Append(" sent as ").Append(stats.NewW).Append('x').Append(stats.NewH)
          .Append(", ").Append(Math.Max(1, stats.Bytes / 1024)).Append(" KB")
          .Append(", model '").Append(modelId).Append('\'');
        if (!string.IsNullOrWhiteSpace(question))
            sb.Append(", question: \"").Append(question!.Trim()).Append('\'');
        sb.AppendLine("):");

        string trimmed = (answer ?? "").Trim().Replace("\r\n", "\n");
        if (trimmed.Length > MaxReportChars)
            trimmed = trimmed.Substring(0, MaxReportChars) + "...(report truncated)";

        sb.AppendLine(trimmed);
        sb.AppendLine("[note] This is a text report of the image. The image itself is not kept in the conversation - call read_image again with a different question if you need more detail.");
        return sb.ToString();
    }

    private static string SafeRelativeName(string path)
    {
        try
        {
            if (Path.IsPathRooted(path))
                return Path.GetFileName(path);
            return string.IsNullOrWhiteSpace(path) ? "?" : path;
        }
        catch
        {
            return path;
        }
    }

    private static string Truncate(string value, int max)
        => string.IsNullOrEmpty(value) || value.Length <= max ? value : value.Substring(0, max) + "...";
}