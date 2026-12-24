using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public sealed class LlmModelSelectorForm : Form
{
    [DllImport("uxtheme.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    private readonly LlmModelManager _service;
    private readonly string _apiUrl;
    private readonly LlmModelPurpose _purpose;
    private readonly bool _requireVision;
    private readonly string? _preferredModel;
    private readonly Label _infoLabel;
    private readonly Label _statusLabel;
    private readonly ListView _modelList;
    private readonly FlowLayoutPanel _buttonPanel;
    private readonly Button _refreshButton;
    private readonly Button _loadButton;
    private readonly Button _unloadButton;
    private readonly Button _useButton;
    private readonly Button _cancelButton;
    private readonly CheckBox _setDefaultCheckBox;
    private readonly bool _showLoadUnloadControls;

    private List<LlmModelInfo> _models = new();
    private bool _busy;
    private SettingsTheme.Palette _theme = SettingsTheme.Current;

    public string? SelectedModelId { get; private set; }

    public LlmModelSelectorForm(
        LlmModelManager service,
        string apiUrl,
        LlmModelPurpose purpose,
        bool requireVision,
        string? preferredModel,
        string title,
        string infoText,
        bool showLoadUnloadControls = true)
    {
        _service = service;
        _apiUrl = apiUrl;
        _purpose = purpose;
        _requireVision = requireVision;
        _preferredModel = preferredModel;
        _showLoadUnloadControls = showLoadUnloadControls;
        var theme = _theme;

        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        Width = 920;
        Height = 540;
        BackColor = theme.WindowBackground;
        ForeColor = theme.Foreground;

        _infoLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 46,
            Padding = new Padding(10, 10, 10, 6),
            Text = infoText,
            BackColor = theme.SubtleButtonBackground,
            ForeColor = theme.Foreground
        };

        _statusLabel = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 24,
            Padding = new Padding(10, 4, 10, 0),
            BackColor = theme.SubtleButtonBackground,
            ForeColor = theme.ForegroundMuted,
            Text = "Ready"
        };

        _modelList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BackColor = theme.ListBackground,
            ForeColor = theme.Foreground,
            BorderStyle = BorderStyle.FixedSingle
        };
        _modelList.Columns.Add("Model", 560);
        _modelList.Columns.Add("Loaded", 120);
        _modelList.Columns.Add("Vision", 90);
        _modelList.Columns.Add("Instances", 120);
        _modelList.SelectedIndexChanged += (s, e) => UpdateButtons();
        _modelList.DoubleClick += async (s, e) => await UseSelectedAsync();

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 44,
            Padding = new Padding(10, 6, 10, 6),
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = theme.SubtleButtonBackground
        };
        _buttonPanel = buttonPanel;

        _cancelButton = new Button { Text = "Cancel", Width = 96 };
        _cancelButton.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

        _useButton = new Button { Text = "Use Selected", Width = 120 };
        _useButton.Click += async (s, e) => await UseSelectedAsync();

        _unloadButton = new Button { Text = "Unload Selected", Width = 120, Visible = _showLoadUnloadControls };
        _unloadButton.Click += async (s, e) => await UnloadSelectedAsync();

        _loadButton = new Button { Text = "Load Selected", Width = 110, Visible = _showLoadUnloadControls };
        _loadButton.Click += async (s, e) => await LoadSelectedAsync();

        _refreshButton = new Button { Text = "Refresh", Width = 90 };
        _refreshButton.Click += async (s, e) => await RefreshModelsAsync(forceRefresh: true);

        _setDefaultCheckBox = new CheckBox
        {
            AutoSize = true,
            Text = BuildSetDefaultLabel(),
            ForeColor = theme.Foreground,
            BackColor = theme.SubtleButtonBackground,
            Margin = new Padding(6, 10, 24, 0),
            Checked = false
        };

        buttonPanel.Controls.Add(_cancelButton);
        buttonPanel.Controls.Add(_useButton);
        if (_showLoadUnloadControls)
        {
            buttonPanel.Controls.Add(_unloadButton);
            buttonPanel.Controls.Add(_loadButton);
        }
        buttonPanel.Controls.Add(_refreshButton);
        buttonPanel.Controls.Add(_setDefaultCheckBox);
        StyleButton(_cancelButton, isPrimary: false);
        StyleButton(_useButton, isPrimary: true);
        StyleButton(_unloadButton, isPrimary: false);
        StyleButton(_loadButton, isPrimary: false);
        StyleButton(_refreshButton, isPrimary: false);

        Controls.Add(_modelList);
        Controls.Add(buttonPanel);
        Controls.Add(_statusLabel);
        Controls.Add(_infoLabel);

        _modelList.HandleCreated += (s, e) => ApplyNativeTheme(_theme);
        Shown += async (s, e) => await RefreshModelsAsync();
        ApplyTheme(_theme);
    }

    /// <summary>Applies the main-window palette to the model selection dialog.</summary>
    public void ApplyTheme(SettingsTheme.Palette theme)
    {
        _theme = theme;
        BackColor = theme.WindowBackground;
        ForeColor = theme.Foreground;
        _infoLabel.BackColor = theme.SubtleButtonBackground;
        _infoLabel.ForeColor = theme.Foreground;
        _statusLabel.BackColor = theme.SubtleButtonBackground;
        _statusLabel.ForeColor = theme.ForegroundMuted;
        _modelList.BackColor = theme.ListBackground;
        _modelList.ForeColor = theme.Foreground;
        _buttonPanel.BackColor = theme.SubtleButtonBackground;
        _setDefaultCheckBox.BackColor = theme.SubtleButtonBackground;
        _setDefaultCheckBox.ForeColor = theme.Foreground;

        foreach (Button button in new[] { _cancelButton, _useButton, _unloadButton, _loadButton, _refreshButton })
        {
            bool isPrimary = button.Tag is bool flag && flag;
            StyleButton(button, isPrimary, theme);
        }

        ApplyNativeTheme(theme);
        Invalidate();
    }

    private void ApplyNativeTheme(SettingsTheme.Palette theme)
    {
        if (!_modelList.IsHandleCreated)
            return;

        int darkMode = theme.IsDark ? 1 : 0;
        SetWindowTheme(_modelList.Handle, theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
        DwmSetWindowAttribute(_modelList.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
    }

    private LlmModelInfo? SelectedModel
    {
        get
        {
            if (_modelList.SelectedItems.Count == 0)
                return null;
            return _modelList.SelectedItems[0].Tag as LlmModelInfo;
        }
    }

    private async Task RefreshModelsAsync(
        string? preferredSelection = null,
        bool skipBusyGuard = false,
        bool forceRefresh = false)
    {
        if (_busy && !skipBusyGuard)
            return;

        if (!skipBusyGuard)
            SetBusy(true, "Fetching models...");
        try
        {
            var catalog = await _service.GetModelCatalogAsync(_apiUrl, forceRefresh: forceRefresh);
            // Filtering only when the provider actually reports vision capabilities;
            // a catalog with no vision info at all must not hide every model.
            bool anyVisionKnown = catalog.AvailableModels.Any(m => m.IsVision);
            _models = catalog.AvailableModels
                .Where(m => !_requireVision || !anyVisionKnown || m.IsVision)
                .OrderByDescending(m => m.IsLoaded)
                .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _modelList.BeginUpdate();
            _modelList.Items.Clear();

            foreach (var model in _models)
            {
                string loadedText = model.IsLoaded ? "Yes" : "No";
                string visionText = model.IsVision ? "Yes" : "No";
                string instancesText = model.LoadedInstanceIds.Count.ToString();

                var item = new ListViewItem(new[]
                {
                    model.Id,
                    loadedText,
                    visionText,
                    instancesText
                })
                {
                    Tag = model
                };
                _modelList.Items.Add(item);
            }

            _modelList.EndUpdate();

            SelectBestModel(preferredSelection);
            _statusLabel.Text = $"Models: {_models.Count} | Loaded: {_models.Count(m => m.IsLoaded)}";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Failed to fetch models: {ex.Message}";
        }
        finally
        {
            if (!skipBusyGuard)
                SetBusy(false);
            UpdateButtons();
        }
    }

    private void SelectBestModel(string? preferredSelection)
    {
        string? desired = preferredSelection;
        if (string.IsNullOrWhiteSpace(desired))
            desired = _preferredModel;

        int index = -1;
        if (!string.IsNullOrWhiteSpace(desired))
        {
            index = _models.FindIndex(m => string.Equals(m.Id, desired, StringComparison.OrdinalIgnoreCase));
        }

        if (index < 0)
            index = _models.FindIndex(m => m.IsLoaded);

        if (index < 0 && _models.Count > 0)
            index = 0;

        if (index >= 0 && index < _modelList.Items.Count)
        {
            _modelList.Items[index].Selected = true;
            _modelList.Items[index].Focused = true;
            _modelList.EnsureVisible(index);
        }
    }

    private async Task LoadSelectedAsync()
    {
        if (_busy)
            return;

        var model = SelectedModel;
        if (model == null)
            return;

        SetBusy(true, $"Loading '{model.Id}'...");
        try
        {
            await _service.LoadModelAsync(_apiUrl, model.Id);
            await WaitForModelLoadedStateAsync(model.Id, expectedLoaded: true, timeoutMs: 10000);
            await RefreshModelsAsync(model.Id, skipBusyGuard: true, forceRefresh: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to load model '{model.Id}': {ex.Message}", "Model Load", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateButtons();
        }
    }

    private async Task UnloadSelectedAsync()
    {
        if (_busy)
            return;

        var model = SelectedModel;
        if (model == null)
            return;

        if (model.LoadedInstanceIds.Count == 0)
        {
            MessageBox.Show(this, "Selected model has no loaded instances.", "Model Unload", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Unload all instances for '{model.Id}' ({model.LoadedInstanceIds.Count})?",
            "Model Unload",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes)
            return;

        SetBusy(true, $"Unloading '{model.Id}'...");
        try
        {
            foreach (var instanceId in model.LoadedInstanceIds.ToList())
            {
                await _service.UnloadModelInstanceAsync(_apiUrl, instanceId);
            }

            await WaitForModelLoadedStateAsync(model.Id, expectedLoaded: false, timeoutMs: 8000);
            await RefreshModelsAsync(model.Id, skipBusyGuard: true, forceRefresh: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to unload model '{model.Id}': {ex.Message}", "Model Unload", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateButtons();
        }
    }

    private async Task UseSelectedAsync()
    {
        if (_busy)
            return;

        var model = SelectedModel;
        if (model == null)
            return;

        if (!model.IsLoaded)
        {
            var loadDecision = MessageBox.Show(
                this,
                $"Model '{model.Id}' is not loaded.\nLoad it now?",
                "Use Model",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (loadDecision != DialogResult.Yes)
                return;

            SetBusy(true, $"Loading '{model.Id}'...");
            try
            {
                await _service.LoadModelAsync(_apiUrl, model.Id);
                await WaitForModelLoadedStateAsync(model.Id, expectedLoaded: true, timeoutMs: 10000);
                await RefreshModelsAsync(model.Id, skipBusyGuard: true);
                model = SelectedModel;
                if (model == null || !model.IsLoaded)
                {
                    MessageBox.Show(this, "Model did not report as loaded after load request.", "Use Model", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                string failedModelId = model?.Id ?? "(unknown)";
                MessageBox.Show(this, $"Failed to load model '{failedModelId}': {ex.Message}", "Use Model", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            finally
            {
                SetBusy(false);
                UpdateButtons();
            }
        }

        SelectedModelId = model.Id;

        if (_setDefaultCheckBox.Checked)
        {
            try
            {
                SaveSelectedModelAsDefault(model.Id);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to save model default: {ex.Message}", "Model Default", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        if (status != null)
            _statusLabel.Text = status;
        UpdateButtons();
    }

    private void StyleButton(Button button, bool isPrimary, SettingsTheme.Palette? theme = null)
    {
        theme ??= _theme;
        button.Tag = isPrimary;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.BorderColor = isPrimary ? theme.Accent : theme.Border;
        button.FlatAppearance.MouseOverBackColor = isPrimary
            ? (theme.IsDark ? Color.FromArgb(20, 132, 230) : Color.FromArgb(0, 103, 192))
            : theme.ControlHoverBackground;
        button.FlatAppearance.MouseDownBackColor = isPrimary
            ? (theme.IsDark ? Color.FromArgb(0, 95, 175) : Color.FromArgb(0, 80, 150))
            : theme.SubtleButtonBackground;
        button.BackColor = isPrimary ? theme.Accent : theme.NeutralButtonBackground;
        button.ForeColor = isPrimary ? Color.White : theme.Foreground;
        button.Cursor = Cursors.Hand;
    }

    private async Task<bool> WaitForModelLoadedStateAsync(string modelId, bool expectedLoaded, int timeoutMs)
    {
        const int intervalMs = 500;
        int elapsedMs = 0;

        while (elapsedMs <= timeoutMs)
        {
            try
            {
                var catalog = await _service.GetModelCatalogAsync(_apiUrl, forceRefresh: true);
                var model = catalog.AvailableModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
                bool isLoaded = model?.IsLoaded == true;
                if (isLoaded == expectedLoaded)
                    return true;
            }
            catch
            {
                // Best-effort polling.
            }

            await Task.Delay(intervalMs);
            elapsedMs += intervalMs;
        }

        return false;
    }

    private void UpdateButtons()
    {
        var model = SelectedModel;
        bool hasSelection = model != null;
        bool loaded = hasSelection && model!.IsLoaded;
        bool hasLoadedInstances = hasSelection && model!.LoadedInstanceIds.Count > 0;

        _refreshButton.Enabled = !_busy;
        _loadButton.Enabled = !_busy && hasSelection && !loaded;
        _unloadButton.Enabled = !_busy && hasSelection && hasLoadedInstances;
        _useButton.Enabled = !_busy && hasSelection;
        _cancelButton.Enabled = !_busy;
        _modelList.Enabled = !_busy;
        _setDefaultCheckBox.Enabled = !_busy && hasSelection;
    }

    private string BuildSetDefaultLabel()
        => _purpose == LlmModelPurpose.Ocr
            ? "Set as default (OCR model)"
            : "Set as default (main model)";

    private void SaveSelectedModelAsDefault(string modelId)
    {
        var settings = AppSettings.Current;

        if (_purpose == LlmModelPurpose.Ocr)
            settings.OcrModelName = modelId;
        else
            settings.LlmModelName = modelId;

        settings.Save();
    }
}
