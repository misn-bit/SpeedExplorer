using System.Collections.Generic;
using System.Windows.Forms;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// The chat-bar model picker: it lists several providers in one dropdown, so the group headers
/// must never end up as the selection, and picking a model must say which server it came from.
/// </summary>
public class LlmModelPickerComboTests
{
    private static LlmModelInfo Model(string id, bool loaded = false) => new() { Id = id, IsLoaded = loaded };

    /// <summary>
    /// ComboBox only raises selection events once it has a window handle, so the tests create
    /// one (the real control always does, being on a visible form).
    /// </summary>
    private static LlmModelPickerCombo NewPicker()
    {
        var picker = new LlmModelPickerCombo();
        picker.CreateControl();
        return picker;
    }

    private static (string, IReadOnlyList<LlmModelInfo>)[] SampleGroups() => new (string, IReadOnlyList<LlmModelInfo>)[]
    {
        (LlmProviders.LmStudio, new List<LlmModelInfo> { Model("qwen3-4b", loaded: true), Model("glm-4.7") }),
        (LlmProviders.LlamaCpp, new List<LlmModelInfo> { Model("llama-server-model") })
    };

    [Fact]
    public void Groups_are_listed_with_a_header_each_and_loaded_models_first_selected()
    {
        using var picker = NewPicker();
        picker.SetGroups(SampleGroups(), "glm-4.7");

        // 2 headers + 3 models
        Assert.Equal(5, picker.Items.Count);
        Assert.Equal("glm-4.7", picker.SelectedModelId);
    }

    [Fact]
    public void Picking_a_model_reports_the_id_and_its_provider()
    {
        using var picker = NewPicker();
        picker.RememberProviders(SampleGroups());
        picker.SetGroups(SampleGroups(), null);

        string? pickedId = null;
        string? pickedProvider = null;
        picker.ModelSelected += (id, provider) => { pickedId = id; pickedProvider = provider; };

        // Nothing is saved, so the loaded model (index 1) is preselected; pick from the other
        // provider's group to check both the event and the provider mapping.
        // Layout: 0 header, 1 qwen3-4b, 2 glm-4.7, 3 header, 4 llama-server-model.
        picker.SelectedIndex = 4;

        Assert.Equal("llama-server-model", pickedId);
        Assert.Equal(LlmProviders.LlamaCpp, pickedProvider);
        Assert.Equal("llama-server-model", picker.SelectedModelId);
    }

    [Fact]
    public void Group_headers_cannot_be_selected()
    {
        using var picker = NewPicker();
        picker.RememberProviders(SampleGroups());
        picker.SetGroups(SampleGroups(), "qwen3-4b");

        int fired = 0;
        picker.ModelSelected += (_, _) => fired++;

        picker.SelectedIndex = 0; // LM Studio header

        Assert.NotEqual(0, picker.SelectedIndex);
        Assert.Equal("qwen3-4b", picker.SelectedModelId);
        Assert.Equal(0, fired);
    }

    [Fact]
    public void Empty_providers_show_a_heading_and_leave_the_field_blank()
    {
        using var picker = NewPicker();
        picker.SetGroups(new (string, IReadOnlyList<LlmModelInfo>)[]
        {
            (LlmProviders.LmStudio, new List<LlmModelInfo>()),
            (LlmProviders.LlamaCpp, new List<LlmModelInfo>())
        }, "whatever");

        Assert.Equal(-1, picker.SelectedIndex);
        Assert.Null(picker.SelectedModelId);
    }
}