using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using SpeedExplorer.Design;

namespace SpeedExplorer;

/// <summary>
/// Manual context actions page: a list of user-defined context menu entries with
/// rich inline help, quick-add templates, a live command preview, run-as mode,
/// reorder buttons, a duplicate button and a test button.
/// </summary>
internal sealed class ManualContextActionsSettingsControl : SettingsPage
{
    private const string SampleFile = @"C:\Example\report.txt";

    private ListBox _list = null!;
    private TextField _nameBox = null!, _commandBox = null!, _argsBox = null!, _extensionsBox = null!, _workingDirBox = null!;
    private Dropdown _appliesToBox = null!, _runAsBox = null!;
    private ToggleSwitch _allowMultipleChk = null!, _visibleChk = null!;
    private FlatButton _moveUpBtn = null!, _moveDownBtn = null!, _duplicateBtn = null!, _testBtn = null!;
    private PreviewText _preview = null!;
    private Label _statusLabel = null!;
    private readonly List<ManualContextAction> _actions = new();
    private bool _updating = false;

    // Localized labels for the two dropdowns; the stored values stay canonical ("Files", "Cmd", …).
    private readonly string[] _appliesDisplay;
    private readonly string[] _runAsDisplay;

    public event EventHandler? SettingsChanged;

    public ManualContextActionsSettingsControl() : base(Localization.T("context_menu_tab"))
    {
        Font = new Font("Segoe UI", 10);

        _appliesDisplay = new[] { Localization.T("applies_files"), Localization.T("applies_folders"), Localization.T("applies_both") };
        _runAsDisplay = new[] { Localization.T("action_run_auto"), Localization.T("action_run_cmd"), Localization.T("action_run_powershell") };

        BuildIntro();
        BuildListAndEditor();
        BuildHelp();
    }

    // ---------------------------------------------------------------- UI

    private int ScaleLogical(int pixels)
    {
        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        return (int)Math.Round(pixels * (dpi / 96.0));
    }

    private void ApplyDpiMetrics()
    {
        _list.Height = Math.Max(1, ScaleLogical(120));
        _list.Parent?.PerformLayout();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDpiMetrics();
        PerformLayout();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyDpiMetrics();
        PerformLayout();
        Invalidate();
    }

    private void BuildIntro()
    {
        var intro = new SettingsGroup();
        intro.AddRow(Localization.T("actions_intro_title"), string.Empty, new HelpText(Localization.T("actions_intro")), stacked: true);

        // Quick-add templates
        var quickRow = new TemplateRowPanel();
        var templateDefs = new (string Key, Action<ManualContextAction> Fill)[]
        {
            ("actions_template_open", a => { a.Name = Localization.T("actions_template_open"); a.Command = "rundll32.exe"; a.Args = "shell32.dll,OpenAs_RunDLL {path}"; }),
            ("actions_template_copy_path", a => { a.Name = Localization.T("actions_template_copy_path"); a.Command = "cmd.exe"; a.Args = "/c clip < \"{path}\""; a.RunAs = "Cmd"; }),
            ("actions_template_7z_extract", a => { a.Name = Localization.T("actions_template_7z_extract"); a.Command = "7z.exe"; a.Args = "x {paths} -o\"{dir}\""; a.AppliesTo = "Files"; a.Extensions = ".zip,.rar,.7z,.tar,.gz"; }),
            ("actions_template_open_cmd", a => { a.Name = Localization.T("actions_template_open_cmd"); a.Command = "cmd.exe"; a.Args = "/k cd {dir}"; a.RunAs = "Cmd"; }),
            ("actions_template_open_powershell", a => { a.Name = Localization.T("actions_template_open_powershell"); a.Command = "powershell.exe"; a.Args = "-NoExit -Command \"Set-Location {dir}\""; a.RunAs = "PowerShell"; }),
        };

        foreach (var (key, fill) in templateDefs)
        {
            var btn = new FlatButton { Text = Localization.T(key), Kind = ButtonKind.Secondary };
            btn.Click += (_, _) => AddFromTemplate(fill);
            quickRow.AddButton(btn);
        }

        intro.AddRow(Localization.T("actions_quick_add"), Localization.T("actions_quick_add_desc"), quickRow, stacked: true);
        AddSection(null, intro);
    }

    private void BuildListAndEditor()
    {
        var group = new SettingsGroup();

        // --- Actions list -------------------------------------------------
        _list = new ListBox { Height = 120, IntegralHeight = false };
        _list.SelectedIndexChanged += (s, e) => LoadSelected();
        group.AddRow(Localization.T("actions_list"), Localization.T("actions_list_desc"), _list, stacked: true);

        var listButtons = new ButtonRowPanel { FlowDirection = FlowDirection.LeftToRight };
        var addBtn = new FlatButton { Text = Localization.T("action_new"), Kind = ButtonKind.Secondary };
        var deleteBtn = new FlatButton { Text = Localization.T("action_delete"), Kind = ButtonKind.Secondary };
        _duplicateBtn = new FlatButton { Text = Localization.T("action_duplicate"), Kind = ButtonKind.Secondary };
        _moveUpBtn = new FlatButton { Text = "↑ " + Localization.T("action_move_up"), Kind = ButtonKind.Secondary };
        _moveDownBtn = new FlatButton { Text = "↓ " + Localization.T("action_move_down"), Kind = ButtonKind.Secondary };
        addBtn.Click += (s, e) => AddNew();
        deleteBtn.Click += (s, e) => DeleteSelected();
        _duplicateBtn.Click += (s, e) => DuplicateSelected();
        _moveUpBtn.Click += (s, e) => MoveSelected(-1);
        _moveDownBtn.Click += (s, e) => MoveSelected(1);
        listButtons.AddButtons(addBtn, deleteBtn, _duplicateBtn, _moveUpBtn, _moveDownBtn);
        group.AddRow(string.Empty, Localization.T("actions_order_desc"), listButtons, stacked: true);

        // --- Editor fields ------------------------------------------------
        _nameBox = group.AddText(Localization.T("action_name"), Localization.T("action_name_desc"), string.Empty, "Open with Notepad");
        _commandBox = group.AddText(Localization.T("action_command"), Localization.T("action_command_desc"), string.Empty, "notepad.exe");
        _argsBox = group.AddText(Localization.T("action_args"), Localization.T("action_args_desc"), string.Empty, "{path}");

        _appliesToBox = group.AddDropdown(Localization.T("action_applies"), Localization.T("action_applies_desc"), string.Empty, string.Empty, string.Empty, _ => { });
        _appliesToBox.SetItems(_appliesDisplay);

        _extensionsBox = group.AddText(Localization.T("action_ext"), Localization.T("action_ext_desc"), string.Empty, ".zip,.rar");
        _workingDirBox = group.AddText(Localization.T("action_workdir"), Localization.T("action_workdir_desc"), string.Empty, "{dir}");

        _runAsBox = group.AddDropdown(Localization.T("action_run_as"), Localization.T("action_run_as_desc"), string.Empty, string.Empty, string.Empty, _ => { });
        _runAsBox.SetItems(_runAsDisplay);

        _allowMultipleChk = group.AddToggle(Localization.T("action_allow_multi"), Localization.T("action_allow_multi_desc"), true, _ => { });
        _visibleChk = group.AddToggle(Localization.T("action_visible"), Localization.T("action_visible_desc"), true, _ => { });

        _allowMultipleChk.CheckedChanged += (s, e) => ApplyEdits();
        _visibleChk.CheckedChanged += (s, e) => ApplyEdits();
        _appliesToBox.ValueChanged += (s, e) => ApplyEdits();
        _runAsBox.ValueChanged += (s, e) => ApplyEdits();
        _nameBox.ValueChanged += (s, e) => ApplyEdits();
        _commandBox.ValueChanged += (s, e) => ApplyEdits();
        _argsBox.ValueChanged += (s, e) => ApplyEdits();
        _extensionsBox.ValueChanged += (s, e) => ApplyEdits();
        _workingDirBox.ValueChanged += (s, e) => ApplyEdits();

        // --- Preview + test ----------------------------------------------
        _preview = group.AddPreview(Localization.T("action_preview"), Localization.T("action_preview_desc"));
        _preview.SetPreview("Consolas", 10f, SampleFile);

        var testRow = new ButtonRowPanel { FlowDirection = FlowDirection.LeftToRight };
        _testBtn = new FlatButton { Text = Localization.T("action_test"), Kind = ButtonKind.Secondary };
        _testBtn.Click += (s, e) => TestAction();
        _statusLabel = new Label
        {
            Text = string.Empty,
            AutoSize = true,
            Tag = "dim",
            Margin = new Padding(12, 6, 0, 0),
        };
        testRow.AddButton(_testBtn);
        testRow.Controls.Add(_statusLabel);
        group.AddRow(string.Empty, Localization.T("action_test_desc"), testRow, stacked: true);

        AddSection(null, group);
        Controls.Add(group);
    }

    private void BuildHelp()
    {
        var help = new SettingsGroup();
        help.AddRow(Localization.T("actions_tokens_title"), Localization.T("actions_tokens_desc"),
            new HelpText(Localization.T("actions_tokens_desc"), monospace: true), stacked: true);
        help.AddRow(Localization.T("actions_examples_title"), string.Empty,
            new HelpText(Localization.T("actions_examples_desc"), monospace: true), stacked: true);
        AddSection(Localization.T("actions_help_title"), help);
    }

    // ---------------------------------------------------------------- data

    public void LoadFromSettings(AppSettings settings)
    {
        _actions.Clear();
        _actions.AddRange((settings.ManualContextActions ?? new List<ManualContextAction>()).Select(Clone));
        RefreshList();
        _statusLabel.Text = string.Empty;
        if (_actions.Count > 0)
            _list.SelectedIndex = 0;
        else
            ClearEditor();
    }

    public void ApplyToSettings(AppSettings settings)
    {
        ApplyEdits();
        settings.ManualContextActions = _actions.Select(Clone).ToList();
    }

    private static ManualContextAction Clone(ManualContextAction a) => new()
    {
        Name = a.Name,
        Command = a.Command,
        Args = a.Args,
        AppliesTo = a.AppliesTo,
        Extensions = a.Extensions,
        AllowMultiple = a.AllowMultiple,
        WorkingDir = a.WorkingDir,
        VisibleInShell = a.VisibleInShell,
        RunAs = string.IsNullOrWhiteSpace(a.RunAs) ? "Auto" : a.RunAs,
    };

    private void RefreshList()
    {
        _list.Items.Clear();
        foreach (var a in _actions)
            _list.Items.Add(string.IsNullOrWhiteSpace(a.Name) ? "Unnamed" : a.Name);
        UpdateMoveButtons();
    }

    private void LoadSelected()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _actions.Count) return;
        _updating = true;
        var a = _actions[_list.SelectedIndex];
        _nameBox.Value = a.Name;
        _commandBox.Value = a.Command;
        _argsBox.Value = a.Args;
        _appliesToBox.Value = DisplayForApplies(a.AppliesTo);
        _extensionsBox.Value = a.Extensions;
        _workingDirBox.Value = a.WorkingDir;
        _runAsBox.Value = DisplayForRunAs(a.RunAs);
        _allowMultipleChk.Checked = a.AllowMultiple;
        _visibleChk.Checked = a.VisibleInShell;
        _updating = false;
        UpdatePreview();
        UpdateMoveButtons();
        _statusLabel.Text = string.Empty;
    }

    private void ClearEditor()
    {
        _updating = true;
        _nameBox.Value = string.Empty;
        _commandBox.Value = string.Empty;
        _argsBox.Value = string.Empty;
        _appliesToBox.Value = _appliesDisplay[2];
        _extensionsBox.Value = string.Empty;
        _workingDirBox.Value = string.Empty;
        _runAsBox.Value = _runAsDisplay[0];
        _allowMultipleChk.Checked = true;
        _visibleChk.Checked = true;
        _updating = false;
        UpdateMoveButtons();
        _preview.SetPreview("Consolas", 10f, "(no action selected)");
    }

    private void UpdateMoveButtons()
    {
        int i = _list.SelectedIndex;
        bool has = i >= 0 && i < _actions.Count;
        _moveUpBtn.Enabled = has && i > 0;
        _moveDownBtn.Enabled = has && i < _actions.Count - 1;
    }

    private static string DisplayForApplies(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "files" => Localization.T("applies_files"),
        "folders" => Localization.T("applies_folders"),
        _ => Localization.T("applies_both"),
    };

    private static string DisplayForRunAs(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "cmd" => Localization.T("action_run_cmd"),
        "powershell" => Localization.T("action_run_powershell"),
        _ => Localization.T("action_run_auto"),
    };

    private static string ValueForApplies(string display) => display == Localization.T("applies_files") ? "Files"
        : display == Localization.T("applies_folders") ? "Folders"
        : "Both";

    private static string ValueForRunAs(string display) => display == Localization.T("action_run_cmd") ? "Cmd"
        : display == Localization.T("action_run_powershell") ? "PowerShell"
        : "Auto";

    // ---------------------------------------------------------------- actions

    private void AddNew()
    {
        _actions.Add(new ManualContextAction());
        RefreshList();
        _list.SelectedIndex = _actions.Count - 1;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AddFromTemplate(Action<ManualContextAction> fill)
    {
        var action = new ManualContextAction();
        fill(action);
        _actions.Add(action);
        RefreshList();
        _list.SelectedIndex = _actions.Count - 1;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DuplicateSelected()
    {
        if (_list.SelectedIndex < 0) return;
        var copy = Clone(_actions[_list.SelectedIndex]);
        copy.Name += " " + Localization.T("action_duplicate");
        _actions.Insert(_list.SelectedIndex + 1, copy);
        RefreshList();
        _list.SelectedIndex = _list.SelectedIndex + 1;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void MoveSelected(int delta)
    {
        int i = _list.SelectedIndex;
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _actions.Count) return;
        (_actions[i], _actions[j]) = (_actions[j], _actions[i]);
        RefreshList();
        _list.SelectedIndex = j;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DeleteSelected()
    {
        if (_list.SelectedIndex < 0) return;
        int old = _list.SelectedIndex;
        _actions.RemoveAt(old);
        RefreshList();
        if (_actions.Count > 0)
            _list.SelectedIndex = Math.Min(old, _actions.Count - 1);
        else
            ClearEditor();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TestAction()
    {
        ApplyEdits();
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _actions.Count) return;
        var action = _actions[_list.SelectedIndex];
        if (string.IsNullOrWhiteSpace(action.Command))
        {
            _statusLabel.Text = Localization.T("action_err_no_command");
            return;
        }
        ManualContextActionService.ExecuteAction(action, new[] { SampleFile }, this);
        _statusLabel.Text = Localization.T("action_test_done");
    }

    private void ApplyEdits()
    {
        if (_updating) return;
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _actions.Count) return;

        var a = _actions[_list.SelectedIndex];
        a.Name = _nameBox.Value;
        a.Command = _commandBox.Value;
        a.Args = _argsBox.Value;
        a.AppliesTo = ValueForApplies(_appliesToBox.Value ?? "");
        a.Extensions = _extensionsBox.Value;
        a.WorkingDir = _workingDirBox.Value;
        a.RunAs = ValueForRunAs(_runAsBox.Value ?? "");
        a.AllowMultiple = _allowMultipleChk.Checked;
        a.VisibleInShell = _visibleChk.Checked;

        string display = string.IsNullOrWhiteSpace(a.Name) ? "Unnamed" : a.Name;
        if (_list.Items[_list.SelectedIndex]?.ToString() != display)
            _list.Items[_list.SelectedIndex] = display;

        UpdatePreview();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdatePreview()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _actions.Count) return;
        var a = _actions[_list.SelectedIndex];
        if (string.IsNullOrWhiteSpace(a.Command))
        {
            _preview.SetPreview("Consolas", 10f, Localization.T("action_err_no_command"));
            return;
        }
        string line = ManualContextActionService.ResolveCommandLine(a, new[] { SampleFile });
        _preview.SetPreview("Consolas", 10f, line);
    }

    // ---------------------------------------------------------------- panels

    /// <summary>
    /// A row of buttons that sizes each FlatButton to its own text. FlatButton keeps its
    /// 96x32 DefaultSize unless something calls GetRowSize, so inside a FlowLayoutPanel the
    /// text would otherwise be clipped; this also keeps every button on one baseline.
    /// </summary>
    private abstract class SizedButtonRow : FlowLayoutPanel, IThemed
    {
        protected SizedButtonRow()
        {
            FlowDirection = FlowDirection.LeftToRight;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0);
            Padding = new Padding(0);
            WrapContents = false;
        }

        /// <summary>Adds a button, sized to its text, with an 8px right gap.</summary>
        public void AddButton(FlatButton button)
        {
            button.Margin = new Padding(0, 0, 8, 0);
            button.Size = button.GetRowSize(DeviceDpi / 96f);
            button.FontChanged += (_, _) => button.Size = button.GetRowSize(DeviceDpi / 96f);
            Controls.Add(button);
        }

        public void AddButtons(params FlatButton[] buttons)
        {
            foreach (var b in buttons) AddButton(b);
        }

        public virtual void ApplyTheme(Palette palette)
        {
            BackColor = palette.Card;
            ForeColor = palette.Text;
            foreach (Control c in Controls) c.Invalidate();
            Invalidate();
        }
    }

    private sealed class ButtonRowPanel : SizedButtonRow
    {
    }

    private sealed class TemplateRowPanel : SizedButtonRow
    {
        public TemplateRowPanel()
        {
            WrapContents = true;   // templates have long labels; let them wrap on narrow windows
        }
    }

    /// <summary>
    /// A read-only block of help text that measures itself, so the row grows to fit the
    /// text at any width or DPI instead of clipping a fixed-height label.
    /// </summary>
    private sealed class HelpText : Control, IRowControl, IThemed
    {
        private const TextFormatFlags Flags =
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak |
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        private readonly string _text;
        private readonly string _familyName;
        private readonly float _points;
        private readonly DpiTextFontCache _fontCache = new();

        public HelpText(string text, bool monospace = false)
        {
            _text = text ?? "";
            _familyName = monospace ? "Consolas" : "Segoe UI";
            _points = monospace ? 9.5f : 10f;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            AccessibleRole = AccessibleRole.StaticText;
            ApplyTheme(Theme.Current);
        }

        private Font CurrentFont
        {
            get
            {
                int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
                return _fontCache.Get(_familyName, _points, dpi);
            }
        }

        public Size GetRowSize(float scale, int availableWidth)
        {
            int textWidth = Math.Max(1, availableWidth - (int)(4 * scale));
            int h = TextRenderer.MeasureText(_text, CurrentFont, new Size(textWidth, int.MaxValue), Flags).Height;
            return new Size(availableWidth, h + (int)(4 * scale));
        }

        protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Theme.Current.Card);

        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, _text, CurrentFont, ClientRectangle, Theme.Current.TextDim, Flags);
        }

        public void ApplyTheme(Palette palette)
        {
            BackColor = palette.Card;
            ForeColor = palette.TextDim;
            Invalidate();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            _fontCache.Invalidate();
            PerformLayout();
            Invalidate();
            Parent?.PerformLayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _fontCache.Dispose();
            base.Dispose(disposing);
        }
    }
}