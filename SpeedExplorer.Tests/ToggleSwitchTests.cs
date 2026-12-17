using System.Drawing;
using SpeedExplorer.Design;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// Toggle switches sit in settings rows, and SettingsGroup only resizes hosts that implement
/// IRowControl. Without it the switch kept its fixed 44x24 size and looked tiny on displays
/// above 100% scaling while everything around it grew.
/// </summary>
public class ToggleSwitchTests
{
    [Fact]
    public void Is_sized_through_the_row_control_path()
    {
        Assert.IsAssignableFrom<IRowControl>(new ToggleSwitch());
    }

    [Fact]
    public void Row_size_scales_with_dpi()
    {
        var toggle = new ToggleSwitch();

        Assert.Equal(new Size(44, 24), toggle.GetRowSize(1f, 500));
        Assert.Equal(new Size(66, 36), toggle.GetRowSize(1.5f, 500));
        Assert.Equal(new Size(88, 48), toggle.GetRowSize(2f, 500));
    }
}
