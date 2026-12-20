namespace SpeedExplorer;

public partial class MainForm
{
    private void TogglePinSelected()
        => _selectionOpenController.TogglePinSelected();

    private string GetSelectedPath()
        => _selectionOpenController.GetSelectedPath();

    private void OpenSelectedItem()
        => _selectionOpenController.OpenSelectedItem();

    private string? GetOpenInOtherTargetPath()
        => _openTargetController.GetOpenInOtherTargetPath();

    private void OpenInOtherTarget()
        => _openTargetController.OpenInOtherTarget();

    private void OpenPathInNewTab(string path, bool activate = true)
        => _openTargetController.OpenPathInNewTab(path, activate);

    private void StartRenameAfterCreation(string newPath)
        => _fileOperationsController.StartRenameAfterCreation(newPath);

    private void StartRename()
        => _fileOperationsController.StartRename();

    private void CopySelected()
        => _fileOperationsController.CopySelected();

    private void CutSelected()
        => _fileOperationsController.CutSelected();

    private void Paste()
        => _fileOperationsController.Paste();

    private void DeleteSelected(bool permanent)
        => _fileOperationsController.DeleteSelected(permanent);

    private void Undo()
    {
        var operation = FileSystemService.PerformUndo();
        if (operation == null)
            return;

        _tabsController.ApplyUndoRedoToCachedSnapshots(operation, undo: true);
        RequestWatcherRefresh();
    }

    private void Redo()
    {
        var operation = FileSystemService.PerformRedo();
        if (operation == null)
            return;

        _tabsController.ApplyUndoRedoToCachedSnapshots(operation, undo: false);
        RequestWatcherRefresh();
    }

    private bool IsClipboardFileContentPresent()
        => _fileOperationsController.IsClipboardFileContentPresent();

    private string[] GetSelectedPaths()
        => _selectionOpenController.GetSelectedPaths();
}
