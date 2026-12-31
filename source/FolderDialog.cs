// SPDX-License-Identifier: LGPL-3.0-or-later
// Windows' folder dialog (the one Windows Forms' FolderBrowserDialog shows) through
// IFileOpenDialog, so the program needs nothing beyond .NET itself.

using System.Runtime.InteropServices;
using System.Text;

namespace PfMusic;

static class FolderDialog
{
    const uint PickFolders = 0x20, ForceFileSystem = 0x40, PathMustExist = 0x800;
    const uint FileSystemPath = 0x80058000;                 // SIGDN_FILESYSPATH
    const uint NoMoveNoSizeShow = 0x0001 | 0x0002 | 0x0040; // SWP_NOSIZE, SWP_NOMOVE, SWP_SHOWWINDOW
    static readonly IntPtr TopMost = new(-1);
    static readonly Guid ShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    // Not sealed, so that a cast to the dialog's interface is allowed at compile time.
    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    class FileOpenDialog { }

    // IFileOpenDialog: IUnknown, then IModalWindow.Show, then IFileDialog, then its own two.
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        [PreserveSig] int SetFileTypes(uint count, IntPtr filters);
        [PreserveSig] int SetFileTypeIndex(uint index);
        [PreserveSig] int GetFileTypeIndex(out uint index);
        [PreserveSig] int Advise(IntPtr events, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOptions(uint options);
        [PreserveSig] int GetOptions(out uint options);
        [PreserveSig] int SetDefaultFolder(IShellItem folder);
        [PreserveSig] int SetFolder(IShellItem folder);
        [PreserveSig] int GetFolder(out IShellItem folder);
        [PreserveSig] int GetCurrentSelection(out IShellItem item);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int GetFileName(out IntPtr name);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        [PreserveSig] int GetResult(out IShellItem item);
        [PreserveSig] int AddPlace(IShellItem place, int alignment);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        [PreserveSig] int Close(int result);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr filter);
        [PreserveSig] int GetResults(out IntPtr items);
        [PreserveSig] int GetSelectedItems(out IntPtr items);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr reserved, ref Guid iid, out IntPtr item);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool EnumThreadWindows(uint thread, Visit visit, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, StringBuilder name, int count);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate bool Visit(IntPtr window, IntPtr param);

    /// The folder the user chose, or null when the dialog was cancelled or did not come up.
    public static string? Pick(string title, string? start)
    {
        string? chosen = null;
        // A dialog needs a thread of its own: `Show` runs its message loop until it closes.
        var thread = new Thread(() => chosen = Show(title, start));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        BringUp(() => thread.ManagedThreadId);
        thread.Join();
        return chosen;
    }

    static string? Show(string title, string? start)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist);
            dialog.SetTitle(title);
            Guid iid = ShellItem;
            if (start is not null && Directory.Exists(start)
                && SHCreateItemFromParsingName(start, IntPtr.Zero, ref iid, out var item) == 0)
            {
                var folder = (IShellItem)Marshal.GetObjectForIUnknown(item);
                dialog.SetFolder(folder);
                Marshal.ReleaseComObject(folder);
            }
            if (dialog.Show(IntPtr.Zero) != 0) return null;       // cancelled, or it could not be shown
            if (dialog.GetResult(out var chosen) != 0 || chosen.GetDisplayName(FileSystemPath, out var name) != 0) return null;
            try { return Marshal.PtrToStringUni(name); }
            finally { Marshal.FreeCoTaskMem(name); }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    // PecoFence is the front program when the fence's button is clicked, and this program was
    // started in the background: its dialog would open behind other windows. So the dialog is
    // looked for once it is up, and put on top and in front.
    static void BringUp(Func<int> thread)
    {
        new Thread(() =>
        {
            for (int i = 0; i < 80; i++)
            {
                Thread.Sleep(100);
                int id = thread();
                if (id == 0) continue;
                IntPtr found = IntPtr.Zero;
                EnumThreadWindows((uint)id, (window, _) =>
                {
                    var name = new StringBuilder(64);
                    GetClassName(window, name, name.Capacity);
                    if (name.ToString() != "#32770") return true;  // a dialog's window class
                    found = window;
                    return false;
                }, IntPtr.Zero);
                if (found == IntPtr.Zero) continue;
                SetWindowPos(found, TopMost, 0, 0, 0, 0, NoMoveNoSizeShow);
                SetForegroundWindow(found);
                return;
            }
        }) { IsBackground = true }.Start();
    }
}
