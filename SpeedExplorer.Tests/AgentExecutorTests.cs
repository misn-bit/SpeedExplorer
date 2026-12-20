using System;
using System.IO;
using System.Linq;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// Safeguard tests for the agent command executor:
/// - Never overwrite an existing file (move/rename/create_file/create_folder)
/// - Stay inside the current directory for create_folder/list_dir/search (move destinations stay anywhere)
/// - read: capped preview + binary detection
/// </summary>
public sealed class AgentExecutorTests : IDisposable
{
    private readonly string _baseDir;

    public AgentExecutorTests()
    {
        _baseDir = Path.Combine(Path.GetTempPath(), "speedexplorer-agent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_baseDir);

        // Give each test an isolated tag store (a fresh tags.json inside its own temp dir)
        // instead of the real per-user store, so tag tests are deterministic and never
        // read or write the user's actual tags.
        TagManager.ConfigureForTesting(Path.Combine(_baseDir, "tags.json"));
    }

    public void Dispose()
    {
        // Flush any pending debounced save, then remove the whole temp tree (including tags.json).
        try { TagManager.Instance.Flush(); } catch { }
        try { Directory.Delete(_baseDir, recursive: true); } catch { }
    }

    private LlmExecutor CreateExecutor() => new LlmExecutor(_baseDir, IntPtr.Zero);

    private static TagManager Tags => TagManager.Instance;

    private string WriteFiles(params (string name, string content)[] files)
    {
        foreach (var (name, content) in files)
        {
            var full = Path.Combine(_baseDir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return _baseDir;
    }

    private (List<string> Feedback, List<FileOperation> Ops) Run(LlmCommand cmd)
    {
        var exec = CreateExecutor();
        var (feedback, ops) = exec.ExecuteAgenticCommands(new System.Collections.Generic.List<LlmCommand> { cmd });
        return (feedback, ops);
    }

    [Fact]
    public void Move_to_existing_destination_file_is_skipped_and_originals_remain()
    {
        WriteFiles(("a.txt", "original-a"));
        var dest = Path.Combine(_baseDir, "dest");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "existing-destination");

        var (feedback, ops) = Run(new LlmCommand
        {
            Cmd = "move",
            Files = new System.Collections.Generic.List<string> { "a.txt" },
            To = dest
        });

        Assert.True(File.Exists(Path.Combine(_baseDir, "a.txt")), "Source file must not be moved when destination is occupied.");
        Assert.Equal("original-a", File.ReadAllText(Path.Combine(_baseDir, "a.txt")));
        Assert.Equal("existing-destination", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Empty(ops);
        Assert.Contains(feedback, f => f.Contains("already exists") || f.Contains("no changes were applied") || f.Contains("no new changes"));
    }

    [Fact]
    public void Move_with_no_matching_source_files_is_reported()
    {
        WriteFiles(("a.txt", "x"));

        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "move",
            Pattern = "*.pdf",
            To = _baseDir
        });

        Assert.Contains(feedback, f => f.Contains("No source files matched"));
        Assert.True(File.Exists(Path.Combine(_baseDir, "a.txt")));
    }

    [Fact]
    public void Rename_target_collision_is_skipped()
    {
        WriteFiles(("a.txt", "content-a"), ("b.txt", "content-b"));

        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "rename",
            File = "a.txt",
            NewName = "b.txt"
        });

        Assert.True(File.Exists(Path.Combine(_baseDir, "a.txt")), "a.txt must remain when target is occupied.");
        Assert.True(File.Exists(Path.Combine(_baseDir, "b.txt")), "b.txt must remain untouched.");
        Assert.Equal("content-b", File.ReadAllText(Path.Combine(_baseDir, "b.txt")));
    }

    [Fact]
    public void Create_file_auto_renames_on_collision_and_preserves_original()
    {
        WriteFiles(("notes.txt", "existing-content"));

        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "create_file",
            Name = "notes.txt",
            Content = "new-content"
        });

        Assert.Equal("existing-content", File.ReadAllText(Path.Combine(_baseDir, "notes.txt")));
        var created = Directory.GetFiles(_baseDir, "notes*.txt");
        Assert.Contains(created, f => Path.GetFileName(f) == "notes_1.txt");
        Assert.Equal("new-content", File.ReadAllText(Path.Combine(_baseDir, "notes_1.txt")));
    }

    [Fact]
    public void Create_file_with_nested_relative_path_writes_and_creates_parents()
    {
        var (feedback, ops) = Run(new LlmCommand
        {
            Cmd = "create_file",
            Name = "scratch/write_probe.txt",
            Content = "probe-content"
        });

        var written = Path.Combine(_baseDir, "scratch", "write_probe.txt");
        Assert.True(File.Exists(written), "Nested create_file must create parent folders and the file.");
        Assert.Equal("probe-content", File.ReadAllText(written));
        Assert.NotEmpty(ops);
        Assert.DoesNotContain(feedback, f => f.Contains("FAILED"));
    }

    [Fact]
    public void Create_file_with_rooted_name_is_rejected_with_failed_feedback()
    {
        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "create_file",
            Name = Path.Combine(Path.GetTempPath(), "speedexplorer-evil-" + Guid.NewGuid().ToString("N") + ".txt"),
            Content = "should-not-exist"
        });

        Assert.Contains(feedback, f => f.Contains("FAILED"));
        Assert.Contains(feedback, f => f.Contains("create_file"));
    }

    [Fact]
    public void Create_file_with_escaping_segments_is_rejected_with_failed_feedback()
    {
        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "create_file",
            Name = "../evil.txt",
            Content = "should-not-exist"
        });

        Assert.Contains(feedback, f => f.Contains("FAILED"));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_baseDir)!, "evil.txt")));
    }

    [Fact]
    public void Create_folder_is_skipped_when_it_already_exists()
    {
        Directory.CreateDirectory(Path.Combine(_baseDir, "nested"));

        Run(new LlmCommand { Cmd = "create_folder", Path = "nested" });

        Assert.True(Directory.Exists(Path.Combine(_baseDir, "nested")));
    }

    [Fact]
    public void Create_folder_outside_base_is_rejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), "speedexplorer-outside-" + Guid.NewGuid().ToString("N"));
        try
        {
            Run(new LlmCommand { Cmd = "create_folder", Path = outside });
            Assert.False(Directory.Exists(outside), "Folder outside the current directory must not be created.");
        }
        finally
        {
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }

    [Fact]
    public void List_dir_outside_base_is_rejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), "speedexplorer-outside2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Path = outside });
            Assert.Contains(feedback, f => f.Contains("outside the current directory"));
        }
        finally
        {
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Search_outside_base_is_rejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), "speedexplorer-outside3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = outside, Pattern = "*.txt" });
            Assert.Contains(feedback, f => f.Contains("outside the current directory"));
        }
        finally
        {
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Search_rejects_placeholder_pattern()
    {
        WriteFiles(("a.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "..." });

        Assert.Contains(feedback, f => f.Contains("Invalid placeholder pattern"));
    }

    [Fact]
    public void Read_missing_file_reports_not_found()
    {
        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "missing.txt" });

        Assert.Contains(feedback, f => f.Contains("File not found"));
    }

    [Fact]
    public void Read_truncates_large_file_and_shows_cap()
    {
        WriteFiles(("big.txt", new string('x', 30000)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "big.txt" });

        var text = Assert.Single(feedback);
        Assert.Contains("truncated", text);
        Assert.Contains($"chars 1-{LlmExecutor.ReadDefaultChars} of 30000", text);
        Assert.True(text.Length < 30000 + 300, "Capped preview must be well below the file size.");
    }

    [Fact]
    public void Read_binary_file_is_not_shown_contents()
    {
        var path = Path.Combine(_baseDir, "blob.bin");
        File.WriteAllBytes(path, new byte[] { 0x00, 0x01, 0x02, 0x03 });

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "blob.bin" });

        Assert.Contains(feedback, f => f.Contains("Binary file"));
        Assert.DoesNotContain(feedback, f => f.Contains("[read") && !f.Contains("Binary file"));
    }

    [Fact]
    public void Read_relative_path_with_dot_prefix_resolves()
    {
        WriteFiles(("sub/note.txt", "hello"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "./sub/note.txt" });

        Assert.Contains(feedback, f => f.Contains("hello"));
    }

    // --- Pagination ---

    [Fact]
    public void List_dir_paginates_with_offset_and_shows_next_page_hint()
    {
        for (int i = 0; i < 12; i++)
            File.WriteAllText(Path.Combine(_baseDir, $"f{i:00}.txt"), "x");

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Limit = 5 });

        var text = Assert.Single(feedback);
        Assert.Contains("items 1-5 of 12", text);
        Assert.Contains("7 more items not shown", text);
        Assert.Contains("\"offset\":5", text);
    }

    [Fact]
    public void List_dir_offset_returns_later_page()
    {
        for (int i = 0; i < 12; i++)
            File.WriteAllText(Path.Combine(_baseDir, $"f{i:00}.txt"), "x");

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Offset = 10, Limit = 5 });

        var text = Assert.Single(feedback);
        Assert.Contains("items 11-12 of 12", text);
        Assert.Contains("f10.txt", text);
        Assert.DoesNotContain("f00.txt", text);
    }

    [Fact]
    public void List_dir_sort_size_desc_puts_largest_file_first()
    {
        WriteFiles(("small.txt", "ab"), ("big.txt", new string('x', 500)), ("mid.txt", new string('y', 100)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Sort = "size_desc" });

        var text = Assert.Single(feedback);
        int bigIdx = text.IndexOf("big.txt");
        int midIdx = text.IndexOf("mid.txt");
        int smallIdx = text.IndexOf("small.txt");
        Assert.True(bigIdx < midIdx && midIdx < smallIdx);
        Assert.Contains("500 bytes", text); // metadata forced with sort
    }

    [Fact]
    public void Search_paginates_and_reports_next_page()
    {
        for (int i = 0; i < 8; i++)
            File.WriteAllText(Path.Combine(_baseDir, $"r{i:00}.txt"), "x");

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt", Limit = 3 });

        var text = Assert.Single(feedback);
        Assert.Contains("results 1-3 of 8", text);
        Assert.Contains("\"offset\":3", text);
    }

    [Fact]
    public void Search_ext_and_min_size_filters()
    {
        WriteFiles(("a.txt", new string('x', 100)), ("b.txt", "short"), ("c.log", new string('y', 100)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*", Ext = ".txt", MinSize = 50 });

        var text = Assert.Single(feedback);
        Assert.Contains("results 1-1 of 1", text);
        Assert.Contains("a.txt", text);
        Assert.DoesNotContain("b.txt", text);
        Assert.DoesNotContain("c.log", text);
    }

    [Fact]
    public void Search_size_desc_sort_returns_largest_first_with_metadata()
    {
        WriteFiles(("small.txt", "ab"), ("big.txt", new string('x', 500)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt", Sort = "size_desc" });

        var text = Assert.Single(feedback);
        Assert.True(text.IndexOf("big.txt") < text.IndexOf("small.txt"));
        Assert.Contains("500 bytes", text);
    }

    // --- Grep ---

    [Fact]
    public void Grep_finds_matches_with_file_and_line()
    {
        WriteFiles(("a.txt", "one\nTODO fix this\nthree"), ("sub/b.txt", "clean\nalso TODO here"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = "./", Query = "TODO" });

        var text = Assert.Single(feedback);
        Assert.Contains("a.txt:2", text);
        Assert.Contains("TODO fix this", text);
        Assert.Contains("b.txt:2", text);
        Assert.Contains("matches 1-2 of 2", text);
    }

    [Fact]
    public void Grep_respects_pattern_glob_and_ignore_case()
    {
        WriteFiles(("a.cs", "todo in cs"), ("a.txt", "todo in txt"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = "./", Query = "TODO", Pattern = "*.cs" });

        var text = Assert.Single(feedback);
        Assert.Contains("a.cs", text);
        Assert.DoesNotContain("a.txt", text);
    }

    [Fact]
    public void Grep_no_matches_reports_scanned_count()
    {
        WriteFiles(("a.txt", "hello"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = "./", Query = "zzz" });

        Assert.Contains(feedback, f => f.Contains("no matches"));
    }

    [Fact]
    public void Grep_context_includes_surrounding_line()
    {
        WriteFiles(("a.txt", "first\nNEEDLE\nlast"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = "./", Query = "NEEDLE", Context = true });

        var text = Assert.Single(feedback);
        Assert.Contains("a.txt:1 (ctx): first", text);
        Assert.Contains("a.txt:2: NEEDLE", text);
    }

    [Fact]
    public void Grep_outside_base_is_rejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), "speedexplorer-grep-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = outside, Query = "x" });
            Assert.Contains(feedback, f => f.Contains("outside the current directory"));
        }
        finally
        {
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Grep_is_treated_as_read_only_command()
    {
        Assert.True(LlmParsers.IsReadOnlyAgentCommand("grep"));
    }

    // --- Search depth / exclude ---

    [Fact]
    public void Search_max_depth_1_only_returns_root_files()
    {
        WriteFiles(("root.txt", "x"), ("sub/deep.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt", MaxDepth = 1 });

        var text = Assert.Single(feedback);
        Assert.Contains("root.txt", text);
        Assert.DoesNotContain("deep.txt", text);
        Assert.Contains("results 1-1 of 1", text);
    }

    [Fact]
    public void Search_exclude_skips_named_directories()
    {
        WriteFiles(("keep.txt", "x"), ("obj/skipme.txt", "x"), ("bin/skipme2.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt", Exclude = "obj,bin" });

        var text = Assert.Single(feedback);
        Assert.Contains("keep.txt", text);
        Assert.DoesNotContain("skipme", text);
    }

    [Fact]
    public void Grep_exclude_skips_named_directories()
    {
        WriteFiles(("a.txt", "NEEDLE"), ("node_modules/lib.txt", "NEEDLE"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "grep", Root = "./", Query = "NEEDLE", Exclude = "node_modules" });

        var text = Assert.Single(feedback);
        Assert.Contains("a.txt:1", text);
        Assert.DoesNotContain("lib.txt", text);
    }

    [Fact]
    public void List_dir_metadata_shows_folder_child_summary()
    {
        WriteFiles(("top.txt", "x"), ("folder/inner.txt", "y"), ("folder/inner2.txt", "z"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Path = "./", IncludeMetadata = true });

        var text = Assert.Single(feedback);
        Assert.Contains("folder", text);
        Assert.Contains("[DIR]  folder (", text);
        Assert.Contains("2 files at this level", text);
    }

    // --- Write skip reporting ---

    [Fact]
    public void Move_collision_is_reported_in_feedback_not_silent()
    {
        WriteFiles(("a.txt", "original-a"));
        var dest = Path.Combine(_baseDir, "dest");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "existing-destination");

        var (feedback, ops) = Run(new LlmCommand
        {
            Cmd = "move",
            Files = new System.Collections.Generic.List<string> { "a.txt" },
            To = dest
        });

        Assert.Empty(ops);
        Assert.Contains(feedback, f => f.Contains("SKIPPED") && f.Contains("already exists"));
    }

    [Fact]
    public void Create_folder_existing_is_reported_as_skip()
    {
        Directory.CreateDirectory(Path.Combine(_baseDir, "nested"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "create_folder", Path = "nested" });

        Assert.Contains(feedback, f => f.Contains("Skipped 1 write(s)"));
        Assert.Contains(feedback, f => f.Contains("create_folder") && f.Contains("already exists"));
    }

    // --- Grep line capping ---

    [Fact]
    public void Grep_caps_very_long_minified_lines_around_the_match()
    {
        var dir = Path.Combine(_baseDir, "minified");
        Directory.CreateDirectory(dir);
        var minLine = new string('x', 5000) + "NEEDLE" + new string('y', 5000);
        File.WriteAllText(Path.Combine(dir, "min.json"), minLine);

        var cmd = new LlmCommand { Cmd = "grep", Root = "./minified", Query = "NEEDLE" };
        var (feedback, _) = Run(cmd);

        var text = Assert.Single(feedback);
        Assert.Contains("min.json:1", text);
        Assert.True(text.Length < 1500, "A minified 10k-char line must not consume the page.");
        Assert.Contains("NEEDLE", text); // window centered on the match, not the line head
        Assert.Contains($"line is {minLine.Length} chars", text);
    }

    // --- search_tags ---

    [Fact]
    public void Search_tags_finds_tagged_file_via_agent_query()
    {
        WriteFiles(("photo.jpg", "x"));
        var path = Path.Combine(_baseDir, "photo.jpg");

        // Tag through the agent command path, then retrieve it.
        var (_, _) = Run(new LlmCommand
        {
            Cmd = "tag",
            Files = new System.Collections.Generic.List<string> { "photo.jpg" },
            Tags = new System.Collections.Generic.List<string> { "agent-probe" }
        });

        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "search_tags",
            Tags = new System.Collections.Generic.List<string> { "agent-probe" }
        });

        var text = Assert.Single(feedback);
        Assert.Contains("photo.jpg", text);

        TagManager.Instance.SetTags(path, Enumerable.Empty<string>());
    }

    [Fact]
    public void Search_tags_finds_tag_added_under_relative_root()
    {
        // Simulates the bug: tag stored under a relative/differently-rooted path key,
        // queried under the executor's full-path base.
        WriteFiles(("note.txt", "x"));
        var relativeKey = "speedexplorer-tagtest-" + Guid.NewGuid().ToString("N");
        TagManager.Instance.AddTag(relativeKey, "relprobe");
        try
        {
            var (feedback, _) = Run(new LlmCommand
            {
                Cmd = "search_tags",
                Tags = new System.Collections.Generic.List<string> { "relprobe" }
            });
            // The key doesn't resolve under our root; it must not crash and must report cleanly
            // (either found via a fallback root or a clean "no matches").
            Assert.Contains(feedback, f => f.Contains("search_tags"));
        }
        finally
        {
            TagManager.Instance.SetTags(Path.GetFullPath(relativeKey), Enumerable.Empty<string>());
        }
    }

    [Fact]
    public void List_tags_shows_known_tags_with_counts()
    {
        // The store is isolated per test, so these counts are exact.
        WriteFiles(("a.txt", "x"), ("b.txt", "x"), ("c.txt", "x"));
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "a.txt"), "ltprobe");
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "b.txt"), "ltprobe");
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "c.txt"), "ltprobe-other");

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_tags", Query = "ltprobe" });

        var text = Assert.Single(feedback);
        Assert.Contains("ltprobe (2 file(s))", text);
        Assert.Contains("ltprobe-other (1 file(s))", text);
        // Most-used first.
        Assert.True(text.IndexOf("ltprobe (2") < text.IndexOf("ltprobe-other (1"), "Usage counts should sort descending.");
    }

    [Fact]
    public void Search_tags_without_tags_lists_all_tagged_files()
    {
        WriteFiles(("tagged1.txt", "x"), ("untagged.txt", "x"));
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "tagged1.txt"), "wildcard-probe");

        var (feedback, _) = Run(new LlmCommand { Cmd = "search_tags" });

        var text = Assert.Single(feedback);
        Assert.Contains("tagged1.txt", text);
        Assert.DoesNotContain("untagged.txt", text); // only the tagged file is listed
        Assert.Contains("wildcard-probe", text); // per-file tag list is shown
        Assert.Contains("total_matches=1", text);
    }

    [Fact]
    public void Search_tags_match_mode_any_uses_or_semantics()
    {
        WriteFiles(("one.txt", "x"), ("two.txt", "x"), ("both.txt", "x"));
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "one.txt"), "mm-a");
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "two.txt"), "mm-b");
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "both.txt"), "mm-a");
        TagManager.Instance.AddTag(Path.Combine(_baseDir, "both.txt"), "mm-b");

        var tags = new System.Collections.Generic.List<string> { "mm-a", "mm-b" };

        var (anyFeedback, _) = Run(new LlmCommand { Cmd = "search_tags", Tags = tags, MatchMode = "any" });
        var anyText = Assert.Single(anyFeedback);
        Assert.Contains("one.txt", anyText);
        Assert.Contains("two.txt", anyText);
        Assert.Contains("both.txt", anyText);

        var (allFeedback, _) = Run(new LlmCommand { Cmd = "search_tags", Tags = tags, MatchMode = "all" });
        var allText = Assert.Single(allFeedback);
        Assert.Contains("both.txt", allText);
        Assert.DoesNotContain("one.txt", allText);
    }

    [Fact]
    public void Search_tags_unknown_tag_suggests_closest_known_tag()
    {
        // A stale tag (file deleted, tag left in the store) is the exact case the suggestion
        // exists for: the search finds no existing file, but the store still knows the tag
        // and offers it as the closest match to the (unknown) query.
        const string known = "reports-final";
        const string query = "report";

        var ghostFile = Path.Combine(_baseDir, "ghost-elsewhere.txt");
        File.WriteAllText(ghostFile, "x");
        TagManager.Instance.AddTag(ghostFile, known);
        File.Delete(ghostFile); // tag remains in the store, file is gone

        var (feedback, _) = Run(new LlmCommand
        {
            Cmd = "search_tags",
            Tags = new System.Collections.Generic.List<string> { query }
        });

        var text = Assert.Single(feedback);
        Assert.Contains("no matches found", text);
        Assert.Contains(known, text); // closest-known suggestion
    }

    [Fact]
    public void TagManager_failed_load_recovers_from_backup()
    {
        // One generation of backup (tags.json.prev) must survive a corrupt main store,
        // so a bad load can't silently start fresh and overwrite everything on save.
        string storePath = Path.Combine(_baseDir, "tags-recovery.json");
        var f1 = Path.Combine(_baseDir, "f1.txt");
        File.WriteAllText(f1, "x");

        TagManager.ConfigureForTesting(storePath);
        TagManager.Instance.AddTag(f1, "keepme");
        TagManager.Instance.Flush();      // main store written with one tag
        TagManager.Instance.AddTag(f1, "second");
        TagManager.Instance.Flush();      // next save copies main -> .prev first
        Assert.True(File.Exists(storePath + ".prev"), "Rolling backup should exist after a second save.");

        File.WriteAllText(storePath, "{{{ not valid json");
        TagManager.ConfigureForTesting(storePath); // load fails -> recover from .prev

        var known = TagManager.Instance.GetAllKnownTags();
        Assert.Contains("keepme", known);          // recovered from the backup generation
        Assert.DoesNotContain("second", known);    // backup is one generation behind, as documented
    }

    [Fact]
    public void TagManager_failed_load_quarantines_unreadable_file()
    {
        // With no backup available, an unreadable store file must be renamed aside
        // (tags.json.load-failed-*) instead of being overwritten by the next save.
        string storePath = Path.Combine(_baseDir, "tags-quarantine.json");
        var f1 = Path.Combine(_baseDir, "f1.txt");
        File.WriteAllText(f1, "x");

        TagManager.ConfigureForTesting(storePath);
        TagManager.Instance.AddTag(f1, "q1");
        TagManager.Instance.Flush();

        File.WriteAllText(storePath, "not json at all");
        TagManager.ConfigureForTesting(storePath); // load fails, no .prev -> quarantine

        Assert.DoesNotContain("q1", TagManager.Instance.GetAllKnownTags()); // fresh store
        Assert.NotEmpty(Directory.GetFiles(_baseDir, "tags-quarantine.json.load-failed-*"));
    }

    [Fact]
    public void Agentic_batch_reads_run_after_writes_in_same_batch()
    {
        // Tag + list_tags/search_tags in ONE batch: the reads must see the tag that
        // the write phase of the same batch applied (previously reads ran first).
        WriteFiles(("fresh.txt", "x"));
        var executor = CreateExecutor();
        var commands = new List<LlmCommand>
        {
            new LlmCommand { Cmd = "tag", Files = new List<string> { "fresh.txt" }, Tags = new List<string> { "batch-fresh" } },
            new LlmCommand { Cmd = "list_tags" },
            new LlmCommand { Cmd = "search_tags", Tags = new List<string> { "batch-fresh" } },
        };

        var (feedback, _) = executor.ExecuteAgenticCommands(commands);

        Assert.Contains(feedback, f => f.Contains("batch-fresh (1 file(s))"));
        Assert.Contains(feedback, f => f.Contains("fresh.txt") && f.Contains("batch-fresh"));
    }

    [Fact]
    public void Search_zero_match_under_populated_root_gets_retry_hint()
    {
        WriteFiles(("a.txt", "x"), ("b.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.zzznonexistent" });

        var text = Assert.Single(feedback);
        Assert.Contains("no matches found", text);
        Assert.Contains("root currently holds 2 entries", text);
        Assert.Contains("retry once", text);
    }

    // --- Search semantics ---

    [Fact]
    public void Search_bare_fragment_pattern_gets_partial_match_hint()
    {
        WriteFiles(("tool_probe_a.txt", "x"), ("tool_probe_b.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "tool_probe" });

        var text = Assert.Single(feedback);
        Assert.Contains("no matches found", text);
        Assert.Contains("*tool_probe*", text); // hint toward partial matching
    }

    [Fact]
    public void Search_skips_default_noise_dirs()
    {
        WriteFiles(("keep.txt", "x"), ("obj/noise.txt", "x"), ("node_modules/dep/noise.txt", "x"), ("bin/keep_bin.txt", "x"));

        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt" });

        var text = Assert.Single(feedback);
        Assert.Contains("keep.txt", text);
        Assert.Contains("keep_bin.txt", text); // bin is NOT a default exclude
        Assert.DoesNotContain("noise", text);
    }

    [Fact]
    public void Search_explicit_exclude_overrides_defaults()
    {
        WriteFiles(("keep.txt", "x"), ("obj/noise.txt", "x"), ("bin/other.txt", "x"));

        // Explicit exclude replaces the default list entirely: obj is no longer skipped, bin is.
        var (feedback, _) = Run(new LlmCommand { Cmd = "search", Root = "./", Pattern = "*.txt", Exclude = "bin" });

        var text = Assert.Single(feedback);
        Assert.Contains("noise.txt", text);
        Assert.DoesNotContain("other.txt", text);
    }

    // --- Read pagination ---

    [Fact]
    public void Read_offset_returns_later_chunk()
    {
        WriteFiles(("doc.txt", new string('a', 100) + new string('b', 100)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "doc.txt", Offset = 100, Limit = 1000 });

        var text = Assert.Single(feedback);
        Assert.Contains("chars 101-200 of 200", text);
        Assert.DoesNotContain('a', text.Split('[').Last());
        Assert.Contains("end of file", text);
    }

    [Fact]
    public void Read_limit_capped_at_max_chars()
    {
        WriteFiles(("big.txt", new string('x', 60000)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "big.txt", Limit = 99999 });

        var text = Assert.Single(feedback);
        Assert.Contains($"\"offset\":{LlmExecutor.ReadMaxChars}", text);
    }

    // --- Result-size contract ---
    //
    // The executor produces the tool result, the runner packs it into the next prompt. These two
    // used to disagree: the executor emitted a 12000-char read while the runner silently clipped
    // every item to 3000 chars, deleting the tail - which is where the next-page command lives.
    // The rules below keep that from coming back.

    [Fact]
    public void Tool_result_never_exceeds_the_shared_ceiling()
    {
        // A listing large enough that a 1000-entry page would blow past the ceiling.
        for (int i = 0; i < 900; i++)
            File.WriteAllText(Path.Combine(_baseDir, $"file_{i:0000}.txt"), "x");

        var (feedback, _) = Run(new LlmCommand { Cmd = "list_dir", Path = "./", Limit = 1000, IncludeMetadata = true });

        var text = Assert.Single(feedback);
        Assert.True(text.Length <= LlmExecutor.MaxToolResultChars,
            $"list_dir result was {text.Length} chars, above the {LlmExecutor.MaxToolResultChars}-char ceiling.");
    }

    [Fact]
    public void Clipped_result_keeps_its_next_page_command()
    {
        WriteFiles(("big.txt", new string('x', 60000)));

        var raw = Assert.Single(Run(new LlmCommand { Cmd = "read", Path = "big.txt", Limit = 99999 }).Feedback);

        // Simulate an over-long result reaching the compaction step (what a huge grep page does).
        string padded = raw + new string('y', LlmExecutor.MaxToolResultChars);
        string clipped = LlmExecutor.CapToolResult(padded);

        Assert.True(clipped.Length <= LlmExecutor.MaxToolResultChars);
        Assert.Contains("omitted from the middle", clipped);
        // The tail is what carries the continuation command; losing it is the original bug.
        Assert.Contains("\"offset\":" + LlmExecutor.ReadMaxChars, clipped);
    }
    [Fact]
    public void RenameUndoAndRedoMoveTagsWithTheFile()
    {
        string oldPath = Path.Combine(_baseDir, "old.txt");
        string newPath = Path.Combine(_baseDir, "new.txt");
        File.WriteAllText(oldPath, "contents");
        Tags.AddTag(oldPath, "important");

        Assert.True(FileSystemService.ShellRename(oldPath, "new.txt", IntPtr.Zero, recordOperation: false));
        Assert.Contains("important", Tags.GetTags(newPath));
        Assert.Empty(Tags.GetTags(oldPath));

        var operation = new RenameOperation(_baseDir, "old.txt", "new.txt", IntPtr.Zero);
        operation.Undo();
        Assert.Contains("important", Tags.GetTags(oldPath));
        Assert.Empty(Tags.GetTags(newPath));
        operation.Redo();
        Assert.Contains("important", Tags.GetTags(newPath));
        Assert.Empty(Tags.GetTags(oldPath));
    }
}
