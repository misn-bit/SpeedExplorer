using System.Runtime.InteropServices;
// Aliased on purpose: in WinForms a bare "IDataObject" is System.Windows.Forms.IDataObject.
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace SpeedExplorer;

internal static class ShellProperties
{
    private static readonly Guid BHID_DataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");

    /// <summary>
    /// Shows one merged Properties sheet for the given files and folders.
    /// Call on the UI (STA) thread, not from Task.Run.
    /// </summary>
    public static void Show(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        var pidls = new IntPtr[paths.Count];
        try
        {
            for (int i = 0; i < paths.Count; i++)
                Marshal.ThrowExceptionForHR(
                    SHParseDisplayName(paths[i], IntPtr.Zero, out pidls[i], 0, out _));

            Marshal.ThrowExceptionForHR(
                SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out IShellItemArray items));

            // The shell builds the data object, so no manual parent/child PIDL splitting.
            Marshal.ThrowExceptionForHR(
                items.BindToHandler(IntPtr.Zero, BHID_DataObject, IID_IDataObject, out ComDataObject data));

            Marshal.ThrowExceptionForHR(SHMultiFileProperties(data, 0));
        }
        finally
        {
            foreach (IntPtr pidl in pidls)
                Marshal.FreeCoTaskMem(pidl); // no-op for IntPtr.Zero
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string name, IntPtr bindCtx, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(
        uint count, [In] IntPtr[] pidls, out IShellItemArray items);

    [DllImport("shell32.dll")]
    private static extern int SHMultiFileProperties(ComDataObject dataObject, uint flags);

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        // First method in the vtable, so the later ones can be left undeclared.
        [PreserveSig]
        int BindToHandler(IntPtr bindCtx, in Guid bhid, in Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out ComDataObject result);
    }
}
