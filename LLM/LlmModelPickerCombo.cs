using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Model choice for the agent input row. One dropdown that lists the models of every local
/// provider - LM Studio and llama.cpp - separated by group headers, so switching models does not
/// mean opening Settings and flipping the provider dropdown first.
///
/// Group headers are labels, not choices: clicking or arrowing into one bounces straight back to
/// the last real selection, which is why both mouse and keyboard paths filter them.
/// </summary>
public sealed class LlmModelPickerCombo : ComboBox
{
    private const int ItemHeightPx = 22;

    private static readonly Color HeaderBg = Color.FromArgb(52, 52, 56);
    private static readonly Color HeaderFg = Color.FromArgb(120, 190, 255);
    private static readonly Color ModelFg = Color.FromArgb(220, 220, 220);
    private static readonly Color LoadedFg = Color.FromArgb(140, 230, 140);
    private static readonly Color SelBg = Color.FromArgb(0, 90, 158);

    private readonly List<Entry> _entries = new();
    private int _lastSelectableIndex = -1;
    private bool _suppressSelectionEvents;

    /// <summary>Fired when the user picks a real model, never for a group header.</summary>
    public event Action<string, string>? ModelSelected;

    public string? SelectedModelId { get; private set; }

    private sealed class Entry
    {
        public string? Header; // non-null => group header row
        public string ModelId = "";
        public bool IsLoaded;
        public string Text = "";
    }

    public LlmModelPickerCombo()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        ItemHeight = 22;
        BackColor = Color.FromArgb(50, 50, 50);
        ForeColor = ModelFg;
        Font = new Font("Segoe UI", 9);
        DropDownWidth = 380;
        IntegralHeight = false;
    }

    private int Scale(int pixels) => (int)(pixels * (DeviceDpi / 96.0));

    /// <summary>
    /// Replaces the list with one group per provider. Empty groups are dropped, so a machine
    /// running only LM Studio does not see an empty llama.cpp heading.
    /// </summary>
    public void SetGroups(IEnumerable<(string Provider, IReadOnlyList<LlmModelInfo> Models)> groups, string? selectedModelId)
    {
        _entries.Clear();
        _lastSelectableIndex = -1;

        foreach (var (provider, models) in groups)
        {
            if (models == null || models.Count == 0)
                continue;

            _entries.Add(new Entry { Header = $"{provider} ({models.Count})" });
            foreach (var model in models)
            {
                if (string.IsNullOrWhiteSpace(model.Id))
                    continue;

                int index = _entries.Count;
                _entries.Add(new Entry
                {
                    ModelId = model.Id,
                    IsLoaded = model.IsLoaded,
                    Text = (model.IsLoaded ? "● " : string.Empty) + model.Id
                });
                if (_lastSelectableIndex < 0 || index > _lastSelectableIndex)
                    _lastSelectableIndex = index;
            }
        }

        bool empty = !HasSelectableEntry();
        if (empty)
            _entries.Add(new Entry { Header = Localization.T("model_picker_no_models") });

        _suppressSelectionEvents = true;
        Items.Clear();
        foreach (var entry in _entries)
            Items.Add(entry.Text);
        _suppressSelectionEvents = false;

        SelectedModelId = null;
        if (empty)
        {
            // Nothing to choose from yet: leave the closed field blank rather than showing the
            // "no models" heading as if it were the selection.
            SelectedIndex = -1;
            return;
        }

        SelectModel(selectedModelId);
    }

    /// <summary>Selects a model by id (or the loaded one, or the first) without firing <see cref="ModelSelected"/>.</summary>
    public void SelectModel(string? modelId)
    {
        int index = FindIndex(m => !string.IsNullOrWhiteSpace(modelId) &&
                                   string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = FindIndex(m => m.IsLoaded);
        if (index < 0)
            index = FirstSelectableIndex();

        _suppressSelectionEvents = true;
        SelectedIndex = index;
        _suppressSelectionEvents = false;

        if (index >= 0 && index < _entries.Count)
        {
            SelectedModelId = _entries[index].ModelId;
            _lastSelectableIndex = index;
        }
    }

    private int FirstSelectableIndex()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Header == null)
                return i;
        }
        return -1;
    }

    private bool HasSelectableEntry()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Header == null)
                return true;
        }
        return false;
    }

    private int FindIndex(Func<Entry, bool> predicate)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Header == null && predicate(_entries[i]))
                return i;
        }
        return -1;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _entries.Count)
        {
            base.OnDrawItem(e);
            return;
        }

        var entry = _entries[e.Index];
        Rectangle bounds = e.Bounds;

        if (entry.Header != null)
        {
            // Headers are separated from the list by their own band and colour.
            using (var bg = new SolidBrush(HeaderBg))
                e.Graphics.FillRectangle(bg, bounds);
            TextRenderer.DrawText(e.Graphics, entry.Header, Font,
                new Point(bounds.Left + 4, bounds.Top + 2), HeaderFg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var bg = new SolidBrush(selected ? SelBg : BackColor))
            e.Graphics.FillRectangle(bg, bounds);

        Color fg = entry.IsLoaded ? LoadedFg : ModelFg;
        if (selected)
            fg = Color.White;

        TextRenderer.DrawText(e.Graphics, entry.Text, Font,
            new Point(bounds.Left + 6, bounds.Top + 2), fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    /// <summary>Arrow keys skip over the group headers instead of landing on them.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if ((e.KeyCode == Keys.Down || e.KeyCode == Keys.Up) && _entries.Count > 0)
        {
            e.Handled = true;
            int next = e.KeyCode == Keys.Down ? SelectedIndex + 1 : SelectedIndex - 1;
            while (next >= 0 && next < _entries.Count && _entries[next].Header != null)
                next += e.KeyCode == Keys.Down ? 1 : -1;

            if (next >= 0 && next < _entries.Count)
                SelectedIndex = next;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        if (_suppressSelectionEvents)
        {
            base.OnSelectedIndexChanged(e);
            return;
        }

        if (SelectedIndex >= 0 && SelectedIndex < _entries.Count && _entries[SelectedIndex].Header != null)
        {
            // A header is not a choice: bounce back so the field never reads as a group name.
            _suppressSelectionEvents = true;
            SelectedIndex = _lastSelectableIndex >= 0 ? _lastSelectableIndex : SelectedIndex;
            _suppressSelectionEvents = false;
            return;
        }

        base.OnSelectedIndexChanged(e);

        if (SelectedIndex >= 0 && SelectedIndex < _entries.Count)
        {
            SelectedModelId = _entries[SelectedIndex].ModelId;
            _lastSelectableIndex = SelectedIndex;
            ModelSelected?.Invoke(SelectedModelId, ProviderOf(SelectedModelId));
        }
    }

    /// <summary>
    /// The provider a model came from, recorded when the groups were set. Needed because the
    /// same id can be offered by both servers (an OpenAI-compatible id in both catalogs).
    /// </summary>
    private readonly Dictionary<string, string> _providerByModel = new(StringComparer.OrdinalIgnoreCase);

    public void RememberProviders(IEnumerable<(string Provider, IReadOnlyList<LlmModelInfo> Models)> groups)
    {
        _providerByModel.Clear();
        foreach (var (provider, models) in groups)
        {
            foreach (var model in models)
            {
                if (!string.IsNullOrWhiteSpace(model.Id))
                    _providerByModel[model.Id] = provider;
            }
        }
    }

    private string ProviderOf(string? modelId) =>
        !string.IsNullOrEmpty(modelId) && _providerByModel.TryGetValue(modelId, out var provider)
            ? provider
            : AppSettings.Current.LlmProvider;
}