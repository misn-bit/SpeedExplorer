using System;
using System.IO;

namespace SpeedExplorer;

internal static class ArchivePathService
{
    /// <summary>
    /// Resolves the folder used by the one-click "extract to archive name" action.
    /// Only the final extension is removed; dots in the base name are preserved.
    /// </summary>
    public static string GetNamedExtractionDestination(string archivePath, string currentDirectory)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
            throw new ArgumentException("Archive path is required.", nameof(archivePath));
        if (string.IsNullOrWhiteSpace(currentDirectory))
            throw new ArgumentException("Current directory is required.", nameof(currentDirectory));

        string baseName = Path.GetFileNameWithoutExtension(archivePath);
        if (string.IsNullOrWhiteSpace(baseName))
            throw new InvalidOperationException("The archive filename does not provide a usable folder name.");

        return Path.Combine(currentDirectory, baseName);
    }
}
