using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Builds the user-defined context menu items and executes them.
/// </summary>
public static class ManualContextActionService
{
    private static string? _powerShellPath; // cached: "pwsh.exe" or "powershell.exe"

    /// <summary>
    /// True when the action should appear for the given selection.
    /// </summary>
    public static bool IsActionApplicable(ManualContextAction action, string[] paths)
    {
        if (action == null || paths.Length == 0) return false;
        if (!action.AllowMultiple && paths.Length > 1) return false;

        bool hasFiles = paths.Any(p => File.Exists(p));
        bool hasDirs = paths.Any(p => Directory.Exists(p));
        bool mixed = hasFiles && hasDirs;

        string applies = action.AppliesTo?.Trim() ?? "Both";
        if (applies.Equals("Files", StringComparison.OrdinalIgnoreCase) && (hasDirs || mixed)) return false;
        if (applies.Equals("Folders", StringComparison.OrdinalIgnoreCase) && (hasFiles || mixed)) return false;

        // Extension lists only constrain files. A folder's "name" is never treated as an
        // extension, so a "Both" action with an extension list still shows for folders
        // (and for mixed selections) instead of silently disappearing.
        if (!string.IsNullOrWhiteSpace(action.Extensions) && !hasDirs)
        {
            var exts = ParseExtensions(action.Extensions);
            if (exts.Count > 0)
            {
                bool allMatch = paths.All(p => exts.Contains(GetExtensionSafe(p)));
                if (!allMatch) return false;
            }
        }

        return true;
    }

    public static HashSet<string> ParseExtensions(string extensions)
        => extensions.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string GetExtensionSafe(string path)
    {
        try { return Path.GetExtension(path).ToLowerInvariant(); }
        catch { return ""; }
    }

    public static List<ToolStripItem> BuildMenuItems(string[] paths)
    {
        var items = new List<ToolStripItem>();
        var actions = AppSettings.Current.ManualContextActions ?? new List<ManualContextAction>();
        if (paths.Length == 0 || actions.Count == 0) return items;

        foreach (var action in actions.Where(a => a.VisibleInShell))
        {
            if (!IsActionApplicable(action, paths)) continue;

            var item = new ToolStripMenuItem(action.Name)
            {
                ToolTipText = BuildToolTip(action)
            };

            if (string.IsNullOrWhiteSpace(action.Command))
            {
                item.Enabled = false;
            }
            else
            {
                string[] captured = paths;
                item.Click += (s, e) => ExecuteAction(action, captured);
            }

            items.Add(item);
        }

        return items;
    }

    private static string BuildToolTip(ManualContextAction action)
    {
        if (string.IsNullOrWhiteSpace(action.Command)) return Localization.T("action_err_no_command");
        return ResolveCommandLine(action, new[] { "C:\\Example\\file.txt" });
    }

    /// <summary>
    /// Expands the placeholders in a template string.
    /// Tokens: {path} {paths} {dir} {name} {filename} {filename_noext} {ext} {file}
    /// {path}/{paths}/{dir}/{file} expand to quoted paths; the {name}/{ext} family is raw.
    /// </summary>
    public static string ExpandTokens(string template, string[] paths)
    {
        if (string.IsNullOrEmpty(template) || paths.Length == 0) return template ?? "";

        string first = paths[0];
        string dir = Directory.Exists(first) ? first : (Path.GetDirectoryName(first) ?? "");
        string name = Path.GetFileName(first);
        string ext = Path.GetExtension(first);
        string pathsArg = string.Join(" ", paths.Select(p => $"\"{p}\""));

        return template
            .Replace("{paths}", pathsArg)
            .Replace("{path}", $"\"{first}\"")
            .Replace("{file}", $"\"{first}\"")
            .Replace("{dir}", $"\"{dir}\"")
            .Replace("{filename_noext}", Path.GetFileNameWithoutExtension(name))
            .Replace("{filename}", name)
            .Replace("{name}", name)
            .Replace("{ext}", ext);
    }

    /// <summary>
    /// Splits a command line into tokens, respecting quoted sections.
    /// </summary>
    public static List<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine)) return result;

        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        bool hasContent = false;

        foreach (char c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasContent = true;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (hasContent)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasContent = false;
                }
                continue;
            }
            current.Append(c);
            hasContent = true;
        }
        if (hasContent) result.Add(current.ToString());

        return result;
    }

    /// <summary>Builds the final command line (for previews and tooltips).</summary>
    public static string ResolveCommandLine(ManualContextAction action, string[] paths)
    {
        string command = (action.Command ?? "").Trim();
        string args = ExpandTokens(action.Args ?? "", paths);
        return string.IsNullOrWhiteSpace(args) ? command : command + " " + args;
    }

    /// <summary>
    /// The process this action would start, without starting it. Used by the settings
    /// page to show an accurate preview of the resolved command.
    /// </summary>
    public static ProcessStartInfo BuildProcessStartInfo(ManualContextAction action, string[] paths)
    {
        if (action == null || paths == null || paths.Length == 0) return null!;

        string command = (action.Command ?? "").Trim();
        string first = paths[0];
        string dir = Directory.Exists(first) ? first : (Path.GetDirectoryName(first) ?? "");

        string workingDir = ExpandTokens(action.WorkingDir ?? "", paths).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(workingDir)) workingDir = dir;

        var (fileName, arguments, useShellExecute) = BuildProcessStart(action, command, paths);
        return new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = useShellExecute,
            WorkingDirectory = workingDir,
        };
    }

    public static void ExecuteAction(ManualContextAction action, string[] paths, IWin32Window? owner = null)
    {
        if (string.IsNullOrWhiteSpace(action.Command) || paths.Length == 0) return;

        string command = action.Command.Trim();
        string first = paths[0];
        string dir = Directory.Exists(first) ? first : (Path.GetDirectoryName(first) ?? "");

        string workingDir = ExpandTokens(action.WorkingDir ?? "", paths).Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(workingDir) && !Directory.Exists(workingDir))
        {
            ShowError(owner, string.Format(Localization.T("action_err_workdir"), workingDir));
            return;
        }

        var (fileName, arguments, useShellExecute) = BuildProcessStart(action, command, paths);

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = useShellExecute,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? dir : workingDir,
        };

        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                ShowError(owner, Localization.T("action_err_start_failed"));
            }
        }
        catch (Exception ex)
        {
            ShowError(owner, string.Format(Localization.T("action_err_run"), ex.Message));
        }
    }

    /// <summary>
    /// Decides how to launch the command. Returns (fileName, arguments, useShellExecute).
    /// </summary>
    private static (string FileName, string Arguments, bool UseShellExecute) BuildProcessStart(
        ManualContextAction action, string command, string[] paths)
    {
        string args = ExpandTokens(action.Args ?? "", paths);
        string runAs = (action.RunAs ?? "Auto").Trim();

        if (runAs.Equals("Cmd", StringComparison.OrdinalIgnoreCase))
        {
            // cmd.exe /c "command args" — the inner line is passed verbatim, so the user
            // can write &&, pipes and redirection. Do NOT escape inner quotes: cmd.exe
            // does not understand \" and would fail on any quoted path.
            string inner = string.IsNullOrWhiteSpace(args) ? command : command + " " + args;
            return ("cmd.exe", "/c \"" + inner + "\"", false);
        }

        if (runAs.Equals("PowerShell", StringComparison.OrdinalIgnoreCase))
        {
            string ps = GetPowerShellPath();
            string inner = string.IsNullOrWhiteSpace(args) ? command : command + " " + args;
            // PowerShell -Command DOES understand \" as a quote, so escape inner quotes.
            return (ps, "-NoProfile -ExecutionPolicy Bypass -Command \"" + inner.Replace("\"", "\\\"") + "\"", false);
        }

        // Auto: parse the command line properly, then decide.
        var parts = SplitCommandLine(command);
        if (parts.Count == 0)
            return (command, args, true);

        string exe = parts[0];
        string exeArgs = string.Join(" ", parts.Skip(1));
        string fullArgs = string.IsNullOrWhiteSpace(args)
            ? exeArgs
            : (string.IsNullOrWhiteSpace(exeArgs) ? args : exeArgs + " " + args);

        string ext = Path.GetExtension(exe).ToLowerInvariant();

        if (ext is ".bat" or ".cmd")
        {
            // Batch files run through cmd.exe. Quote the script path as a single unit so
            // spaces survive; the arguments follow unquoted.
            string script = WrapIfSpaced(exe);
            string tail = string.IsNullOrWhiteSpace(fullArgs) ? "" : " " + fullArgs;
            return ("cmd.exe", "/c " + script + tail, false);
        }

        if (ext is ".ps1")
        {
            string ps = GetPowerShellPath();
            string script = WrapIfSpaced(exe);
            string tail = string.IsNullOrWhiteSpace(fullArgs) ? "" : " " + fullArgs;
            return (ps, "-NoProfile -ExecutionPolicy Bypass -File " + script + tail, false);
        }

        // Plain executable (or .lnk/.bat-like shell target): shell-execute so the shell
        // resolves it, exactly like the old behavior.
        return (exe, fullArgs, true);
    }

    private static string GetPowerShellPath()
    {
        if (_powerShellPath != null) return _powerShellPath;

        _powerShellPath = "powershell.exe";
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "pwsh.exe",
                Arguments = "-NoProfile -Command \"exit 0\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p != null)
            {
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(); } catch { }
                }
                else if (p.ExitCode == 0)
                {
                    _powerShellPath = "pwsh.exe";
                }
            }
        }
        catch
        {
            // pwsh not installed; keep windows powershell
        }
        return _powerShellPath;
    }

    private static string WrapIfSpaced(string text)
        => text.Contains(' ') ? "\"" + text + "\"" : text;

    private static void ShowError(IWin32Window? owner, string message)
    {
        MessageBox.Show(owner, message, Localization.T("action_error_title"),
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}