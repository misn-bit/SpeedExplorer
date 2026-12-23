using System;
using System.IO;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// Pure-logic tests for the user-defined context menu actions: placeholder expansion,
/// command-line splitting and the applicability filter. These run without touching the
/// process table or the real settings, so they stay fast and deterministic.
/// </summary>
public sealed class ManualContextActionTests : IDisposable
{
    private readonly string _dir;

    public ManualContextActionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "speedexplorer-mca-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string File_(string name, string content = "x")
    {
        string p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private string Dir_(string name)
    {
        string p = Path.Combine(_dir, name);
        Directory.CreateDirectory(p);
        return p;
    }

    // ------------------------------------------------------------- ExpandTokens

    [Fact]
    public void ExpandTokens_quoted_path_and_dir()
    {
        string f = File_("report.txt");
        string result = ManualContextActionService.ExpandTokens("notepad {path}", new[] { f });
        Assert.Equal($"notepad \"{f}\"", result);
    }

    [Fact]
    public void ExpandTokens_all_paths_joined_with_spaces()
    {
        string f1 = File_("a.txt");
        string f2 = File_("b.txt");
        string result = ManualContextActionService.ExpandTokens("copy {paths} dst", new[] { f1, f2 });
        Assert.Equal($"copy \"{f1}\" \"{f2}\" dst", result);
    }

    [Fact]
    public void ExpandTokens_folder_path_uses_itself_as_dir()
    {
        string d = Dir_("myfolder");
        string result = ManualContextActionService.ExpandTokens("cd {dir}", new[] { d });
        Assert.Equal($"cd \"{d}\"", result);
    }

    [Fact]
    public void ExpandTokens_file_in_folder_uses_parent_as_dir()
    {
        string f = File_("report.txt");
        string result = ManualContextActionService.ExpandTokens("cd {dir}", new[] { f });
        Assert.Equal($"cd \"{_dir}\"", result);
    }

    [Fact]
    public void ExpandTokens_name_family_is_raw()
    {
        string f = File_("report.txt");
        Assert.Equal("report.txt", ManualContextActionService.ExpandTokens("{name}", new[] { f }));
        Assert.Equal("report.txt", ManualContextActionService.ExpandTokens("{filename}", new[] { f }));
        Assert.Equal("report", ManualContextActionService.ExpandTokens("{filename_noext}", new[] { f }));
        Assert.Equal(".txt", ManualContextActionService.ExpandTokens("{ext}", new[] { f }));
    }

    [Fact]
    public void ExpandTokens_file_is_same_as_path()
    {
        string f = File_("a.txt");
        Assert.Equal(
            ManualContextActionService.ExpandTokens("{file}", new[] { f }),
            ManualContextActionService.ExpandTokens("{path}", new[] { f }));
    }

    [Fact]
    public void ExpandTokens_leaves_unknown_tokens_alone()
    {
        string f = File_("a.txt");
        // {path} still expands (to the quoted path); only unknown tokens are untouched.
        Assert.Equal($"{{unknown}} \"{f}\"", ManualContextActionService.ExpandTokens("{unknown} {path}", new[] { f }));
    }

    [Fact]
    public void ExpandTokens_empty_input_returns_empty()
    {
        Assert.Equal("", ManualContextActionService.ExpandTokens("", new[] { "x" }));
        Assert.Equal("abc", ManualContextActionService.ExpandTokens("abc", Array.Empty<string>()));
    }

    // ------------------------------------------------------------- SplitCommandLine

    [Fact]
    public void SplitCommandLine_simple()
    {
        var parts = ManualContextActionService.SplitCommandLine("notepad.exe file.txt");
        Assert.Equal(new[] { "notepad.exe", "file.txt" }, parts);
    }

    [Fact]
    public void SplitCommandLine_keeps_quoted_section_together()
    {
        var parts = ManualContextActionService.SplitCommandLine(@"tool.exe ""C:\Program Files\app.exe"" arg");
        Assert.Equal(new[] { "tool.exe", @"C:\Program Files\app.exe", "arg" }, parts);
    }

    [Fact]
    public void SplitCommandLine_collapses_runs_of_whitespace()
    {
        var parts = ManualContextActionService.SplitCommandLine("  a   b\t c  ");
        Assert.Equal(new[] { "a", "b", "c" }, parts);
    }

    [Fact]
    public void SplitCommandLine_empty_returns_empty()
    {
        Assert.Empty(ManualContextActionService.SplitCommandLine(""));
        Assert.Empty(ManualContextActionService.SplitCommandLine("   "));
    }

    // ------------------------------------------------------------- IsActionApplicable

    [Fact]
    public void AppliesTo_files_rejects_folders()
    {
        string f = File_("a.txt");
        string d = Dir_("folder");
        var action = new ManualContextAction { AppliesTo = "Files" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { f }));
        Assert.False(ManualContextActionService.IsActionApplicable(action, new[] { d }));
    }

    [Fact]
    public void AppliesTo_folders_rejects_files()
    {
        string f = File_("a.txt");
        string d = Dir_("folder");
        var action = new ManualContextAction { AppliesTo = "Folders" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { d }));
        Assert.False(ManualContextActionService.IsActionApplicable(action, new[] { f }));
    }

    [Fact]
    public void AllowMultiple_off_rejects_multi_selection()
    {
        string f1 = File_("a.txt");
        string f2 = File_("b.txt");
        var action = new ManualContextAction { AllowMultiple = false };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { f1 }));
        Assert.False(ManualContextActionService.IsActionApplicable(action, new[] { f1, f2 }));
    }

    [Fact]
    public void Extensions_filter_requires_all_to_match()
    {
        string zip = File_("a.zip");
        string txt = File_("b.txt");
        var action = new ManualContextAction { Extensions = ".zip,.rar" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { zip }));
        Assert.False(ManualContextActionService.IsActionApplicable(action, new[] { zip, txt }));
    }

    [Fact]
    public void Both_action_with_extensions_still_shows_for_folders()
    {
        // Regression: the extension filter must only constrain files. A folder's name is
        // never treated as an extension, so a "Both" action with an extension list must
        // not disappear when right-clicking a folder or a mixed selection.
        string d = Dir_("archive");
        string zip = File_("a.zip");
        var action = new ManualContextAction { AppliesTo = "Both", Extensions = ".zip,.rar" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { d }));
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { zip, d }));
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { zip }));
    }

    [Fact]
    public void Files_action_with_extensions_still_rejects_folders()
    {
        string d = Dir_("archive");
        var action = new ManualContextAction { AppliesTo = "Files", Extensions = ".zip" };
        Assert.False(ManualContextActionService.IsActionApplicable(action, new[] { d }));
    }

    [Fact]
    public void Extensions_without_dot_still_match()
    {
        string zip = File_("a.zip");
        var action = new ManualContextAction { Extensions = "zip" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { zip }));
    }

    [Fact]
    public void Empty_extensions_matches_everything()
    {
        string f = File_("a.txt");
        var action = new ManualContextAction { Extensions = "" };
        Assert.True(ManualContextActionService.IsActionApplicable(action, new[] { f }));
    }

    [Fact]
    public void Empty_paths_never_applicable()
    {
        var action = new ManualContextAction();
        Assert.False(ManualContextActionService.IsActionApplicable(action, Array.Empty<string>()));
    }

    // ------------------------------------------------------------- ParseExtensions

    [Fact]
    public void ParseExtensions_normalizes_separators_and_dots()
    {
        var set = ManualContextActionService.ParseExtensions(".ZIP; rar , .7z");
        Assert.Contains(".zip", set);
        Assert.Contains(".rar", set);
        Assert.Contains(".7z", set);
        Assert.Equal(3, set.Count);
    }

    // ------------------------------------------------------------- ResolveCommandLine

    [Fact]
    public void ResolveCommandLine_combines_command_and_expanded_args()
    {
        string f = File_("a.txt");
        var action = new ManualContextAction { Command = "notepad", Args = "{path}" };
        Assert.Equal($"notepad \"{f}\"", ManualContextActionService.ResolveCommandLine(action, new[] { f }));
    }

    [Fact]
    public void ResolveCommandLine_without_args_is_just_the_command()
    {
        var action = new ManualContextAction { Command = "notepad", Args = "" };
        Assert.Equal("notepad", ManualContextActionService.ResolveCommandLine(action, new[] { "x" }));
    }
}