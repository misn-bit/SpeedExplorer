namespace SpeedExplorer.Tests;

public class BatchPresetSettingsTests
{
    [Fact]
    public void PresetVisibility_defaults_to_visible()
    {
        var settings = new AppSettings();

        Assert.True(settings.IsLlmBatchProcessingPresetVisible("Tag Image"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PresetVisibility_honours_saved_value(bool visible)
    {
        var settings = new AppSettings();
        settings.LlmBatchProcessingPresetVisibility["Tag Image"] = visible;

        Assert.Equal(visible, settings.IsLlmBatchProcessingPresetVisible("Tag Image"));
    }

    [Fact]
    public void PresetVisibility_is_case_insensitive()
    {
        var settings = new AppSettings();
        settings.LlmBatchProcessingPresetVisibility["tag image"] = false;

        Assert.False(settings.IsLlmBatchProcessingPresetVisible("Tag Image"));
    }
}
