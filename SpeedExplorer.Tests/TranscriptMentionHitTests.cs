using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// The transcript stores its links as character offsets and finds them with
/// <see cref="RichTextBox.GetCharIndexFromPosition"/>. Those two have to describe the same text,
/// including across the blank lines the transcript puts between messages - if the control's idea of
/// a character position and the offsets recorded while appending ever disagree, every click lands
/// on the wrong file. Nothing else in the feature would notice.
/// </summary>
public class TranscriptMentionHitTests : IDisposable
{
    private readonly string _root;
    private readonly RichTextBox _box;

    public TranscriptMentionHitTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "se-transcript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "hello");
        File.WriteAllText(Path.Combine(_root, "photo.jpg"), "jpg");

        _box = new RichTextBox
        {
            ReadOnly = true,
            Font = new Font("Segoe UI", 10),
            BackColor = Color.FromArgb(30, 30, 30)
        };
        _box.CreateControl(); // Handle creation: the box has to measure text to map positions.
    }

    public void Dispose()
    {
        _box.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>Mirrors what <c>LlmChatPanel.AppendMessage</c> does, role prefix included.</summary>
    private List<LlmMention> Append(string role, string body)
    {
        _box.SelectionStart = _box.TextLength;
        _box.SelectionLength = 0;
        _box.SelectionColor = Color.LightGreen;
        _box.SelectionFont = new Font(_box.Font, FontStyle.Bold);
        _box.AppendText($"{role}: ");

        int bodyStart = _box.TextLength;
        _box.SelectionColor = Color.LightGray;
        _box.SelectionFont = _box.Font;
        _box.AppendText(body);

        var mentions = LlmMentionScanner.Find(body, _root)
            .Select(m => m with { Start = m.Start + bodyStart })
            .ToList();

        using var linkFont = new Font(_box.Font, FontStyle.Underline);
        foreach (var mention in mentions)
        {
            _box.SelectionStart = mention.Start;
            _box.SelectionLength = mention.Length;
            _box.SelectionColor = Color.FromArgb(140, 210, 140);
            _box.SelectionFont = linkFont;
        }

        _box.SelectionStart = _box.TextLength;
        _box.SelectionLength = 0;
        _box.AppendText("\n\n");
        return mentions;
    }

    private LlmMention MentionAt(int charIndex)
    {
        Point position = _box.GetPositionFromCharIndex(charIndex);
        Assert.NotEqual(-1, position.Y);

        int mapped = _box.GetCharIndexFromPosition(position);
        Assert.True(
            LlmMentionScanner.TryFind(AppendedMentions, mapped, out LlmMention mention),
            $"character {charIndex} mapped to {mapped}, which is inside no mention");

        return mention;
    }

    private List<LlmMention> AppendedMentions { get; set; } = new();

    [Fact]
    public void Click_offsets_survive_the_round_trip_through_the_control()
    {
        AppendedMentions = Append("Agent", "Wrote `notes.txt` and copied `photo.jpg` next to it.");

        Assert.Equal(2, AppendedMentions.Count);

        foreach (var mention in AppendedMentions)
        {
            // First and last character of the run have to resolve back to that same mention.
            Assert.Equal(mention.Target, MentionAt(mention.Start).Target);
            Assert.Equal(mention.Target, MentionAt(mention.Start + mention.Length - 1).Target);
        }
    }

    [Fact]
    public void Offsets_stay_correct_across_the_blank_lines_between_messages()
    {
        Append("You", "Do the thing.");
        AppendedMentions = Append("Agent", "First line `notes.txt`.\nSecond line, then `photo.jpg`.\n\nAll done.");

        Assert.Equal(2, AppendedMentions.Count);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "notes.txt")),
            MentionAt(AppendedMentions[0].Start + 3).Target);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "photo.jpg")),
            MentionAt(AppendedMentions[1].Start + 3).Target);
    }

    [Fact]
    public void Characters_outside_a_mention_are_not_a_link()
    {
        AppendedMentions = Append("Agent", "Nothing to point at here.");

        Assert.Empty(AppendedMentions);
    }

    [Fact]
    public void A_link_added_after_another_does_not_move_the_earlier_one()
    {
        AppendedMentions = Append("Agent", "Started with `notes.txt`.");
        var first = AppendedMentions[0];

        AppendedMentions.AddRange(Append("Agent", "Ended with `photo.jpg`."));
        var second = AppendedMentions[^1];

        Assert.Equal(first.Start, MentionAt(first.Start).Start);
        Assert.Equal(first.Target, MentionAt(first.Start + 1).Target);
        Assert.True(second.Start > first.Start);
        Assert.Equal(second.Target, MentionAt(second.Start + 1).Target);
    }
}