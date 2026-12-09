using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// The transcript turns paths an agent names into links. These tests cover the two properties the
/// feature depends on: the offsets have to point at the exact run they were found in, and nothing
/// that is not on disk may become a link.
/// </summary>
public class LlmMentionScannerTests : IDisposable
{
    private readonly string _root;

    public LlmMentionScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "se-mentions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "reports"));
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "hello");
        File.WriteAllText(Path.Combine(_root, "reports", "q3.pdf"), "pdf");
        File.WriteAllText(Path.Combine(_root, "photo.jpg"), "jpg");
        File.WriteAllText(Path.Combine(_root, "archive (2024).zip"), "zip");
        File.WriteAllText(Path.Combine(_root, "Makefile"), "all:");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private List<LlmMention> Find(string text) => LlmMentionScanner.Find(text, _root);

    private static string[] Targets(List<LlmMention> mentions) => mentions.Select(m => m.Target).ToArray();

    [Fact]
    public void Backticked_paths_become_links()
    {
        var mentions = Find("I wrote the summary to `reports/q3.pdf` and left `notes.txt` alone.");

        Assert.Equal(2, mentions.Count);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "reports", "q3.pdf")), mentions[0].Target);
        Assert.Equal(LlmMentionKind.File, mentions[0].Kind);
        Assert.Equal(LlmMentionKind.File, mentions[1].Kind);
    }

    [Fact]
    public void Folders_are_recognised_as_folders()
    {
        var mentions = Find("Everything lives in the `reports` folder.");

        Assert.Single(mentions);
        Assert.Equal(LlmMentionKind.Directory, mentions[0].Kind);
        Assert.True(mentions[0].IsDirectory);
    }

    [Fact]
    public void Offsets_point_at_the_run_they_were_found_in()
    {
        const string text = "Done: `reports/q3.pdf` is ready.";
        var mentions = Find(text);

        Assert.Single(mentions);
        Assert.Equal("reports/q3.pdf", text.Substring(mentions[0].Start, mentions[0].Length));
    }

    [Fact]
    public void Prose_punctuation_around_a_bare_path_is_not_part_of_the_link()
    {
        var mentions = Find("Renamed notes.txt, then reread notes.txt. Then stopped.");

        Assert.Equal(
            new[]
            {
                Path.GetFullPath(Path.Combine(_root, "notes.txt")),
                Path.GetFullPath(Path.Combine(_root, "notes.txt"))
            },
            Targets(mentions));
    }

    [Fact]
    public void A_name_with_a_space_is_reachable_only_in_backticks()
    {
        // A run never crosses whitespace, so a bare fragment of a spaced name is not a mention -
        // but the backticked form is, paren and all.
        var mentions = Find("Zipped archive (2024).zip, see the `archive (2024).zip` for details.");

        Assert.Single(mentions);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "archive (2024).zip")), mentions[0].Target);
    }

    [Fact]
    public void Paths_that_are_not_on_disk_stay_plain_text()
    {
        // The whole point of the existence check: no dead links, and no teaching the scanner about
        // version numbers or decimals.
        var mentions = Find("Bumped to v1.0, waited 3.14s, and read `missing/thing.txt`.");

        Assert.Empty(mentions);
    }

    [Fact]
    public void Code_fences_are_not_searched()
    {
        var mentions = Find("Try this:\n\n```\ncd reports\ncat notes.txt\n```\n\nThat is all.");

        Assert.Empty(mentions);
    }

    [Fact]
    public void An_unterminated_fence_swallows_the_rest_of_the_message()
    {
        var mentions = Find("Script:\n```powershell\nnotes.txt\n");

        Assert.Empty(mentions);
    }

    [Fact]
    public void Markdown_links_point_at_their_target()
    {
        var mentions = Find("Here is [the summary](reports/q3.pdf) and [docs](https://example.com).");

        Assert.Equal(2, mentions.Count);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "reports", "q3.pdf")), mentions[0].Target);
        Assert.Equal(LlmMentionKind.Url, mentions[1].Kind);
    }

    [Fact]
    public void An_inline_code_span_does_not_reach_across_a_line_break()
    {
        // A lone backtick at the end of a sentence must not swallow the message that follows.
        var mentions = Find("Use `notes.txt\nand then `reports` too.");

        Assert.Contains(mentions, m => m.Kind == LlmMentionKind.File);
        Assert.All(mentions, m => Assert.DoesNotContain("\n", m.Target));
    }

    [Fact]
    public void Windows_absolute_and_malformed_paths_resolve()
    {
        string absolute = Path.Combine(_root, "notes.txt");
        var mentions = Find($"See {absolute.Replace("\\", "\\\\")} and ./notes.txt and ~\\notes.txt");

        Assert.Equal(3, mentions.Count);
        Assert.All(mentions, m => Assert.Equal(absolute, m.Target));
    }

    [Fact]
    public void A_name_without_an_extension_links_when_it_is_marked_as_a_path()
    {
        // Backticks and link targets are the model saying "this is a path", so they are not shape
        // tested: Makefile and README would otherwise stay plain text however explicitly named.
        Assert.Single(Find("See `Makefile` please"));
        Assert.Single(Find("See [the build file](Makefile) please"));
        Assert.Single(Find("See ./Makefile please"));
    }

    [Fact]
    public void A_name_without_an_extension_stays_plain_text_when_it_is_bare_prose()
    {
        // The gate is about not underlining words, not about not knowing what the item is.
        Assert.Empty(Find("Read the Makefile and the README"));
        Assert.Single(Find("Read the `Makefile` and the README"));
    }

    [Fact]
    public void Backticks_do_not_rescue_a_path_that_is_not_there()
    {
        // Existence is still the only real gate, so marking things up changes nothing here.
        Assert.Empty(Find("Run `make build` with `-v`, then `TODO`."));
    }

    [Fact]
    public void The_limit_caps_the_number_of_links()
    {
        string text = string.Join(" ", Enumerable.Repeat("`notes.txt`", 20));

        Assert.Equal(5, LlmMentionScanner.Find(text, _root, limit: 5).Count);
    }

    [Fact]
    public void Clicks_resolve_to_the_span_under_the_character()
    {
        const string text = "Open `reports/q3.pdf` please";
        var mentions = Find(text);
        Assert.Single(mentions);

        Assert.True(LlmMentionScanner.TryFind(mentions, mentions[0].Start, out LlmMention head));
        Assert.Equal(mentions[0].Target, head.Target);
        Assert.True(LlmMentionScanner.TryFind(mentions, mentions[0].Start + mentions[0].Length - 1, out _));
        Assert.False(LlmMentionScanner.TryFind(mentions, 0, out _));
        Assert.False(LlmMentionScanner.TryFind(mentions, mentions[0].Start + mentions[0].Length, out _));
    }
}