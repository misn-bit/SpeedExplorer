using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class LlmChatPanel
{
    /// <summary>
    /// Plain click: go to the folder the mention lives in.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Action<string>? OpenMentionFolder { get; set; }

    /// <summary>
    /// Ctrl+click: open the file itself, with the browser's usual routing.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Action<string>? OpenMentionFile { get; set; }

    private readonly List<LlmMention> _transcriptMentions = new();
    private ToolTip? _mentionToolTip;
    private string _mentionToolTipText = "";

    /// <summary>
    /// Records and styles the links in a message just appended. Offsets in the scanner's output are
    /// relative to the message, so they are shifted here by where the body landed in the box.
    /// </summary>
    private IReadOnlyList<LlmMention> AppendMentions(string body, int bodyStart)
    {
        var mentions = LlmMentionScanner.Find(body, GetCurrentDirectory?.Invoke());
        if (mentions.Count == 0)
            return mentions;

        // One font for every link: SelectionFont copies it into the document, so it does not need
        // to outlive the styling pass.
        using var linkFont = new Font(_historyBox.Font, FontStyle.Underline);
        foreach (var mention in mentions)
        {
            _transcriptMentions.Add(mention with { Start = mention.Start + bodyStart });

            _historyBox.SelectionStart = bodyStart + mention.Start;
            _historyBox.SelectionLength = mention.Length;
            _historyBox.SelectionColor = MentionColor(mention);
            _historyBox.SelectionFont = linkFont;
        }

        return mentions;
    }

    private Color MentionColor(LlmMention mention)
    {
        var theme = _theme;
        if (theme.IsDark)
            return mention.Kind == LlmMentionKind.Directory
                ? Color.FromArgb(120, 190, 255)
                : Color.FromArgb(140, 210, 140);

        return mention.Kind == LlmMentionKind.Directory
            ? theme.Accent
            : Color.FromArgb(0, 130, 70);
    }

    private void WireHistoryMouse()
    {
        _historyBox.MouseDown += History_MouseDown;
        _historyBox.MouseMove += History_MouseMove;
        _historyBox.MouseLeave += (_, _) => _historyBox.Cursor = Cursors.IBeam;

        // The tooltip is the only place the click behaviour can be explained: nothing about a link
        // is visible until someone hovers one, and Ctrl+click is invisible by nature.
        _mentionToolTip = new ToolTip { InitialDelay = 600, ReshowDelay = 100, AutoPopDelay = 4000 };
        _mentionToolTip.SetToolTip(_historyBox, Localization.T("ai_mention_hint"));
    }

    private void History_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
            return;

        // The click is not consumed: placing the caret and dragging to select still work, so a
        // mention can still be copied out of the transcript.
        if (MentionAt(e.Location) is not { } mention)
            return;

        bool openFile = (ModifierKeys & (Keys.Control | Keys.Shift)) != 0;
        ActivateMention(mention, openFile);
    }

    private void History_MouseMove(object? sender, MouseEventArgs e)
    {
        if (_historyBox.IsDisposed)
            return;

        var mention = MentionAt(e.Location);
        _historyBox.Cursor = mention is not null ? Cursors.Hand : Cursors.IBeam;

        // The tooltip answers the question the underline raises: where does this actually point?
        // Only written when it changes, because replacing the text restarts its delay and the
        // pointer crosses between mentions and prose constantly.
        string tip = mention is { IsUrl: false } matched ? matched.Target : Localization.T("ai_mention_hint");
        if (_mentionToolTip is not null && tip != _mentionToolTipText)
        {
            _mentionToolTipText = tip;
            _mentionToolTip.SetToolTip(_historyBox, tip);
        }
    }

    private LlmMention? MentionAt(Point location)
    {
        if (_transcriptMentions.Count == 0)
            return null;

        int charIndex;
        try
        {
            charIndex = _historyBox.GetCharIndexFromPosition(location);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // A position past the end of the text, which happens on a resize.
        }

        if (charIndex < 0 || !LlmMentionScanner.TryFind(_transcriptMentions, charIndex, out LlmMention mention))
            return null;

        return mention;
    }

    private void ActivateMention(LlmMention mention, bool openFile)
    {
        if (mention.IsUrl)
        {
            try
            {
                Process.Start(new ProcessStartInfo(mention.Target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus(TruncateStatus(ex.Message), Color.Orange);
            }

            return;
        }

        // A mention can go stale between being rendered and being clicked: the agent may have moved
        // the file, or the folder may have been deleted since.
        bool exists = mention.IsDirectory ? Directory.Exists(mention.Target) : File.Exists(mention.Target);
        if (!exists)
        {
            SetStatus($"Not found: {Path.GetFileName(mention.Target)}", Color.Goldenrod);
            return;
        }

        if (openFile && !mention.IsDirectory)
        {
            OpenMentionFile?.Invoke(mention.Target);
            return;
        }

        // A plain click goes to the folder and never to the file. It is the one action here that
        // cannot open something the user did not mean to open.
        string folder = mention.IsDirectory
            ? mention.Target
            : Path.GetDirectoryName(mention.Target) ?? mention.Target;

        OpenMentionFolder?.Invoke(folder);
    }
}