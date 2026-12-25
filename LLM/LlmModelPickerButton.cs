using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Model choice for the agent input row: a button that opens a menu listing the models of every
/// local provider - LM Studio and llama.cpp - grouped under headers. Same effect as the Settings
/// model dropdown (it writes the main model), but without opening Settings first.
///
/// A button plus a ContextMenuStrip rather than a ComboBox on purpose: the native DropDownList
/// clips its closed text and squeezes its owner-drawn rows whenever the control height and
/// ItemHeight disagree, which is the normal case under DPI scaling.
/// </summary>
public sealed class LlmModelPickerButton : Button
{
    private static readonly Color DarkButtonBg = Color.FromArgb(28, 28, 28);
    private static readonly Color DarkButtonBorder = Color.FromArgb(78, 78, 78);
    private static readonly Color DarkButtonHover = Color.FromArgb(44, 44, 44);
    private static readonly Color DarkButtonFg = Color.FromArgb(205, 205, 205);
    private static readonly Color DarkButtonPressed = Color.FromArgb(20, 20, 20);

    private enum MenuItemKind
    {
        Empty,
        Header
    }

    private sealed class ModelMenuColorTable : ProfessionalColorTable
    {
        private readonly SettingsTheme.Palette _theme;

        public ModelMenuColorTable(SettingsTheme.Palette theme) => _theme = theme;

        public override Color MenuBorder => _theme.Border;
        public override Color MenuItemSelected => _theme.ControlHoverBackground;
        public override Color MenuItemSelectedGradientBegin => _theme.ControlHoverBackground;
        public override Color MenuItemSelectedGradientEnd => _theme.ControlHoverBackground;
        public override Color MenuItemPressedGradientBegin => _theme.ControlHoverBackground;
        public override Color MenuItemPressedGradientEnd => _theme.ControlHoverBackground;
        public override Color ImageMarginGradientBegin => _theme.WindowBackground;
        public override Color ImageMarginGradientMiddle => _theme.WindowBackground;
        public override Color ImageMarginGradientEnd => _theme.WindowBackground;
        public override Color SeparatorDark => _theme.Border;
        public override Color SeparatorLight => Color.Transparent;
        public override Color ToolStripDropDownBackground => _theme.WindowBackground;
    }

    private sealed class ModelMenuRenderer : ToolStripProfessionalRenderer
    {
        public ModelMenuRenderer(SettingsTheme.Palette theme)
            : base(new ModelMenuColorTable(theme))
        { }
    }

    private sealed class Entry
    {
        public string? Header; // non-null => group label, not a choice
        public string ModelId = "";
        public string Provider = "";
        public bool IsLoaded;
    }

    private readonly List<Entry> _entries = new();
    private SettingsTheme.Palette _theme = SettingsTheme.Current;
    private ContextMenuStrip? _modelMenu;
    private readonly Dictionary<string, string> _providerByModel = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedModelId = "";

    /// <summary>Fired when the user picks a model, never for a group header.</summary>
    public event Action<string, string>? ModelSelected;

    public string? SelectedModelId => string.IsNullOrEmpty(_selectedModelId) ? null : _selectedModelId;

    /// <summary>
    /// Optional fire-and-forget refresh, run the moment the button is clicked. It is deliberately
    /// NOT awaited: the catalogs come from the network (whose client has no timeout), and making
    /// the menu wait for them meant that with a server down the click appeared to do nothing.
    /// Whatever the refresh finds is there for the next opening.
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<Task>? RefreshOnOpen { get; set; }

    /// <summary>Providers that actually have models, with how many each contributes.</summary>
    public IReadOnlyList<(string Provider, int Count)> NonEmptyGroups { get; private set; } =
        Array.Empty<(string, int)>();

    public LlmModelPickerButton()
    {
        var theme = SettingsTheme.Current;
        FlatStyle = FlatStyle.Flat;
        BackColor = theme.IsDark ? DarkButtonBg : theme.NeutralButtonBackground;
        ForeColor = theme.IsDark ? DarkButtonFg : theme.Foreground;
        Font = new Font("Segoe UI", 9);
        TextAlign = ContentAlignment.MiddleLeft;
        FlatAppearance.BorderSize = 1;
        FlatAppearance.BorderColor = theme.IsDark ? DarkButtonBorder : theme.Border;
        FlatAppearance.MouseOverBackColor = theme.IsDark ? DarkButtonHover : theme.ControlHoverBackground;
        FlatAppearance.MouseDownBackColor = theme.IsDark ? DarkButtonPressed : theme.SubtleButtonBackground;
        Cursor = Cursors.Hand;
        UseMnemonic = false;

        Click += (s, e) =>
        {
            if (RefreshOnOpen != null)
            {
                // Started, not awaited: ShowModelMenu below runs a modal loop, and the refresh
                // continuations get to run inside it. Must start on the UI thread - the refresh
                // updates these controls.
                _ = RunRefreshAsync();
            }

            ShowModelMenu();
        };
        ApplyTheme(theme);
    }

    /// <summary>Applies the light palette or the original dark button styling to the picker.</summary>
    public void ApplyTheme(SettingsTheme.Palette theme)
    {
        _theme = theme;
        if (theme.IsDark)
        {
            BackColor = DarkButtonBg;
            ForeColor = DarkButtonFg;
            FlatAppearance.BorderColor = DarkButtonBorder;
            FlatAppearance.MouseOverBackColor = DarkButtonHover;
            FlatAppearance.MouseDownBackColor = DarkButtonPressed;
        }
        else
        {
            BackColor = theme.NeutralButtonBackground;
            ForeColor = theme.Foreground;
            FlatAppearance.BorderColor = theme.Border;
            FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
            FlatAppearance.MouseDownBackColor = theme.SubtleButtonBackground;
        }

        if (_modelMenu != null && !_modelMenu.IsDisposed)
            ApplyMenuTheme(_modelMenu, theme);
        Invalidate();
    }

    private static void ApplyMenuTheme(ContextMenuStrip menu, SettingsTheme.Palette theme)
    {
        menu.BackColor = theme.WindowBackground;
        menu.ForeColor = theme.Foreground;
        menu.Renderer = new ModelMenuRenderer(theme);

        foreach (ToolStripItem item in menu.Items)
        {
            item.BackColor = theme.WindowBackground;
            if (item is ToolStripLabel label)
            {
                label.ForeColor = label.Tag is MenuItemKind kind && kind == MenuItemKind.Header
                    ? theme.ForegroundMuted
                    : theme.Foreground;
            }
            else if (item is ToolStripMenuItem modelItem)
            {
                var entry = modelItem.Tag as Entry;
                modelItem.ForeColor = entry?.IsLoaded == true ? LoadedForeground(theme) : theme.Foreground;
            }
            else if (item is ToolStripSeparator separator)
            {
                separator.BackColor = theme.Border;
            }
        }
    }

    private static Color LoadedForeground(SettingsTheme.Palette theme) =>
        theme.IsDark ? Color.FromArgb(150, 200, 150) : Color.FromArgb(0, 130, 70);

    private int Scale(int pixels) => (int)(pixels * (DeviceDpi / 96.0));

    /// <summary>Replaces the list with one group per provider; empty groups are dropped.</summary>
    public void SetGroups(IEnumerable<(string Provider, IReadOnlyList<LlmModelInfo> Models)> groups, string? selectedModelId)
    {
        _entries.Clear();
        var groupSummary = new List<(string, int)>();

        foreach (var (provider, models) in groups)
        {
            var usable = (models ?? new List<LlmModelInfo>()).Where(m => !string.IsNullOrWhiteSpace(m.Id)).ToList();
            if (usable.Count == 0)
                continue;

            groupSummary.Add((provider, usable.Count));
            _entries.Add(new Entry { Header = $"{provider} ({usable.Count})" });

            foreach (var model in usable)
            {
                _providerByModel[model.Id] = provider;
                _entries.Add(new Entry
                {
                    ModelId = model.Id,
                    Provider = provider,
                    IsLoaded = model.IsLoaded
                });
            }
        }

        NonEmptyGroups = groupSummary;
        SelectModel(selectedModelId);
        UpdateDisplayText();
    }

    /// <summary>Remembers which server each id came from, for lists built without models.</summary>
    public void RememberProviders(IEnumerable<(string Provider, IReadOnlyList<LlmModelInfo> Models)> groups)
    {
        _providerByModel.Clear();
        foreach (var (provider, models) in groups)
        {
            foreach (var model in models ?? new List<LlmModelInfo>())
            {
                if (!string.IsNullOrWhiteSpace(model.Id))
                    _providerByModel[model.Id] = provider;
            }
        }
    }

    /// <summary>
    /// Marks a model as the current choice. Falls back to the loaded one, then to the first, so
    /// the button always shows something usable. Returns false when nothing can be selected.
    /// </summary>
    public bool SelectModel(string? modelId)
    {
        Entry? entry = Find(m => !string.IsNullOrWhiteSpace(modelId) &&
                                 string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        bool found = entry != null;
        entry ??= Find(m => m.IsLoaded) ?? _entries.FirstOrDefault(e => e.Header == null);

        _selectedModelId = entry?.ModelId ?? "";
        return found;
    }

    private Entry? Find(Func<Entry, bool> predicate) => _entries.FirstOrDefault(e => e.Header == null && predicate(e));

    private async Task RunRefreshAsync()
    {
        try { await RefreshOnOpen!(); }
        catch { /* a stale list is not worth a dialog */ }
    }

    /// <summary>
    /// The menu built for the last opening. Held in a field because the popup must outlive the
    /// method that opened it - disposing it on the spot closed it as soon as it appeared.
    /// </summary>
    public ContextMenuStrip? CurrentMenu => _modelMenu;

    private void ShowModelMenu()
    {
        _modelMenu?.Dispose();
        ContextMenuStrip menu = BuildModelMenu();
        _modelMenu = menu;
        // Control-relative, not screen: the parameter is called screenLocation, but the strip
        // positions the popup against the control's client area. Passing screen coordinates
        // threw the popup to the far corner of the display.
        menu.Show(this, new Point(0, Height + 1));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _modelMenu?.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Builds the grouped menu. Kept separate so tests can inspect it without showing it.</summary>
    public ContextMenuStrip BuildModelMenu()
    {
        var theme = _theme;
        var menu = new ContextMenuStrip
        {
            BackColor = theme.WindowBackground,
            ForeColor = theme.Foreground,
            Renderer = new ModelMenuRenderer(theme),
            RenderMode = ToolStripRenderMode.ManagerRenderMode,
            AutoClose = true,
            ShowImageMargin = false,
            Padding = new Padding(2, 3, 2, 3),
            MinimumSize = new Size(Scale(320), 0)
        };

        var headerFont = new Font(Font, FontStyle.Bold);
        bool firstHeader = true;

        if (_entries.Count == 0)
        {
            menu.Items.Add(new ToolStripLabel(Localization.T("model_picker_no_models"))
            {
                Tag = MenuItemKind.Empty,
                ForeColor = theme.Foreground,
                AutoSize = false,
                Width = Math.Max(Scale(300), menu.Width - Scale(12)),
                Padding = new Padding(6, 5, 6, 5)
            });
            return menu;
        }

        foreach (var entry in _entries)
        {
            if (entry.Header != null)
            {
                if (!firstHeader)
                    menu.Items.Add(new ToolStripSeparator { BackColor = theme.Border });

                // Labels rather than disabled items: a disabled menu item is repainted in the
                // system grey no matter what ForeColor says, and headers need to stay legible.
                menu.Items.Add(new ToolStripLabel(entry.Header)
                {
                    Tag = MenuItemKind.Header,
                    ForeColor = theme.ForegroundMuted,
                    Font = headerFont,
                    AutoSize = false,
                    Width = Math.Max(Scale(300), menu.Width - Scale(12)),
                    TextAlign = ContentAlignment.MiddleLeft,
                    Padding = new Padding(6, 5, 6, 3)
                });
                firstHeader = false;
                continue;
            }

            bool isCurrent = string.Equals(entry.ModelId, _selectedModelId, StringComparison.OrdinalIgnoreCase);
            var item = new ToolStripMenuItem($"{(entry.IsLoaded ? "● " : string.Empty)}{entry.ModelId}")
            {
                ForeColor = entry.IsLoaded ? LoadedForeground(theme) : theme.Foreground,
                Checked = isCurrent,
                CheckOnClick = false,
                Tag = entry
            };
            item.Click += (s, e) => PickEntry((Entry)((ToolStripMenuItem)s!).Tag!);
            menu.Items.Add(item);
        }

        return menu;
    }

    /// <summary>Applies a model by id (used by tests and by any caller that knows the id).</summary>
    public void Pick(string modelId)
    {
        var entry = Find(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (entry != null)
            PickEntry(entry);
    }

    private void PickEntry(Entry entry)
    {
        if (entry.Header != null || string.IsNullOrEmpty(entry.ModelId))
            return;

        _selectedModelId = entry.ModelId;
        UpdateDisplayText();
        ModelSelected?.Invoke(entry.ModelId, entry.Provider);
    }

    private string ProviderOf(string modelId) =>
        _providerByModel.TryGetValue(modelId, out var provider) ? provider : AppSettings.Current.LlmProvider;

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateDisplayText();
    }

    /// <summary>
    /// Button shows the current model with a chevron, truncated with an ellipsis - the menu is
    /// where the full id and the grouping live.
    /// </summary>
    private void UpdateDisplayText()
    {
        string label = string.IsNullOrEmpty(_selectedModelId)
            ? Localization.T("model_picker_placeholder")
            : $"{_selectedModelId}  \u25BE";

        int available = Math.Max(40, ClientSize.Width - Scale(8));
        Text = TextRenderer.MeasureText(label, Font, Size.Empty, TextFormatFlags.NoPrefix).Width <= available
            ? label
            : Ellipsize(label, available);
    }

    private string Ellipsize(string text, int availableWidth)
    {
        // Binary search on the prefix length: MeasureText per character is needlessly slow for
        // a control that repaints on every layout pass.
        if (TextRenderer.MeasureText("...", Font, Size.Empty, TextFormatFlags.NoPrefix).Width > availableWidth)
            return string.Empty;

        int low = 0;
        int high = text.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            int width = TextRenderer.MeasureText(text.Substring(0, mid) + "...", Font, Size.Empty, TextFormatFlags.NoPrefix).Width;
            if (width <= availableWidth)
                low = mid;
            else
                high = mid - 1;
        }

        return text.Substring(0, low) + "...";
    }

    /// <summary>Provider reported for the current selection, defaulting to the configured one.</summary>
    public string SelectedProvider => string.IsNullOrEmpty(_selectedModelId)
        ? AppSettings.Current.LlmProvider
        : ProviderOf(_selectedModelId);
}