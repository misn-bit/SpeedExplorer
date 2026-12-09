using System;
using System.Collections.Generic;
using System.IO;

namespace SpeedExplorer;

public enum LlmMentionKind
{
    File,
    Directory,
    Url
}

/// <summary>
/// A path or URL named in an agent message.
/// </summary>
/// <remarks>
/// <see cref="Start"/> and <see cref="Length"/> index into the message the scanner was given, so
/// the caller can style exactly the run it stands for. <see cref="Target"/> is absolute for
/// paths: the agent worked against the folder that was current when the run started, and by the
/// time the message is clicked the browser may be showing somewhere else entirely. Resolving at
/// click time would silently open a different file, or none.
/// </remarks>
public readonly record struct LlmMention(int Start, int Length, string Target, LlmMentionKind Kind)
{
    public bool IsDirectory => Kind == LlmMentionKind.Directory;
    public bool IsUrl => Kind == LlmMentionKind.Url;
}

/// <summary>
/// Finds the files and folders an agent message talks about, so the transcript can turn them into
/// links.
/// </summary>
/// <remarks>
/// Two filters decide what becomes a link, and they pull in opposite directions on purpose. The
/// shape test is deliberately loose - it only rejects things that cannot be a path - while
/// existence is strict: a candidate that does not resolve to something on disk is not returned at
/// all. That is what keeps the transcript free of dead links. It also means the agent naming a
/// file it just created gets a working link for free, and a stray "v1.0" or "3.14" stays plain
/// text without anyone having to teach it about version numbers.
///
/// The shape test applies only to bare tokens. Text in backticks or in a markdown link is the model
/// marking something as a path, so it is taken at its word and gated on existence alone - which is
/// what lets extension-less names like `Makefile` and `README` become links.
/// </remarks>
public static class LlmMentionScanner
{
    /// <summary>
    /// Cap on links per message. Statting a path costs about nothing, but a runaway message should
    /// not turn into several thousand of them.
    /// </summary>
    public const int DefaultLimit = 64;

    private const string LeadingTrim = "([{\"'";
    private const string TrailingTrim = ".,;:!?)]}\"'";

    public static List<LlmMention> Find(string text, string? baseDirectory, int limit = DefaultLimit)
    {
        var mentions = new List<LlmMention>();
        if (string.IsNullOrEmpty(text) || limit <= 0)
            return mentions;

        baseDirectory ??= "";
        var fenced = FencedRanges(text);
        int i = 0;

        while (i < text.Length && mentions.Count < limit)
        {
            int fencedEnd = EndOfFenceContaining(fenced, i);
            if (fencedEnd > i)
            {
                i = fencedEnd;
                continue;
            }

            char c = text[i];

            if (c == '`')
            {
                int closing = InlineCodeEnd(text, i);
                if (closing > i)
                {
                    AddCandidate(mentions, text, i + 1, closing - (i + 1), baseDirectory, limit, explicitMention: true);
                    i = closing + 1;
                    continue;
                }

                i++;
                continue;
            }

            if (c == '[' && TryReadMarkdownLink(text, i, out int linkEnd, out int targetStart, out int targetLength))
            {
                AddCandidate(mentions, text, targetStart, targetLength, baseDirectory, limit, explicitMention: true);
                i = linkEnd;
                continue;
            }

            if (IsTokenChar(c))
            {
                int end = i;
                while (end < text.Length && IsTokenChar(text[end]))
                    end++;

                if (TrimEdges(text, i, end, out int start, out int length))
                    AddCandidate(mentions, text, start, length, baseDirectory, limit, explicitMention: false);

                i = end;
                continue;
            }

            i++;
        }

        return mentions;
    }

    /// <summary>
    /// The mention covering a character index, for hit-testing a click.
    /// </summary>
    public static bool TryFind(IReadOnlyList<LlmMention> mentions, int charIndex, out LlmMention mention)
    {
        for (int i = 0; i < mentions.Count; i++)
        {
            if (charIndex >= mentions[i].Start && charIndex < mentions[i].Start + mentions[i].Length)
            {
                mention = mentions[i];
                return true;
            }
        }

        mention = default;
        return false;
    }

    /// <param name="explicitMention">
    /// Whether the text came from backticks or a markdown link rather than bare prose. Those are the
    /// model saying "this is a path", so they skip the shape test; a bare word still has to look like
    /// one. Existence decides either way.
    /// </param>
    private static void AddCandidate(
        List<LlmMention> mentions, string text, int candidateStart, int candidateLength, string baseDirectory, int limit,
        bool explicitMention)
    {
        if (candidateLength <= 0 || mentions.Count >= limit)
            return;

        string raw = text.Substring(candidateStart, candidateLength).Trim();
        if (raw.Length == 0)
            return;

        // The span covers the trimmed text, so that a mention wrapped in prose punctuation still
        // underlines just the path rather than the trailing period.
        int leading = raw.Length - raw.TrimStart().Length;
        int start = candidateStart + leading;
        int length = raw.Length;

        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            mentions.Add(new LlmMention(start, length, raw, LlmMentionKind.Url));
            return;
        }

        string resolved;
        try
        {
            resolved = LlmExecutor.ResolveAgentPath(raw, baseDirectory);
        }
        catch (Exception)
        {
            return; // Invalid path characters, a path over the length limit, and the like.
        }

        if (Directory.Exists(resolved))
        {
            // Folders are not shape-tested: they are usually named like ordinary words, and a
            // folder that exists is worth a link however plain its name looks.
            mentions.Add(new LlmMention(start, length, resolved, LlmMentionKind.Directory));
            return;
        }

        // Bare words are shape-tested, because a word that happens to be a file name is far more
        // likely to be a word than a mention, and underlining it would look like a bug. Backticks and
        // link targets are not prose, so `Makefile` and `README` link while a bare Makefile does not.
        if (!explicitMention && !LooksLikePath(raw))
            return;

        if (File.Exists(resolved))
            mentions.Add(new LlmMention(start, length, resolved, LlmMentionKind.File));
        // Otherwise: no mention. A path that is not there is not a link.
    }

    /// <summary>
    /// Loose shape test for files: separators, a drive or UNC root, or something ending in a
    /// plausible extension. Existence still does the real filtering, so erring towards "yes" here
    /// only costs a stat call.
    /// </summary>
    private static bool LooksLikePath(string token)
    {
        if (token.Length < 3)
            return false;

        if (token.Contains('/') || token.Contains('\\'))
            return true;

        if (token.StartsWith("~", StringComparison.Ordinal))
            return true;

        string rooted = token.StartsWith("./", StringComparison.Ordinal) || token.StartsWith(".\\", StringComparison.Ordinal)
            ? token.Substring(2)
            : token;

        if (rooted.Length > 2 && rooted[1] == ':' && char.IsLetter(rooted[0]))
            return true;

        string name = Path.GetFileName(rooted.TrimEnd('/', '\\'));
        int dot = name.LastIndexOf('.');
        int extensionLength = name.Length - dot - 1;
        return dot > 0 && extensionLength >= 2 && extensionLength <= 16 &&
               name.Length - dot - 1 == CountAlphanumeric(name, dot + 1);
    }

    private static int CountAlphanumeric(string text, int from)
    {
        int count = 0;
        for (int i = from; i < text.Length; i++)
        {
            if (!char.IsLetterOrDigit(text[i]))
                return -1;
            count++;
        }

        return count;
    }

    /// <summary>
    /// Strips prose punctuation from around a run of token characters. A closing bracket only goes
    /// when it has no partner inside the run, so "archive (2024).zip" keeps its paren.
    /// </summary>
    private static bool TrimEdges(string text, int start, int end, out int trimmedStart, out int trimmedLength)
    {
        trimmedStart = start;
        trimmedLength = 0;

        while (start < end && LeadingTrim.IndexOf(text[start]) >= 0)
            start++;

        while (end > start && TrailingTrim.IndexOf(text[end - 1]) >= 0)
            end--;

        while (end > start && text[end - 1] == ')' && CountChar(text, start, end, ')') > CountChar(text, start, end, '('))
            end--;

        if (end <= start)
            return false;

        trimmedStart = start;
        trimmedLength = end - start;
        return true;
    }

    private static int CountChar(string text, int start, int end, char c)
    {
        int count = 0;
        for (int i = start; i < end; i++)
        {
            if (text[i] == c)
                count++;
        }

        return count;
    }

    /// <summary>
    /// Everything that can be part of a path. Whitespace and a handful of punctuation marks are
    /// excluded, so a run never swallows surrounding prose; the rest is trimmed at the edges.
    /// </summary>
    private static bool IsTokenChar(char c) =>
        !char.IsWhiteSpace(c) && c != '"' && c != '\'' && c != '`' && c != '<' && c != '>' && c != '|' && c != '*';

    /// <summary>
    /// End of the closing backtick of an inline code span, or <c>-1</c>. Spans do not cross lines:
    /// a lone backtick at the end of a sentence must not swallow the rest of the message.
    /// </summary>
    private static int InlineCodeEnd(string text, int opening)
    {
        for (int i = opening + 1; i < text.Length; i++)
        {
            if (text[i] == '`')
                return i;
            if (text[i] == '\n')
                return -1;
        }

        return -1;
    }

    /// <summary>
    /// Reads <c>[label](target)</c> and reports the target, or the label when there is none, since
    /// a link with no target still has something worth underlining.
    /// </summary>
    private static bool TryReadMarkdownLink(string text, int opening, out int end, out int targetStart, out int targetLength)
    {
        end = 0;
        targetStart = 0;
        targetLength = 0;

        int labelEnd = text.IndexOf(']', opening + 1);
        if (labelEnd < 0 || labelEnd + 1 >= text.Length || text[labelEnd + 1] != '(')
            return false;

        int close = text.IndexOf(')', labelEnd + 2);
        if (close < 0)
            return false;

        int targetStartRaw = labelEnd + 2;
        int targetEnd = close;
        while (targetStartRaw < targetEnd && char.IsWhiteSpace(text[targetStartRaw]))
            targetStartRaw++;
        while (targetEnd > targetStartRaw && char.IsWhiteSpace(text[targetEnd - 1]))
            targetEnd--;

        if (targetEnd > targetStartRaw)
        {
            targetStart = targetStartRaw;
            targetLength = targetEnd - targetStartRaw;
            end = close + 1;
            return true;
        }

        // No usable target: fall back to the label.
        int labelStart = opening + 1;
        if (labelEnd <= labelStart)
            return false;

        targetStart = labelStart;
        targetLength = labelEnd - labelStart;
        end = close + 1;
        return true;
    }

    /// <summary>
    /// Ranges covered by fenced code blocks. Their contents are examples, not mentions, and an
    /// unterminated fence covers the rest of the message.
    /// </summary>
    private static List<(int Start, int End)> FencedRanges(string text)
    {
        var ranges = new List<(int, int)>();
        string? openFence = null;
        int openStart = -1;
        int index = 0;

        while (index < text.Length)
        {
            int lineEnd = text.IndexOf('\n', index);
            bool lastLine = lineEnd < 0;
            if (lastLine)
                lineEnd = text.Length;

            string line = text.Substring(index, lineEnd - index).TrimStart();
            if (openFence is null)
            {
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
                {
                    openFence = line.Substring(0, 3);
                    openStart = index;
                }
            }
            else if (line.StartsWith(openFence, StringComparison.Ordinal))
            {
                ranges.Add((openStart, lastLine ? text.Length : lineEnd + 1));
                openFence = null;
            }

            if (lastLine)
                break;

            index = lineEnd + 1;
        }

        if (openFence is not null)
            ranges.Add((openStart, text.Length));

        return ranges;
    }

    private static int EndOfFenceContaining(List<(int Start, int End)> ranges, int index)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            if (index >= ranges[i].Start && index < ranges[i].End)
                return ranges[i].End;
        }

        return index;
    }
}