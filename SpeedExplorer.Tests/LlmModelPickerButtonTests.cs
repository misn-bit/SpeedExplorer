using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// The chat-bar model picker: it lists several providers in one menu, so the group headers must
/// never become the choice, a pick must say which server the model came from, and the menu must
/// always open with something in it (it is built before any network call).
/// </summary>
public class LlmModelPickerButtonTests
{
    private static LlmModelInfo Model(string id, bool loaded = false) => new() { Id = id, IsLoaded = loaded };

    private static (string, IReadOnlyList<LlmModelInfo>)[] SampleGroups() =>
        new (string, IReadOnlyList<LlmModelInfo>)[]
        {
            (LlmProviders.LmStudio, new List<LlmModelInfo> { Model("qwen3-4b", loaded: true), Model("glm-4.7") }),
            (LlmProviders.LlamaCpp, new List<LlmModelInfo> { Model("llama-server-model") })
        };

    [Fact]
    public void Groups_with_models_are_listed_and_empty_ones_dropped()
    {
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(new (string, IReadOnlyList<LlmModelInfo>)[]
        {
            (LlmProviders.LmStudio, SampleGroups()[0].Item2),
            (LlmProviders.LlamaCpp, new List<LlmModelInfo>())
        }, "glm-4.7");

        var group = Assert.Single(picker.NonEmptyGroups);
        Assert.Equal(LlmProviders.LmStudio, group.Provider);
        Assert.Equal(2, group.Count);
        Assert.Equal("glm-4.7", picker.SelectedModelId);
    }

    [Fact]
    public void Picking_a_model_reports_the_id_and_its_provider()
    {
        using var picker = new LlmModelPickerButton();
        picker.RememberProviders(SampleGroups());
        picker.SetGroups(SampleGroups(), null);

        // Nothing saved, so the loaded model is preselected; pick from the other server.
        Assert.Equal("qwen3-4b", picker.SelectedModelId);

        string? pickedId = null;
        string? pickedProvider = null;
        picker.ModelSelected += (id, provider) => { pickedId = id; pickedProvider = provider; };

        picker.Pick("llama-server-model");

        Assert.Equal("llama-server-model", pickedId);
        Assert.Equal(LlmProviders.LlamaCpp, pickedProvider);
        Assert.Equal("llama-server-model", picker.SelectedModelId);
        Assert.Equal(LlmProviders.LlamaCpp, picker.SelectedProvider);
    }

    [Fact]
    public void Picking_an_unknown_model_changes_nothing()
    {
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(SampleGroups(), "qwen3-4b");

        int fired = 0;
        picker.ModelSelected += (_, _) => fired++;
        picker.Pick("not-in-any-catalog");

        Assert.Equal(0, fired);
        Assert.Equal("qwen3-4b", picker.SelectedModelId);
    }

    [Fact]
    public void No_models_at_all_leaves_the_button_without_a_selection()
    {
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(SampleGroups(), "whatever");
        picker.SetGroups(new (string, IReadOnlyList<LlmModelInfo>)[]
        {
            (LlmProviders.LmStudio, new List<LlmModelInfo>()),
            (LlmProviders.LlamaCpp, new List<LlmModelInfo>())
        }, "whatever");

        Assert.Null(picker.SelectedModelId);
        Assert.Empty(picker.NonEmptyGroups);
    }

    [Fact]
    public void Menu_has_a_header_and_an_entry_per_model_of_every_group()
    {
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(SampleGroups(), "qwen3-4b");

        using var menu = picker.BuildModelMenu();

        // 2 headers, one separator between them, 3 models.
        Assert.Equal(6, menu.Items.Count);
        Assert.Single(menu.Items.OfType<ToolStripSeparator>());
        Assert.Equal(3, menu.Items.OfType<ToolStripMenuItem>().Count());
        Assert.Contains(menu.Items.OfType<ToolStripLabel>(), l => l.Text!.StartsWith(LlmProviders.LmStudio));
        Assert.Contains(menu.Items.OfType<ToolStripLabel>(), l => l.Text!.StartsWith(LlmProviders.LlamaCpp));
    }

    [Fact]
    public void Menu_marks_the_current_model_and_is_usable_with_no_models()
    {
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(SampleGroups(), "glm-4.7");

        using var menu = picker.BuildModelMenu();
        var current = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text!.EndsWith("glm-4.7"));
        Assert.True(current.Checked);
        Assert.False(menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text!.Contains("qwen3-4b")).Checked);

        using var empty = new LlmModelPickerButton();
        using var emptyMenu = empty.BuildModelMenu();
        Assert.NotEmpty(emptyMenu.Items); // never an empty popup
        Assert.Empty(emptyMenu.Items.OfType<ToolStripMenuItem>());
    }

    /// <summary>
    /// Regression guard for the popup vanishing: the menu used to be built inside a `using`, so
    /// it was disposed the moment Show returned and never appeared. Closing it here keeps the
    /// test from leaving an open menu on screen.
    /// </summary>
    [Fact]
    public void Opening_the_menu_leaves_an_alive_menu_behind()
    {
        using var form = new Form();
        using var picker = new LlmModelPickerButton();
        picker.SetGroups(SampleGroups(), null);
        form.Controls.Add(picker);
        form.Show();
        Application.DoEvents();

        // Closes the popup shortly after it opens, so the test never leaves it on screen and
        // never waits on a modal loop that nothing dismisses.
        using var closer = new System.Windows.Forms.Timer { Interval = 150 };
        closer.Tick += (_, _) =>
        {
            picker.CurrentMenu?.Close();
        };
        closer.Start();

        picker.PerformClick();

        Assert.NotNull(picker.CurrentMenu);
        Assert.False(picker.CurrentMenu!.IsDisposed);

        // Show(Control, Point) wants control-relative coordinates despite the parameter being
        // named screenLocation; screen coordinates sent the popup to a corner of the display.
        Assert.Equal(picker.PointToScreen(new Point(0, picker.Height + 1)), picker.CurrentMenu.Location);

        var deadline = Stopwatch.StartNew();
        while (picker.CurrentMenu.Visible && deadline.ElapsedMilliseconds < 3000)
            Application.DoEvents();

        Assert.False(picker.CurrentMenu.Visible);
        Assert.Equal(3, picker.CurrentMenu.Items.OfType<ToolStripMenuItem>().Count());
    }

    /// <summary>
    /// The picker reads each provider from that provider's own endpoint. Reading both from the
    /// active provider's url made one server answer for both headings: the same model twice, or a
    /// missing heading, depending on which provider Settings happened to have selected.
    /// </summary>
    [Theory]
    [InlineData("LM Studio", "llama.cpp", "http://localhost:8080/v1/chat/completions", "http://localhost:1234/v1/chat/completions")]
    [InlineData("llama.cpp", "llama.cpp", "http://localhost:8080/v1/chat/completions", "http://localhost:8080/v1/chat/completions")]
    [InlineData("llama.cpp", "LM Studio", "http://localhost:1234/v1/chat/completions", "http://localhost:8080/v1/chat/completions")]
    [InlineData("LM Studio", "LM Studio", "http://localhost:1234/v1/chat/completions", "http://localhost:1234/v1/chat/completions")]
    [InlineData("LM Studio", "llama.cpp", "http://192.168.1.5:4000/v1/chat/completions", "http://localhost:1234/v1/chat/completions")]
    public void Each_provider_is_probed_at_its_own_endpoint(
        string requested, string activeProvider, string activeUrl, string expected)
    {
        Assert.Equal(expected, LlmModelManager.GetEndpointForProvider(requested, activeProvider, activeUrl));
    }
}
