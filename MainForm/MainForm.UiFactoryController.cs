using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private Panel CreateTitleBar()
        => _windowChromeController.CreateTitleBar();

    private void InitializeContextMenu()
    {
        _contextMenuController = new ContextMenuController(this);
        _contextMenu = _contextMenuController.Menu;
    }

    private ListView CreateListView()
        => _listViewController.CreateListView();

    private StatusStrip CreateStatusBar()
        => _layoutController.CreateStatusBar();
}
