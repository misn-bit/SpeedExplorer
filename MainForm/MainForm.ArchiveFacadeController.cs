using System;
using System.IO;

namespace SpeedExplorer;

public partial class MainForm
{
    private static bool IsZipFilePath(string? path)
    {
        return !string.IsNullOrEmpty(path) &&
               string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);
    }

    private void ExtractZipHere() => _archiveController.ExtractZipHere();

    private void ExtractZipToFolder() => _archiveController.ExtractZipToFolder();

    private void ExtractZipToNamedFolder() => _archiveController.ExtractZipToNamedFolder();

    private void CreateZipFromSelection() => _archiveController.CreateZipFromSelection();

    private void CreateZipFromSelectionImmediately() => _archiveController.CreateZipFromSelectionImmediately();

    private string GetWinRarPath() => _archiveController.GetWinRarPath();

    private static bool IsArchiveFilePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".rar" or ".zip" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz";
    }

    private void ExecuteWinRarAddDialog(string[] paths) => _archiveController.ExecuteWinRarAddDialog(paths);

    private void ExecuteWinRarAddImmediately() => _archiveController.ExecuteWinRarAddImmediately();

    private void ExecuteWinRarExtractHere() => _archiveController.ExecuteWinRarExtractHere();

    private void ExecuteWinRarExtractToNamedFolder() => _archiveController.ExecuteWinRarExtractToNamedFolder();

    private void ExecuteWinRarExtractTo() => _archiveController.ExecuteWinRarExtractTo();
}
