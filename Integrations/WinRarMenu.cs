using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace SpeedExplorer;

/// <summary>Runs a command from WinRAR's own shell menu, the same way Explorer does.</summary>
internal static class WinRarMenu
{
    private const string CommandText = "Add to archive"; // as shown in your menu (language-dependent)
    private const uint FirstId = 1;

    /// <summary>Use this to show or hide your menu item.</summary>
    public static bool IsAvailable => HandlerClsid() is not null;

    /// <summary>Call on the UI (STA) thread.</summary>
    public static void AddToArchive(IntPtr owner, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        Guid clsid = HandlerClsid()
            ?? throw new InvalidOperationException("WinRAR shell extension is not registered.");
        object handler = Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, throwOnError: true)!)!;

        // Folder stays null: a handler may read a folder here as a drag-and-drop target.
        Marshal.ThrowExceptionForHR(
            ((IShellExtInit)handler).Initialize(IntPtr.Zero, CreateDataObject(paths), IntPtr.Zero));

        var contextMenu = (IContextMenu)handler;
        IntPtr hMenu = CreatePopupMenu(); // never shown, only searched
        try
        {
            Marshal.ThrowExceptionForHR(contextMenu.QueryContextMenu(hMenu, 0, FirstId, 0x7FFF, 0));

            var seen = new List<string>();
            uint id = FindCommand(hMenu, seen) ?? throw new InvalidOperationException(
                $"\"{CommandText}\" not found. WinRAR offered: {string.Join(" | ", seen)}");

            var info = new InvokeInfo
            {
                Size = Marshal.SizeOf<InvokeInfo>(),
                Owner = owner,
                Verb = (IntPtr)(id - FirstId),
                Show = 1, // SW_SHOWNORMAL
            };
            Marshal.ThrowExceptionForHR(contextMenu.InvokeCommand(ref info));
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static Guid? HandlerClsid()
    {
        using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(@"*\shellex\ContextMenuHandlers\WinRAR");
        return Guid.TryParse(key?.GetValue(null) as string, out Guid clsid) ? clsid : null;
    }

    // Looks through submenus too, for when WinRAR's cascaded menu is on.
    private static uint? FindCommand(IntPtr hMenu, List<string> seen)
    {
        var buffer = new char[260];
        for (int i = 0; i < GetMenuItemCount(hMenu); i++)
        {
            IntPtr subMenu = GetSubMenu(hMenu, i);
            if (subMenu != IntPtr.Zero)
            {
                if (FindCommand(subMenu, seen) is uint nested) return nested;
                continue;
            }

            int length = GetMenuString(hMenu, (uint)i, buffer, buffer.Length, 0x400); // MF_BYPOSITION
            string text = new string(buffer, 0, length).Replace("&", "");
            if (text.Length == 0) continue;

            seen.Add(text);
            if (text.StartsWith(CommandText, StringComparison.OrdinalIgnoreCase))
                return GetMenuItemID(hMenu, i);
        }
        return null;
    }

    private static ComDataObject CreateDataObject(IReadOnlyList<string> paths)
    {
        var pidls = new IntPtr[paths.Count];
        try
        {
            for (int i = 0; i < paths.Count; i++)
                Marshal.ThrowExceptionForHR(
                    SHParseDisplayName(paths[i], IntPtr.Zero, out pidls[i], 0, out _));

            Marshal.ThrowExceptionForHR(
                SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out IShellItemArray items));

            Marshal.ThrowExceptionForHR(items.BindToHandler(
                IntPtr.Zero,
                new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"),   // BHID_DataObject
                new Guid("0000010E-0000-0000-C000-000000000046"),   // IID_IDataObject
                out ComDataObject data));
            return data;
        }
        finally
        {
            foreach (IntPtr pidl in pidls)
                Marshal.FreeCoTaskMem(pidl);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeInfo // CMINVOKECOMMANDINFO
    {
        public int Size;
        public int Mask;
        public IntPtr Owner;
        public IntPtr Verb;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int Show;
        public int HotKey;
        public IntPtr Icon;
    }

    [ComImport, Guid("000214E8-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellExtInit
    {
        [PreserveSig]
        int Initialize(IntPtr pidlFolder, ComDataObject data, IntPtr progIdKey);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig]
        int QueryContextMenu(IntPtr hMenu, uint index, uint firstId, uint lastId, uint flags);

        [PreserveSig]
        int InvokeCommand(ref InvokeInfo info);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig]
        int BindToHandler(IntPtr bindCtx, in Guid bhid, in Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out ComDataObject result);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string name, IntPtr bindCtx, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(
        uint count, [In] IntPtr[] pidls, out IShellItemArray items);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint GetMenuItemID(IntPtr hMenu, int position);

    [DllImport("user32.dll")]
    private static extern IntPtr GetSubMenu(IntPtr hMenu, int position);

    [DllImport("user32.dll", EntryPoint = "GetMenuStringW", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(
        IntPtr hMenu, uint item, [Out] char[] text, int maxCount, uint flags);
}
