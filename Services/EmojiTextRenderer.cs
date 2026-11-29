using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Draws text with the selected font for ordinary characters and Segoe UI Emoji
/// for emoji grapheme clusters. TextRenderer is used for both runs because GDI+
/// DrawString does not reliably render Windows color emoji glyphs.
/// </summary>
internal static class EmojiTextRenderer
{
    private const TextFormatFlags MeasureFlags =
        TextFormatFlags.NoPadding |
        TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine;

    public static bool ContainsEmoji(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            if (IsEmojiTextElement(elements.GetTextElement()))
                return true;
        }

        return false;
    }

    public static void Draw(
        Graphics graphics,
        string text,
        Font textFont,
        Font emojiFont,
        Color color,
        Rectangle bounds,
        TextFormatFlags flags)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var runs = SplitByFont(text);
        int x = bounds.X;
        TextFormatFlags drawFlags = (flags & ~TextFormatFlags.EndEllipsis) |
                                   MeasureFlags |
                                   TextFormatFlags.PreserveGraphicsClipping;

        foreach (var run in runs)
        {
            Font font = run.UseEmojiFont ? emojiFont : textFont;
            int availableWidth = bounds.Right - x;
            if (availableWidth <= 0)
                break;

            int runWidth = TextRenderer.MeasureText(
                graphics,
                run.Text,
                font,
                Size.Empty,
                MeasureFlags).Width;

            bool needsEllipsis = runWidth > availableWidth;
            var runBounds = new Rectangle(x, bounds.Y, availableWidth, bounds.Height);
            TextRenderer.DrawText(
                graphics,
                run.Text,
                font,
                runBounds,
                color,
                needsEllipsis ? drawFlags | TextFormatFlags.EndEllipsis : drawFlags);

            if (needsEllipsis)
                break;

            x += runWidth;
        }
    }

    private static List<TextRun> SplitByFont(string text)
    {
        var runs = new List<TextRun>();
        var currentText = new StringBuilder();
        bool? currentUsesEmojiFont = null;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);

        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            bool useEmojiFont = IsEmojiTextElement(element);
            if (currentUsesEmojiFont.HasValue && currentUsesEmojiFont.Value != useEmojiFont)
            {
                runs.Add(new TextRun(currentText.ToString(), currentUsesEmojiFont.Value));
                currentText.Clear();
            }

            currentUsesEmojiFont = useEmojiFont;
            currentText.Append(element);
        }

        if (currentText.Length > 0 && currentUsesEmojiFont.HasValue)
            runs.Add(new TextRun(currentText.ToString(), currentUsesEmojiFont.Value));

        return runs;
    }

    private static bool IsEmojiTextElement(string textElement)
    {
        foreach (Rune rune in textElement.EnumerateRunes())
        {
            int value = rune.Value;
            if (value is >= 0x1F000 and <= 0x1FAFF
                or >= 0x2600 and <= 0x27FF
                or 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139
                or 0x3030 or 0x303D or 0x3297 or 0x3299
                or 0x20E3 or 0xFE0F or 0x200D)
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct TextRun(string Text, bool UseEmojiFont);
}
