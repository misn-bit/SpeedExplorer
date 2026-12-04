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
    }

    public void Dispose()
    {
        try { Directory.Delete(_baseDir, recursive: true); } catch { }
    }

    private LlmExecutor CreateExecutor() => new LlmExecutor(_baseDir, IntPtr.Zero);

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
    public void Create_file_with_path_like_name_is_rejected_and_writes_nothing()
    {
        Run(new LlmCommand
        {
            Cmd = "create_file",
            Name = "sub/evil.txt",
            Content = "should-not-exist"
        });

        Assert.False(File.Exists(Path.Combine(_baseDir, "evil.txt")));
        Assert.False(Directory.Exists(Path.Combine(_baseDir, "sub")));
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
        WriteFiles(("big.txt", new string('x', 7000)));

        var (feedback, _) = Run(new LlmCommand { Cmd = "read", Path = "big.txt" });

        var text = Assert.Single(feedback);
        Assert.Contains("truncated", text);
        Assert.Contains("6000", text);
        Assert.True(text.Length < 7000 + 300, "Capped preview must be well below the file size.");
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
}
