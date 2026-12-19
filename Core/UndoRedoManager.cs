using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace SpeedExplorer;

public class UndoRedoManager
{
    private static readonly Lazy<UndoRedoManager> Shared = new(() => new UndoRedoManager());
    public static UndoRedoManager Instance => Shared.Value;

    private readonly object _gate = new();
    private readonly Stack<FileOperation> _undoStack = new();
    private readonly Stack<FileOperation> _redoStack = new();
    private readonly Action<string, string> _reportError;

    internal UndoRedoManager(Action<string, string>? reportError = null)
    {
        _reportError = reportError ?? ((title, message) => MessageBox.Show(
            message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning));
    }

    public bool CanUndo { get { lock (_gate) return _undoStack.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redoStack.Count > 0; } }

    public void RecordOperation(FileOperation operation)
    {
        lock (_gate)
        {
            _undoStack.Push(operation);
            _redoStack.Clear();
        }
    }

    public FileOperation? Undo() => Transfer(undo: true);
    public FileOperation? Redo() => Transfer(undo: false);

    private FileOperation? Transfer(bool undo)
    {
        lock (_gate)
        {
            var from = undo ? _undoStack : _redoStack;
            var to = undo ? _redoStack : _undoStack;
            if (from.Count == 0)
                return null;

            var operation = from.Peek();
            try
            {
                if (undo) operation.Undo();
                else operation.Redo();
                from.Pop();
                to.Push(operation);
                return operation;
            }
            catch (Exception ex)
            {
                // A batch can fail after some children have succeeded. Split it
                // at the actual boundary so each stack reflects the disk state.
                if (operation is BatchOperation batch)
                {
                    int applied = batch.AppliedCount;
                    int count = batch.Operations.Count;
                    bool progressed = undo ? applied < count : applied > 0;
                    if (progressed)
                    {
                        from.Pop();
                        if (applied > 0)
                            _undoStack.Push(batch.Slice(0, applied, applied: true));
                        if (applied < count)
                            _redoStack.Push(batch.Slice(applied, count - applied, applied: false));
                    }
                }
                string action = undo ? "Undo" : "Redo";
                _reportError(action + " Error", $"{action} failed: {ex.Message}\n\nOperation: {operation.GetDescription()}");
                return null;
            }
        }
    }

    public string GetUndoDescription()
    {
        lock (_gate)
            return _undoStack.Count == 0 ? Localization.T("undo")
                : string.Format(Localization.T("undo_with"), _undoStack.Peek().GetDescription());
    }

    public string GetRedoDescription()
    {
        lock (_gate)
            return _redoStack.Count == 0 ? Localization.T("redo")
                : string.Format(Localization.T("redo_with"), _redoStack.Peek().GetDescription());
    }

    public void Clear()
    {
        lock (_gate)
        {
            _undoStack.Clear();
            _redoStack.Clear();
        }
    }
}
