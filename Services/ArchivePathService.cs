using System;
using System.Collections.Generic;
using System.IO;

namespace SpeedExplorer;

internal static class ArchivePathService
{
    /// <summary>
    /// Gets the default archive base name for the current selection.
    /// A single file uses its full name without only the final extension; a folder
    /// keeps its complete name. Multiple selections use the current folder name.
    /// </summary>
    public static string GetDefaultArchiveBaseName(IReadOnlyList<string> paths, string currentDirectory)
    {
        string baseName;
        if (paths.Count == 1)
        {
            string selectedPath = paths[0];
            bool isDirectory = Directory.Exists(selectedPath);
            string pathForName = isDirectory
                ? Path.TrimEndingDirectorySeparator(selectedPath)
                : selectedPath;
            baseName = isDirectory
                ? Path.GetFileName(pathForName)
                : Path.GetFileNameWithoutExtension(pathForName);
        }
        else
        {
            baseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(currentDirectory));
        }

        if (string.IsNullOrEmpty(baseName) || baseName == ":" || baseName.EndsWith(":"))
            baseName = "archive";
        return baseName;
    }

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
