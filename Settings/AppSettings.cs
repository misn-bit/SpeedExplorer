using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpeedExplorer;

/// <summary>Model name defaults remembered for a single LLM provider (LM Studio / llama.cpp).</summary>
public sealed class LlmProviderModelDefaults
{
    /// <summary>The single model that does all work unless an OCR override is set.</summary>
    public string ModelName { get; set; } = "";

    /// <summary>
    /// Optional dedicated vision model used only for reading images (OCR, image description).
    /// Empty means "use <see cref="ModelName"/> for everything".
    /// </summary>
    [JsonPropertyName("ImageViewerOcrModelName")] // key kept for compatibility with saved settings
    public string OcrModelName { get; set; } = "";
}

public class AppSettings
{
    private static string SettingsPath = AppStorage.GetPath("settings.json");
    private static AppSettings? _instance;

    public static AppSettings Current => _instance ??= Load();

    // Default Settings
    public int FontSize { get; set; } = 10;
    public string TextFontFamily { get; set; } = FontFamilyCatalog.DefaultFamilyName;
    public int ListViewRowHeight { get; set; } = 20;
    public int SidebarFontSize { get; set; } = 10;
    public string SidebarFontFamily { get; set; } = FontFamilyCatalog.DefaultFamilyName;
    public int SidebarRowHeight { get; set; } = 24;
    public int IconSize { get; set; } = 16;
    public bool ShowIcons { get; set; } = true;
    public bool UseEmojiIcons { get; set; } = false; // Use emoji text instead of image icons
    public bool UseSystemIcons { get; set; } = true; // Colored system icons (vs grayscale)
    public bool ResolveUniqueIcons { get; set; } = false; // Specific icons for exe/lnk
    public bool ShowThumbnails { get; set; } = true;    // Image previews
    public bool UseBuiltInImageViewer { get; set; } = true;
    public System.Collections.Generic.Dictionary<string, int> FileColumnWidths { get; set; } = new()
    {
        ["col_name"] = 350,
        ["col_location"] = 200,
        ["col_size"] = 80,
        ["col_date_modified"] = 140,
        ["col_date_created"] = 140,
        ["col_type"] = 80,
        ["col_tags"] = 150
    };
    public System.Collections.Generic.Dictionary<string, int> DriveColumnWidths { get; set; } = new()
    {
        ["col_number"] = 48,
        ["col_name"] = 250,
        ["col_type"] = 100,
        ["col_format"] = 80,
        ["col_size"] = 100,
        ["col_capacity"] = 200,
        ["col_free_space"] = 120
    };
    public bool TileViewFolders { get; set; } = false;
    public bool TileViewThisPc { get; set; } = false;
    public bool ShowSidebarCommon { get; set; } = true; // Master toggle for system folders
    public bool ShowSidebarIcons { get; set; } = true;
    public bool UseEmojiSidebarIcons { get; set; } = false;
    public bool UseColoredSidebarIcons { get; set; } = true;
    public bool ShowSidebarDesktop { get; set; } = true;
    public bool ShowSidebarDocuments { get; set; } = true;
    public bool ShowSidebarDownloads { get; set; } = true;
    public bool ShowSidebarPictures { get; set; } = true;
    public bool ShowSidebarRecent { get; set; } = true;
    public bool ShowFullPathsInSidebar { get; set; } = false;
    public bool ShowSidebarVerticalScrollbar { get; set; } = true;
    public bool ShowSidebar { get; set; } = true;
    public bool RunAtStartup { get; set; } = false;
    public bool RunInBackground { get; set; } = true;
    public bool ShowTrayIcon { get; set; } = true;
    public bool EnableShellContextMenu { get; set; } = false;
    public bool UseWindowsContextMenu { get; set; } = false;
    public string UiLanguage { get; set; } = "en";
    public string MainThemePreset { get; set; } = "Dark";
    /// <summary>Settings window design: "Flat" (default, square cards) or "Rounded" (Windows 11 style cards).</summary>
    public string SettingsDesign { get; set; } = "Flat";
    public System.Collections.Generic.List<ManualContextAction> ManualContextActions { get; set; } = new();
    public bool MiddleClickOpensNewTab { get; set; } = true;
    public string DefaultNewTabPath { get; set; } = "::ThisPC";
    public bool DebugNavigationLogging { get; set; } = false;
    public bool DebugNavigationGcStats { get; set; } = false;
    public bool DebugNavigationUiQueue { get; set; } = false;
    public bool DebugNavigationPostBind { get; set; } = false;
    public bool DebugCrashLogging { get; set; } = true;
    public bool DebugShellLogging { get; set; } = false;
    public bool DefaultFileManagerEnabled { get; set; } = false;
    public string DefaultFileManagerScope { get; set; } = "None";
    public string DefaultFileManagerBackupJson { get; set; } = "";
    public bool ImageViewerFileAssocEnabled { get; set; } = false;
    public string ImageViewerFileAssocScope { get; set; } = "None";
    public string ImageViewerFileAssocBackupJson { get; set; } = "";
    public bool PermanentDeleteByDefault { get; set; } = false;

    // Window Sizes
    public int MainWindowWidth { get; set; } = 1200;
    public int MainWindowHeight { get; set; } = 800;
    public bool MainWindowMaximized { get; set; } = false;
    public bool MainWindowFullscreen { get; set; } = false;
    public int SettingsWidth { get; set; } = 600;
    public int SettingsHeight { get; set; } = 850;
    public int SidebarSplitDistance { get; set; } = 180;
    public double SidebarSplitRatio { get; set; } = 0.0;
    public bool SidebarSplitAtMinimum { get; set; } = false;
    public System.Collections.Generic.Dictionary<string, SidebarSplitProfile> SidebarSplitProfiles { get; set; } = new();

    // Updates (notify-only; opt-in)
    public bool UpdateNotificationsEnabled { get; set; } = false;
    public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;
    public string DismissedUpdateTag { get; set; } = "";
    public string LatestReleaseTag { get; set; } = "";
    public string LatestReleaseUrl { get; set; } = "";
    public int EditTagsWidth { get; set; } = 400;
    public int EditTagsHeight { get; set; } = 310;
    public bool EditTagsMaximized { get; set; } = false;
    public int ImageViewerWidth { get; set; } = 1200;
    public int ImageViewerHeight { get; set; } = 900;
    public bool ImageViewerMaximized { get; set; } = false;
    public bool ImageViewerAiPanelVisible { get; set; } = false;
    public bool ImageViewerShowSavedOcr { get; set; } = true;
    public bool ImageViewerShowSavedTranslation { get; set; } = false;
    public bool ImageViewerOverlayBoxesVisible { get; set; } = true;
    public bool ImageViewerManualMaxEffortTranslation { get; set; } = false;
    public bool ImageViewerOcrReasoningEnabled { get; set; } = false;
    public bool ImageViewerTranslationReasoningEnabled { get; set; } = true;
    public string ImageViewerTargetLanguage { get; set; } = "English";
    public string ImageViewerSourceLanguageHint { get; set; } = "";
    public string ImageViewerOcrHint { get; set; } = "";
    public string ImageViewerTranslationContextHint { get; set; } = "";
    public int? ImageViewerOverlayDefaultTextColorArgb { get; set; }
    public int? ImageViewerOverlayDefaultTextOutlineColorArgb { get; set; }
    public int? ImageViewerOverlayDefaultTextAlignment { get; set; }
    public int? ImageViewerOverlayDefaultTextVerticalAlignment { get; set; }
    public bool? ImageViewerOverlayDefaultTextOutlineVisible { get; set; }
    public int? ImageViewerOverlayDefaultBoxFillColorArgb { get; set; }
    public bool? ImageViewerOverlayDefaultBoxFillVisible { get; set; }
    public int? ImageViewerOverlayDefaultBoxBorderColorArgb { get; set; }
    public bool? ImageViewerOverlayDefaultBoxBorderVisible { get; set; }

    public System.Collections.Generic.List<string> PinnedPaths { get; set; } = new();
    public System.Collections.Generic.List<string> SidebarBlockOrder { get; set; } = new()
    {
        "portable",
        "common",
        "pinned",
        "recent"
    };

    // LLM Settings
    public string LlmProvider { get; set; } = LlmProviders.LmStudio;
    public bool LlmEnabled { get; set; } = false;
    public bool LlmBatchProcessingEnabled { get; set; } = false;
    public System.Collections.Generic.Dictionary<string, bool> LlmBatchProcessingPresetVisibility { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

    public bool IsLlmBatchProcessingPresetVisible(string presetName)
    {
        if (string.IsNullOrWhiteSpace(presetName)) return false;
        return LlmBatchProcessingPresetVisibility == null ||
            !LlmBatchProcessingPresetVisibility.TryGetValue(presetName, out bool visible) || visible;
    }

    public string LlmApiUrl { get; set; } = "http://localhost:1234/v1/chat/completions";
    public string LlmApiBaseUrl { get; set; } = "http://localhost:1234/api/v1/models"; // For /models

    // Per-provider remembered model defaults, keyed by provider name (e.g. "LM Studio", "llama.cpp").
    // The flat LlmModelName / OcrModelName properties are the current provider's values;
    // they read and write this map.
    public System.Collections.Generic.Dictionary<string, LlmProviderModelDefaults> LlmProviderModelDefaults { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>The main model: agent, chat, batch, translation and image reading unless an OCR model is set.</summary>
    public string LlmModelName
    {
        get => GetLlmDefaultsForProvider(LlmProvider).ModelName;
        set => GetLlmDefaultsForProvider(LlmProvider).ModelName = value ?? "";
    }

    /// <summary>Optional dedicated vision model for reading images; empty means "use the main model".</summary>
    [JsonPropertyName("ImageViewerOcrModelName")] // key kept for compatibility with saved settings
    public string OcrModelName
    {
        get => GetLlmDefaultsForProvider(LlmProvider).OcrModelName;
        set => GetLlmDefaultsForProvider(LlmProvider).OcrModelName = value ?? "";
    }

    public LlmProviderModelDefaults GetLlmDefaultsForProvider(string? provider)
    {
        string key = string.IsNullOrWhiteSpace(provider) ? (LlmProvider ?? LlmProviders.LmStudio).Trim() : provider.Trim();
        if (!LlmProviderModelDefaults.TryGetValue(key, out var d))
        {
            d = new LlmProviderModelDefaults
            {
                // Historical default for the assistant model when a provider has never been configured.
                ModelName = "qwen/qwen3-4b-thinking-2507",
            };
            LlmProviderModelDefaults[key] = d;
        }
        return d;
    }

    public void SetLlmDefaultsForProvider(string? provider, string? modelName, string? ocrModelName)
    {
        var d = GetLlmDefaultsForProvider(provider);
        d.ModelName = modelName ?? "";
        d.OcrModelName = ocrModelName ?? "";
    }
    public int LlmMaxTokens { get; set; } = 4096;
    public double LlmTemperature { get; set; } = 0.3;
    public int LlmVisionMaxPixels { get; set; } = 1536 * 1536;
    
    // Agent Settings
    public string LlmChatApiUrl { get; set; } = "http://localhost:1234/api/v1/chat";
    public double LlmChatPanelHeightRatio { get; set; } = 0.5; // Stored ratio for history panel height
    public int LlmAgentMaxLoops { get; set; } = 30; // Safety cap on agent loop iterations (not a plan budget)

    /// <summary>
    /// Usable context window of the agent's model, in TOKENS (not characters). The agent loop
    /// keeps its whole prompt - system + directory snapshot + verbatim history + this loop's tool
    /// results - inside a fraction of it, trimming oldest turns first. Set this to what the model
    /// actually runs at on the server; too low and the agent forgets its own earlier work, too
    /// high and the backend starts dropping tokens (or failing) at the end of the prompt.
    /// </summary>
    public int LlmAgentContextTokens { get; set; } = 32768;

    /// <summary>
    /// Ceiling on how many tokens the agent may generate per loop turn. Left unset (0) the backend
    /// default applies, which on some servers truncates the JSON mid-answer.
    /// </summary>
    public int LlmAgentMaxOutputTokens { get; set; } = 2048;
    public bool LlmThinkingEnabled { get; set; } = false; // Batch processing schema hint
    public bool DebugLlmLogging { get; set; } = true;
    
    public System.Collections.Generic.Dictionary<string, string> Hotkeys { get; set; } = new()
    {
        { "NavBack", "Alt, Left" },
        { "NavForward", "Alt, Right" },
        { "FocusAddress", "Control, L" },
        { "FocusSearch", "Control, F" },
        { "FocusTagSearch", "Control, Shift, F" },
        { "FocusSidebar", "Control, D" },
        { "Refresh", "F5" },
        { "ShowProperties", "Alt, Return" },
        { "OpenSettings", "Control, Oemcomma" }, 
        { "TogglePin", "Control, P" },
        { "ToggleFullscreen", "F11" },
        { "CloseApp", "Alt, F4" },
        { "Copy", "Control, C" },
        { "Cut", "Control, X" },
        { "Paste", "Control, V" },
        { "Delete", "Delete" },
        { "Rename", "F2" },
        { "QuickLook", "Space" },
        { "Undo", "Control, Z" },
        { "Redo", "Control, Y" },
        { "SelectAll", "Control, A" },
        { "FocusFilePanel", "Control, Shift, D1" },
        { "FocusAI", "Control, Shift, D2" },
        { "ToggleSidebar", "Control, B" },
        { "DeletePermanent", "Shift, Delete" },
        { "EditTags", "Control, Alt, T" },
        { "NewTab", "Control, T" },
        { "NextTab", "Control, PageDown" },
        { "PrevTab", "Control, PageUp" },
        { "CloseTab", "Control, W" },
        { "SwitchTab1", "Control, D1" },
        { "SwitchTab2", "Control, D2" },
        { "SwitchTab3", "Control, D3" },
        { "SwitchTab4", "Control, D4" },
        { "SwitchTab5", "Control, D5" },
        { "SwitchTab6", "Control, D6" },
        { "SwitchTab7", "Control, D7" },
        { "SwitchTab8", "Control, D8" },
        { "SwitchTab9", "Control, D9" },
        { "ClearSelection", "Escape" },
        { "OpenSelected", "Enter" },
        { "NavigateUp", "Back" },
        { "ZoomIconsIn", "Control, Oemplus" },
        { "ZoomIconsInNumpad", "Control, Add" },
        { "ZoomIconsOut", "Control, OemMinus" },
        { "ZoomIconsOutNumpad", "Control, Subtract" },
        { "ToggleOcrBoxes", "OemOpenBrackets" },
        { "ToggleSavedTranslation", "OemCloseBrackets" },
        { "FitSmallDimension", "D2" },
        { "ImageViewerToggleAI", "Control, I" },
        { "ImageViewerStartTranslation", "Control, T" },
        { "ImageViewerStartOcr", "Control, O" },
        { "ImageViewerTag", "Control, G" },
        { "ImageViewerPrevious", "Left" },
        { "ImageViewerPreviousAlt", "A" },
        { "ImageViewerNext", "Right" },
        { "ImageViewerNextAlt", "D" },
        { "ImageViewerNextSpace", "Space" },
        { "ImageViewerClose", "Escape" },
        { "ImageViewerToggleFullscreen", "F11" },
        { "ImageViewerToggleFullscreenAlt", "F" },
        { "ImageViewerZoomIn", "Add" },
        { "ImageViewerZoomInAlt", "Oemplus" },
        { "ImageViewerZoomOut", "Subtract" },
        { "ImageViewerZoomOutAlt", "OemMinus" },
        { "ImageViewerRotate", "Control, R" },
        { "ImageViewerFitWindow", "Control, D0" },
        { "ImageViewerFitWindowNumpad", "Control, NumPad0" },
        { "ImageViewerFitWindowPlain", "D0" },
        { "ImageViewerFitWindowPlainNumpad", "NumPad0" },
        { "ImageViewerActualSize", "Control, D1" },
        { "ImageViewerActualSizeNumpad", "Control, NumPad1" },
        { "ImageViewerActualSizePlain", "D1" },
        { "ImageViewerActualSizePlainNumpad", "NumPad1" },
        { "ImageViewerFitSmallDimensionControl", "Control, D2" },
        { "ImageViewerFitSmallDimensionControlNumpad", "Control, NumPad2" },
        { "ImageViewerFitSmallDimensionNumpad", "NumPad2" }
    };
    
    // Future extensible
    [JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, object>? ExtensionData { get; set; }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            SettingsPath = AppStorage.WriteText("settings.json", json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
        }
    }

    private static AppSettings Load()
    {
        try
        {
            SettingsPath = AppStorage.GetPath("settings.json");
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                
                // Normalize per-provider model-defaults map keys (deserialization may yield
                // differently-cased keys than the in-memory provider names).
                var normalizedLlmDefaults = new System.Collections.Generic.Dictionary<string, LlmProviderModelDefaults>(System.StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in settings.LlmProviderModelDefaults)
                {
                    if (kvp.Value == null) continue;
                    var key = kvp.Key?.Trim() ?? "";
                    if (string.IsNullOrEmpty(key)) continue;
                    normalizedLlmDefaults[key] = kvp.Value;
                }
                settings.LlmProviderModelDefaults = normalizedLlmDefaults;

                settings.LlmBatchProcessingPresetVisibility = new System.Collections.Generic.Dictionary<string, bool>(
                    settings.LlmBatchProcessingPresetVisibility ?? new System.Collections.Generic.Dictionary<string, bool>(),
                    System.StringComparer.OrdinalIgnoreCase);

                // Migrate: Ensure all default hotkeys exist
                var defaults = new AppSettings().Hotkeys;
                foreach (var kvp in defaults)
                {
                    if (!settings.Hotkeys.ContainsKey(kvp.Key))
                        settings.Hotkeys[kvp.Key] = kvp.Value;
                }

                // Migrate: removed hotkeys
                settings.Hotkeys.Remove("ToggleDragBox");

                // Migrate: update old defaults if user hasn't customized
                if (settings.Hotkeys.TryGetValue("FocusFilePanel", out var focusFile) && focusFile == "Control, D1")
                    settings.Hotkeys["FocusFilePanel"] = "Control, Shift, D1";
                if (settings.Hotkeys.TryGetValue("FocusAI", out var focusAi) && focusAi == "Control, D2")
                    settings.Hotkeys["FocusAI"] = "Control, Shift, D2";
                if (settings.Hotkeys.TryGetValue("EditTags", out var editTags) && editTags == "Control, T")
                    settings.Hotkeys["EditTags"] = "Control, Alt, T";
                if (settings.Hotkeys.TryGetValue("FitSmallDimension", out var fitSmall) && fitSmall == "Control, D2")
                    settings.Hotkeys["FitSmallDimension"] = "D2";

                // Migrate: sidebar block order
                var defaultSidebarOrder = new AppSettings().SidebarBlockOrder;
                if (settings.SidebarBlockOrder == null || settings.SidebarBlockOrder.Count == 0)
                {
                    settings.SidebarBlockOrder = new System.Collections.Generic.List<string>(defaultSidebarOrder);
                }
                else
                {
                    var normalized = new System.Collections.Generic.List<string>();
                    var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var id in settings.SidebarBlockOrder)
                    {
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        if (!defaultSidebarOrder.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                        if (!seen.Add(id)) continue;
                        normalized.Add(id.ToLowerInvariant());
                    }
                    foreach (var id in defaultSidebarOrder)
                    {
                        if (seen.Add(id))
                            normalized.Add(id);
                    }
                    settings.SidebarBlockOrder = normalized;
                }

                // Migrate: ensure column width keys exist.
                var defaultFileCols = new AppSettings().FileColumnWidths;
                settings.FileColumnWidths ??= new System.Collections.Generic.Dictionary<string, int>();
                foreach (var kvp in defaultFileCols)
                {
                    if (!settings.FileColumnWidths.ContainsKey(kvp.Key) || settings.FileColumnWidths[kvp.Key] < 50)
                        settings.FileColumnWidths[kvp.Key] = kvp.Value;
                }

                var defaultDriveCols = new AppSettings().DriveColumnWidths;
                settings.DriveColumnWidths ??= new System.Collections.Generic.Dictionary<string, int>();
                foreach (var kvp in defaultDriveCols)
                {
                    if (!settings.DriveColumnWidths.ContainsKey(kvp.Key) || settings.DriveColumnWidths[kvp.Key] < 50)
                        settings.DriveColumnWidths[kvp.Key] = kvp.Value;
                }

                if (!json.Contains("LlmBatchProcessingEnabled", StringComparison.Ordinal))
                    settings.LlmBatchProcessingEnabled = settings.LlmEnabled;

                if (settings.LlmVisionMaxPixels <= 0)
                    settings.LlmVisionMaxPixels = new AppSettings().LlmVisionMaxPixels;

                settings.MainThemePreset = NormalizeThemePreset(settings.MainThemePreset);
                
                return settings;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load settings: {ex.Message}");
        }
        return new AppSettings();
    }

    public static void ReloadCurrent()
    {
        _instance = Load();
    }

    private static string NormalizeThemePreset(string? preset)
    {
        if (string.Equals(preset, "Light", StringComparison.OrdinalIgnoreCase))
            return "Light";
        return "Dark";
    }
}

public sealed class SidebarSplitProfile
{
    public int Distance { get; set; } = 180;
    public double Ratio { get; set; }
    public bool AtMinimum { get; set; }
}
