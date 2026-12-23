namespace SpeedExplorer;

/// <summary>
/// A user-defined context menu entry. Serialized into settings.json, so every property
/// must keep a safe default and old files must load without changes.
/// </summary>
public class ManualContextAction
{
    public string Name { get; set; } = "New Action";
    public string Command { get; set; } = "";
    public string Args { get; set; } = "";

    /// <summary>"Files", "Folders" or "Both".</summary>
    public string AppliesTo { get; set; } = "Both";

    /// <summary>Comma-separated extensions, like ".zip,.rar". Empty = any.</summary>
    public string Extensions { get; set; } = "";

    public bool AllowMultiple { get; set; } = true;
    public string WorkingDir { get; set; } = "";

    /// <summary>Shown in the custom context menu.</summary>
    public bool VisibleInShell { get; set; } = true;

    /// <summary>
    /// How the command is started: "Auto" (run as-is; .bat/.cmd go through cmd.exe and
    /// .ps1 through PowerShell), "Cmd" (cmd.exe /c, supports &amp;&amp;, pipes, redirection),
    /// "PowerShell" (powershell -Command).
    /// </summary>
    public string RunAs { get; set; } = "Auto";
}