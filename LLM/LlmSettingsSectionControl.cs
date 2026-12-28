using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using SpeedExplorer.Design;

namespace SpeedExplorer.LLM;

/// <summary>
/// LLM settings page: endpoint URLs, model pickers (with a fetch-from-server button),
/// and numeric limits. Loads/saves directly against AppSettings.
/// </summary>
internal sealed class LlmSettingsSectionControl : SettingsPage
{
    private static readonly string UseGeneralModelChoice = Localization.T("use_model_name");

    // Accepted vision pixel-budget range in megapixels. The ceiling is high enough that
    // ~50 MP photos can be sent without any resizing; the processor clamps the low end
    // to 256x256 px on its own.
    private const float MinVisionMaxMp = 0.25f;
    private const float MaxVisionMaxMp = 100f;

    private readonly ToggleSwitch _llmEnabledChk, _llmBatchProcessingChk, _llmDebugLogChk;
    private readonly Dropdown _llmProviderDropdown;
    private readonly TextField _llmApiUrlBox, _llmChatApiUrlBox;
    private readonly Dropdown _llmModelComboBox, _llmOcrModelComboBox;
    private readonly TextField _llmVisionMaxMpBox;
    private readonly SliderField _llmAgentMaxLoopsSlider;
    private readonly TextField _llmAgentContextTokensBox;
    private readonly TextField _llmAgentMaxOutputTokensBox;
    private readonly FlatButton _fetchModelsBtn;
    private readonly Dictionary<string, ToggleSwitch> _aiPresetToggles = new(StringComparer.OrdinalIgnoreCase);
    private float _llmVisionMaxMp = 2f;
    private bool _loadingSettings;

    public LlmSettingsSectionControl() : base(Localization.T("llm_tab"))
    {
        Font = new Font("Segoe UI", 10);

        var group = new SettingsGroup();
        _llmProviderDropdown = group.AddDropdown(
            Localization.T("llm_provider"), Localization.T("llm_provider_description"), LlmProviders.LmStudio,
            "Select a provider…", "No providers available.", ProviderChanged);
        _llmProviderDropdown.SetItems(new[] { LlmProviders.LmStudio, LlmProviders.LlamaCpp });
        _llmEnabledChk = group.AddToggle(Localization.T("llm_enable"), string.Empty, false, _ => { });
        _llmBatchProcessingChk = group.AddToggle(Localization.T("llm_batch_enable"), string.Empty, false, _ => { });
        _llmDebugLogChk = group.AddToggle(Localization.T("debug_llm_log"), string.Empty, false, _ => { });

        _llmApiUrlBox = group.AddText(Localization.T("api_url"), string.Empty, string.Empty, "http://localhost:8080/v1/chat/completions");
        _llmChatApiUrlBox = group.AddText(Localization.T("chat_api_url"), string.Empty, string.Empty, "http://host:port/v1");

        _llmModelComboBox = group.AddDropdown(
            Localization.T("model_name"),
            Localization.T("model_name_description"),
            null, "Select or type a model…", "No models fetched yet.", _ => { });

        _llmOcrModelComboBox = group.AddDropdown(
            Localization.T("ocr_model_name"),
            Localization.T("ocr_model_name_description"),
            UseGeneralModelChoice,
            "Select a vision model or use Model Name…",
            "No vision models fetched yet.",
            _ => { });

        _fetchModelsBtn = group.AddButton(
            string.Empty, string.Empty, Localization.T("fetch_models"), ButtonKind.Primary, FetchModels_Click);

        _llmVisionMaxMpBox = group.AddText(
            Localization.T("vision_max_pixel_budget_mp"),
            Localization.T("vision_max_pixel_budget_mp_description"),
            string.Empty, "MP, e.g. 2");
        _llmVisionMaxMpBox.ValueChanged += (_, _) =>
        {
            if (float.TryParse(_llmVisionMaxMpBox.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mp)
                && mp is >= MinVisionMaxMp and <= MaxVisionMaxMp)
                _llmVisionMaxMp = mp;
        };

        _llmAgentMaxLoopsSlider = group.AddSlider(
            Localization.T("agent_max_loops"), string.Empty, 1, 100, 1, 30, " steps", _ => { });

        _llmAgentContextTokensBox = group.AddText(
            Localization.T("agent_context_tokens"),
            Localization.T("agent_context_tokens_description"),
            string.Empty, "tokens, e.g. 32768");

        _llmAgentMaxOutputTokensBox = group.AddText(
            Localization.T("agent_max_output_tokens"),
            Localization.T("agent_max_output_tokens_description"),
            string.Empty, "tokens, 0 = server default");

        Controls.Add(group);

        var aiPresetGroup = new SettingsGroup();
        foreach (string presetName in PromptManager.Instance.BatchPrompts.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            var toggle = aiPresetGroup.AddToggle(
                presetName,
                Localization.T("llm_ai_preset_visibility_desc"),
                true,
                _ => { });
            _aiPresetToggles[presetName] = toggle;
        }
        AddSection(Localization.T("llm_ai_context_menu_presets"), aiPresetGroup);
    }

    public void LoadFromSettings(AppSettings settings)
    {
        _loadingSettings = true;
        try
        {
            _llmProviderDropdown.Value = LlmProviders.IsLlamaCpp(settings.LlmProvider)
                ? LlmProviders.LlamaCpp
                : LlmProviders.LmStudio;
            _llmEnabledChk.Checked = settings.LlmEnabled;
            _llmBatchProcessingChk.Checked = settings.LlmBatchProcessingEnabled;
            _llmApiUrlBox.Value = settings.LlmApiUrl;
            _llmChatApiUrlBox.Value = settings.LlmChatApiUrl;
            _llmModelComboBox.Value = settings.LlmModelName;
            _llmOcrModelComboBox.Value = string.IsNullOrWhiteSpace(settings.OcrModelName)
                ? UseGeneralModelChoice
                : settings.OcrModelName;
            _llmVisionMaxMp = (float)Math.Clamp((double)Math.Max(settings.LlmVisionMaxPixels, 256 * 256) / 1_000_000.0, MinVisionMaxMp, MaxVisionMaxMp);
            _llmVisionMaxMpBox.Value = _llmVisionMaxMp.ToString(CultureInfo.InvariantCulture);
            _llmAgentMaxLoopsSlider.Value = Math.Clamp(settings.LlmAgentMaxLoops, 1, 100);
            _llmAgentContextTokensBox.Value = settings.LlmAgentContextTokens.ToString(CultureInfo.InvariantCulture);
            _llmAgentMaxOutputTokensBox.Value = settings.LlmAgentMaxOutputTokens.ToString(CultureInfo.InvariantCulture);
            _llmDebugLogChk.Checked = settings.DebugLlmLogging;
            foreach (var kvp in _aiPresetToggles)
                kvp.Value.Checked = settings.IsLlmBatchProcessingPresetVisible(kvp.Key);
        }
        finally
        {
            _loadingSettings = false;
        }

        // Populate the model dropdowns from the persisted catalog so the previously
        // fetched list is shown without forcing a network fetch.
        PopulateModelDropdowns(LlmModelManager.GetCachedCatalog(_llmApiUrlBox.Value.Trim(), _llmProviderDropdown.Value));
    }

    public void ApplyToSettings(AppSettings settings)
    {
        settings.LlmProvider = LlmProviders.IsLlamaCpp(_llmProviderDropdown.Value)
            ? LlmProviders.LlamaCpp
            : LlmProviders.LmStudio;
        settings.LlmEnabled = _llmEnabledChk.Checked;
        settings.LlmBatchProcessingEnabled = _llmBatchProcessingChk.Checked;
        settings.LlmApiUrl = _llmApiUrlBox.Value.Trim();
        settings.LlmChatApiUrl = _llmChatApiUrlBox.Value.Trim();
        settings.LlmModelName = _llmModelComboBox.Value?.Trim() ?? string.Empty;
        string? ocrModel = _llmOcrModelComboBox.Value?.Trim();
        settings.OcrModelName = string.Equals(ocrModel, UseGeneralModelChoice, StringComparison.Ordinal)
            ? string.Empty
            : ocrModel ?? string.Empty;
        // max tokens / temperature are intentionally not exposed here — they're controlled by the selected server.
        // Save what the box actually shows: if the typed text parses, use it (clamped to the
        // accepted range) instead of the last valid keystroke value, so an edit is never
        // silently discarded in favor of a stale budget.
        float visionMaxMp = _llmVisionMaxMp;
        if (float.TryParse(_llmVisionMaxMpBox.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float typedMp)
            && typedMp is > 0)
            visionMaxMp = Math.Clamp(typedMp, MinVisionMaxMp, MaxVisionMaxMp);
        settings.LlmVisionMaxPixels = Math.Max(256 * 256, (int)Math.Round(visionMaxMp * 1_000_000.0));
        settings.LlmAgentMaxLoops = _llmAgentMaxLoopsSlider.Value;
        // Both token fields fall back to their defaults when left blank or filled with garbage,
        // so a typo can never hand the agent a zero/negative context window.
        settings.LlmAgentContextTokens = ReadIntOrDefault(_llmAgentContextTokensBox.Value, 32768, 4096, 4_000_000);
        settings.LlmAgentMaxOutputTokens = ReadIntOrDefault(_llmAgentMaxOutputTokensBox.Value, 2048, 0, 131072);
        settings.DebugLlmLogging = _llmDebugLogChk.Checked;

        var presetVisibility = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (string presetName in PromptManager.Instance.BatchPrompts.Keys)
        {
            presetVisibility[presetName] = _aiPresetToggles.TryGetValue(presetName, out var toggle)
                ? toggle.Checked
                : true;
        }
        settings.LlmBatchProcessingPresetVisibility = presetVisibility;
    }

    private static int ReadIntOrDefault(string? raw, int fallback, int min, int max)
    {
        if (!int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return fallback;
        return Math.Clamp(parsed, min, max);
    }

    private static string? OcrDropdownValueToSetting(string? value)
    {
        string? trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;
        return string.Equals(trimmed, UseGeneralModelChoice, StringComparison.Ordinal) ? string.Empty : trimmed;
    }

    private void ProviderChanged(string? provider)
    {
        if (_loadingSettings)
            return;

        var settings = AppSettings.Current;
        string newProvider = LlmProviders.IsLlamaCpp(provider) ? LlmProviders.LlamaCpp : LlmProviders.LmStudio;
        string oldProvider = settings.LlmProvider;

        // Remember the old provider's current (possibly uncommitted) selection before switching.
        if (!string.Equals(oldProvider?.Trim(), newProvider, StringComparison.OrdinalIgnoreCase))
        {
            settings.SetLlmDefaultsForProvider(oldProvider,
                _llmModelComboBox.Value?.Trim() ?? string.Empty,
                OcrDropdownValueToSetting(_llmOcrModelComboBox.Value));
        }

        string currentUrl = _llmApiUrlBox.Value.Trim();
        if (LlmProviders.IsLlamaCpp(newProvider) &&
            string.Equals(currentUrl, "http://localhost:1234/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            _llmApiUrlBox.Value = "http://localhost:8080/v1/chat/completions";
        }
        else if (!LlmProviders.IsLlamaCpp(newProvider) &&
                 string.Equals(currentUrl, "http://localhost:8080/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            _llmApiUrlBox.Value = "http://localhost:1234/v1/chat/completions";
        }

        // Load the new provider's remembered defaults (or defaults for a fresh provider).
        settings.LlmProvider = newProvider;
        var defaults = settings.GetLlmDefaultsForProvider(newProvider);
        _llmModelComboBox.Value = defaults.ModelName;
        _llmOcrModelComboBox.Value = string.IsNullOrWhiteSpace(defaults.OcrModelName)
            ? UseGeneralModelChoice
            : defaults.OcrModelName;

        PopulateModelDropdowns(LlmModelManager.GetCachedCatalog(_llmApiUrlBox.Value.Trim(), newProvider));
    }

    private async void FetchModels_Click()
    {
        _fetchModelsBtn.Enabled = false;
        string oldText = _fetchModelsBtn.Text;
        _fetchModelsBtn.Text = "Fetching...";
        try
        {
            var service = new LlmService { ApiUrl = _llmApiUrlBox.Value.Trim() };
            var catalog = await service.GetModelCatalogAsync(
                _llmApiUrlBox.Value.Trim(), _llmProviderDropdown.Value, forceRefresh: true);
            PopulateModelDropdowns(catalog);
        }
        catch
        {
            // keep whatever was there; the URL row is where the user fixes the endpoint
        }
        finally
        {
            _fetchModelsBtn.Enabled = true;
            _fetchModelsBtn.Text = oldText;
        }
    }

    /// <summary>
    /// Fills the two model dropdowns from a catalog (fetched or persisted). Currently
    /// selected values are always preserved — even if the catalog no longer contains them,
    /// or if the catalog is empty — so a saved default never snaps to another model just
    /// because the list changed or the server is offline.
    /// </summary>
    private void PopulateModelDropdowns(LlmModelCatalog catalog)
    {
        var models = catalog.AvailableModels.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var visionModels = catalog.AvailableModels
            .Where(m => m.IsVision)
            .Select(m => m.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string currentAssistant = _llmModelComboBox.Value?.Trim() ?? string.Empty;
        string currentOcr = _llmOcrModelComboBox.Value?.Trim() ?? string.Empty;
        if (string.Equals(currentOcr, UseGeneralModelChoice, StringComparison.Ordinal))
            currentOcr = string.Empty;

        if (models.Count == 0)
            return;

        // ── Assistant model
        // Always keep any saved value visible in the list, even if it is not (or no
        // longer is) part of the fetched catalog.
        var assistantItems = new System.Collections.Generic.List<string>(models);
        if (!string.IsNullOrWhiteSpace(currentAssistant) &&
            !models.Contains(currentAssistant, StringComparer.OrdinalIgnoreCase))
            assistantItems.Add(currentAssistant);
        _llmModelComboBox.SetItems(assistantItems);
        _llmModelComboBox.Value = currentAssistant;

        // ── OCR model (vision only; the "use main model" entry always stays first)
        var ocrItems = new System.Collections.Generic.List<string> { UseGeneralModelChoice };
        ocrItems.AddRange(visionModels);
        if (!string.IsNullOrWhiteSpace(currentOcr) &&
            !visionModels.Contains(currentOcr, StringComparer.OrdinalIgnoreCase))
            ocrItems.Add(currentOcr);
        _llmOcrModelComboBox.SetItems(ocrItems);
        _llmOcrModelComboBox.Value = string.IsNullOrWhiteSpace(currentOcr)
            ? UseGeneralModelChoice
            : currentOcr;
    }
}
