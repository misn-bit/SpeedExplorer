using System;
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

    private readonly ToggleSwitch _llmEnabledChk, _llmBatchProcessingChk, _llmChatEnabledChk, _llmDebugLogChk;
    private readonly Dropdown _llmProviderDropdown;
    private readonly TextField _llmApiUrlBox, _llmChatApiUrlBox;
    private readonly Dropdown _llmModelComboBox, _llmBatchVisionModelComboBox, _llmImageViewerOcrModelComboBox;
    private readonly TextField _llmVisionMaxMpBox;
    private readonly SliderField _llmAgentMaxLoopsSlider;
    private readonly FlatButton _fetchModelsBtn;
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
        _llmChatEnabledChk = group.AddToggle(Localization.T("chat_enable"), string.Empty, false, _ => { });
        _llmDebugLogChk = group.AddToggle(Localization.T("debug_llm_log"), string.Empty, false, _ => { });

        _llmApiUrlBox = group.AddText(Localization.T("api_url"), string.Empty, string.Empty, "http://localhost:8080/v1/chat/completions");
        _llmChatApiUrlBox = group.AddText(Localization.T("chat_api_url"), string.Empty, string.Empty, "http://host:port/v1");

        _llmModelComboBox = group.AddDropdown(
            Localization.T("model_name"), string.Empty, null, "Select or type a model…", "No models fetched yet.", _ => { });

        _llmBatchVisionModelComboBox = group.AddDropdown(
            Localization.T("batch_vision_model_name"), string.Empty, null, "Select or type a model…", "No models fetched yet.", _ => { });

        _llmImageViewerOcrModelComboBox = group.AddDropdown(
            Localization.T("image_viewer_ocr_model_name"),
            Localization.T("image_viewer_ocr_model_name_description"),
            UseGeneralModelChoice,
            "Select a vision model or use Model Name…",
            "No vision models fetched yet.",
            _ => { });

        _fetchModelsBtn = group.AddButton(
            string.Empty, string.Empty, Localization.T("fetch_models"), ButtonKind.Primary, FetchModels_Click);

        _llmVisionMaxMpBox = group.AddText(Localization.T("vision_max_pixel_budget_mp"), string.Empty, string.Empty, "MP, e.g. 2");
        _llmVisionMaxMpBox.ValueChanged += (_, _) =>
        {
            if (float.TryParse(_llmVisionMaxMpBox.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mp)
                && mp is >= 0.25f and <= 32f)
                _llmVisionMaxMp = mp;
        };

        _llmAgentMaxLoopsSlider = group.AddSlider(
            Localization.T("agent_max_loops"), string.Empty, 1, 100, 1, 10, " loops", _ => { });

        Controls.Add(group);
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
            _llmChatEnabledChk.Checked = settings.ChatModeEnabled;
            _llmChatApiUrlBox.Value = settings.LlmChatApiUrl;
            _llmModelComboBox.Value = settings.LlmModelName;
            _llmBatchVisionModelComboBox.Value = settings.LlmBatchVisionModelName;
            _llmImageViewerOcrModelComboBox.Value = string.IsNullOrWhiteSpace(settings.ImageViewerOcrModelName)
                ? UseGeneralModelChoice
                : settings.ImageViewerOcrModelName;
            _llmVisionMaxMp = (float)Math.Clamp((double)Math.Max(settings.LlmVisionMaxPixels, 256 * 256) / 1_000_000.0, 0.25, 32.0);
            _llmVisionMaxMpBox.Value = _llmVisionMaxMp.ToString(CultureInfo.InvariantCulture);
            _llmAgentMaxLoopsSlider.Value = Math.Clamp(settings.LlmAgentMaxLoops, 1, 100);
            _llmDebugLogChk.Checked = settings.DebugLlmLogging;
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
        settings.ChatModeEnabled = _llmChatEnabledChk.Checked;
        settings.LlmChatApiUrl = _llmChatApiUrlBox.Value.Trim();
        settings.LlmModelName = _llmModelComboBox.Value?.Trim() ?? string.Empty;
        settings.LlmBatchVisionModelName = _llmBatchVisionModelComboBox.Value?.Trim() ?? string.Empty;
        string? imageViewerOcrModel = _llmImageViewerOcrModelComboBox.Value?.Trim();
        settings.ImageViewerOcrModelName = string.Equals(imageViewerOcrModel, UseGeneralModelChoice, StringComparison.Ordinal)
            ? string.Empty
            : imageViewerOcrModel ?? string.Empty;
        // max tokens / temperature are intentionally not exposed here — they're controlled by the selected server.
        settings.LlmVisionMaxPixels = Math.Max(256 * 256, (int)Math.Round(_llmVisionMaxMp * 1_000_000.0));
        settings.LlmAgentMaxLoops = _llmAgentMaxLoopsSlider.Value;
        settings.DebugLlmLogging = _llmDebugLogChk.Checked;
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
                _llmBatchVisionModelComboBox.Value?.Trim() ?? string.Empty,
                OcrDropdownValueToSetting(_llmImageViewerOcrModelComboBox.Value));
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
        _llmBatchVisionModelComboBox.Value = defaults.BatchVisionModelName;
        _llmImageViewerOcrModelComboBox.Value = string.IsNullOrWhiteSpace(defaults.ImageViewerOcrModelName)
            ? UseGeneralModelChoice
            : defaults.ImageViewerOcrModelName;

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
    /// Fills the three model dropdowns from a catalog (fetched or persisted). Currently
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
        string currentBatchVision = _llmBatchVisionModelComboBox.Value?.Trim() ?? string.Empty;
        string currentImageViewerOcr = _llmImageViewerOcrModelComboBox.Value?.Trim() ?? string.Empty;
        if (string.Equals(currentImageViewerOcr, UseGeneralModelChoice, StringComparison.Ordinal))
            currentImageViewerOcr = string.Empty;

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

        // ── Batch vision model
        if (visionModels.Count > 0)
        {
            var visionItems = new System.Collections.Generic.List<string>(visionModels);
            if (!string.IsNullOrWhiteSpace(currentBatchVision) &&
                !visionModels.Contains(currentBatchVision, StringComparer.OrdinalIgnoreCase))
                visionItems.Add(currentBatchVision);
            _llmBatchVisionModelComboBox.SetItems(visionItems);
            _llmBatchVisionModelComboBox.Value = currentBatchVision;
        }
        else if (!string.IsNullOrWhiteSpace(currentBatchVision))
        {
            _llmBatchVisionModelComboBox.SetItems(new[] { currentBatchVision });
            _llmBatchVisionModelComboBox.Value = currentBatchVision;
        }
        else
        {
            _llmBatchVisionModelComboBox.Value = string.Empty;
        }

        // ── Image viewer OCR model
        var ocrItems = new System.Collections.Generic.List<string> { UseGeneralModelChoice };
        ocrItems.AddRange(visionModels);
        if (!string.IsNullOrWhiteSpace(currentImageViewerOcr) &&
            !visionModels.Contains(currentImageViewerOcr, StringComparer.OrdinalIgnoreCase))
            ocrItems.Add(currentImageViewerOcr);
        _llmImageViewerOcrModelComboBox.SetItems(ocrItems);
        _llmImageViewerOcrModelComboBox.Value = string.IsNullOrWhiteSpace(currentImageViewerOcr)
            ? UseGeneralModelChoice
            : currentImageViewerOcr;
    }
}
