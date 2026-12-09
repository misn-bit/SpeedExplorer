using System.Drawing;
using System.Windows.Forms;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// Geometry of the agent input row. The row is laid out by hand, so the invariants that used to
/// hold implicitly (no docking, no separate status row) are asserted here instead.
/// </summary>
public class ChatInputBarTests
{
    private static ChatInputBar BuildBar(int width)
    {
        var bar = new ChatInputBar { Width = width, Height = 40 };
        bar.CreateControl();
        bar.PerformLayout();
        return bar;
    }

    [Fact]
    public void Constructing_and_relaying_out_does_not_throw()
    {
        // Regression: the constructor assigns Height, which re-enters OnLayout before the child
        // controls existed, and the narrow-bar clamp asked Math.Clamp for min > max.
        using var bar = BuildBar(200);
        using var wide = BuildBar(1600);

        Assert.NotNull(bar.Box);
        Assert.NotNull(wide.Box);
    }

    [Fact]
    public void Everything_sits_in_one_row_that_is_thinner_than_the_old_two_row_bar()
    {
        using var bar = BuildBar(1200);

        // The old bar was 74px: a status row stacked above a Fill-docked prompt box.
        Assert.True(bar.Height <= 44, $"bar is {bar.Height}px tall");
        foreach (Control c in bar.Controls)
        {
            Assert.True(c.Top >= 0, $"{c.GetType().Name} starts above the bar");
            Assert.True(c.Bottom <= bar.Height, $"{c.GetType().Name} hangs below the bar");
        }
    }

    [Fact]
    public void Prompt_box_does_not_span_the_whole_bar()
    {
        using var bar = BuildBar(1200);

        Assert.True(bar.Box.Width < bar.Width, "prompt box should claim only part of the width");
        Assert.True(bar.Box.Right < bar.Width, "prompt box must leave room at the right edge");
    }

    [Fact]
    public void Status_and_clear_button_are_left_of_the_prompt_box()
    {
        using var bar = BuildBar(1200);

        Assert.True(bar.Status.Left < bar.Box.Left, "status text belongs left of the field");
        Assert.True(bar.Clear.Left < bar.Box.Left, "clear button belongs left of the field");
        Assert.True(bar.Clear.Left > bar.Status.Left, "clear button follows the status text");
        Assert.True(bar.Send.Left > bar.Box.Right - 1, "Send follows the field");
    }

    [Fact]
    public void Send_and_picker_sit_on_the_prompt_box_vertical_centre_line()
    {
        using var bar = BuildBar(1200);

        int boxCentre = bar.Box.Top + bar.Box.Height / 2;
        Assert.Equal(boxCentre, bar.Send.Top + bar.Send.Height / 2);
        Assert.Equal(boxCentre, bar.ModelPicker.Top + bar.ModelPicker.Height / 2);
    }

    [Fact]
    public void Model_picker_follows_the_send_button()
    {
        using var bar = BuildBar(1200);

        Assert.True(bar.ModelPicker.Left > bar.Send.Right, "picker sits right of Send");
        Assert.True(bar.ModelPicker.Right <= bar.Width, "picker stays inside the bar");
    }

    [Fact]
    public void No_two_items_overlap()
    {
        using var bar = BuildBar(900);
        Control[] items = { bar.Status, bar.Clear, bar.Box, bar.Send, bar.ModelPicker };

        for (int i = 0; i < items.Length; i++)
        for (int j = i + 1; j < items.Length; j++)
        {
            var a = items[i].Bounds;
            var b = items[j].Bounds;
            bool horizontalOverlap = a.Left < b.Right && b.Left < a.Right;
            Assert.False(horizontalOverlap, $"{items[i].GetType().Name} overlaps {items[j].GetType().Name}");
        }
    }
}