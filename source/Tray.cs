// SPDX-License-Identifier: LGPL-3.0-or-later
// The player's icon in the notification area (the tray): its menu plays or pauses, skips to the
// next or the previous song, chooses or opens the music folder, and quits the player; a left
// double-click plays or pauses. The icon belongs to a hidden window of its own, on a thread with
// a message loop; what the menu does is what the fence's rows do (`Toggle`, `Next`, `Previous`,
// `PickFolder`), and the tooltip says what is on. The icon is never hidden by the program: where
// it sits (on the taskbar, or in the taskbar's hidden icons opened by its chevron) is Windows'
// setting ("选择哪些图标显示在任务栏上").

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PfMusic;

internal static partial class Program
{
    const int WM_APP = 0x8000;
    const int WM_TRAY = WM_APP + 41;
    const int WM_DESTROY = 0x0002;
    const int WM_NULL = 0x0000;
    const int WM_TIMER = 0x0113;
    const int WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B, WM_LBUTTONDBLCLK = 0x0203;

    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4;
    const uint MF_STRING = 0x0, MF_GRAYED = 0x1, MF_SEPARATOR = 0x800;
    const uint TPM_RETURNCMD = 0x0100, TPM_NONOTIFY = 0x0080, TPM_RIGHTBUTTON = 0x0002;

    static IntPtr trayWindow;             // the hidden window that receives the icon's messages
    static IntPtr trayIcon;               // the picture of the icon
    static WndProc? trayProc;             // held: the window class keeps a pointer to it
    static uint taskbarCreated;           // the message Explorer sends when it starts again
    static string trayTip = "";           // what the tooltip says now

    static void StartTray()
    {
        var thread = new Thread(TrayThread) { IsBackground = true, Name = "tray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    static void TrayThread()
    {
        try
        {
            IntPtr instance = GetModuleHandleW(null);
            trayProc = TrayWindowProc;
            var cls = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = trayProc,
                hInstance = instance,
                lpszClassName = "PfMusicTray",
            };
            RegisterClassExW(ref cls);
            trayWindow = CreateWindowExW(0, "PfMusicTray", "PfMusic tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (trayWindow == IntPtr.Zero)
            {
                Log("tray: no window: " + Marshal.GetLastWin32Error());
                return;
            }
            taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            IntPtr[] small = new IntPtr[1];
            if (ExtractIconExW(Environment.ProcessPath ?? "", 0, null, small, 1) > 0) trayIcon = small[0];
            if (trayIcon == IntPtr.Zero) trayIcon = LoadIconW(IntPtr.Zero, (IntPtr)32512);
            bool added = TrayAdd();
            Log("tray: icon added=" + added);
            if (!added) return;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TrayRemove();   // the player ends by itself: the icon goes with it
            SetTimer(trayWindow, (IntPtr)1, 600, IntPtr.Zero);
            UpdateTrayTooltip();
            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception e) { Log("tray: " + e.Message); }
    }

    static bool TrayAdd()
    {
        var data = TrayData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAY;
        data.hIcon = trayIcon;
        data.szTip = trayTip.Length > 0 ? Cut(trayTip) : Cut(Words.Get("title"));
        return Shell_NotifyIconW(NIM_ADD, ref data);
    }

    // Without this the icon stays in the tray as a ghost until the pointer passes over it.
    static void TrayRemove()
    {
        if (trayWindow == IntPtr.Zero) return;
        var data = TrayData();
        Shell_NotifyIconW(NIM_DELETE, ref data);
    }

    static NOTIFYICONDATAW TrayData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = trayWindow,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    static string Cut(string tip) => tip.Length > 127 ? tip[..127] : tip;

    static IntPtr TrayWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_TRAY)
            {
                int mouse = (int)(lParam.ToInt64() & 0xFFFF);
                if (mouse == WM_RBUTTONUP || mouse == WM_CONTEXTMENU) ShowTrayMenu(hWnd);
                else if (mouse == WM_LBUTTONDBLCLK) Toggle();
                return IntPtr.Zero;
            }
            if (msg == WM_TIMER)
            {
                UpdateTrayTooltip();
                return IntPtr.Zero;
            }
            if (taskbarCreated != 0 && msg == taskbarCreated)
            {
                TrayAdd();
                return IntPtr.Zero;
            }
            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }
        }
        catch (Exception e) { Log("tray: " + e.Message); }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    // "歌名 - 播放中" / "歌名 - 已暂停"; the fence's own name when no song is loaded.
    static void UpdateTrayTooltip()
    {
        var view = ReadView();
        string tip = view is { Song: true } && view.Title.Length > 0
            ? view.Title + " - " + Words.Get(view.Playing ? "playing" : "paused")
            : Words.Get("title");
        if (tip == trayTip) return;
        trayTip = tip;
        var data = TrayData();
        data.uFlags = NIF_TIP;
        data.szTip = Cut(tip);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    static void ShowTrayMenu(IntPtr hWnd)
    {
        var view = ReadView();
        bool song = view is { Song: true };
        bool playing = view?.Playing == true;
        IntPtr menu = CreatePopupMenu();
        if (song && view!.Title.Length > 0)
        {
            string title = view.Title.Length > 44 ? view.Title[..43] + "…" : view.Title;
            AppendMenuW(menu, MF_STRING | MF_GRAYED, UIntPtr.Zero, title);
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        }
        AppendMenuW(menu, MF_STRING | (song ? 0u : MF_GRAYED), (UIntPtr)1, Words.Get(playing ? "pause" : "play"));
        AppendMenuW(menu, MF_STRING | (song ? 0u : MF_GRAYED), (UIntPtr)2, Words.Get("prev"));
        AppendMenuW(menu, MF_STRING | (song ? 0u : MF_GRAYED), (UIntPtr)3, Words.Get("next"));
        AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenuW(menu, MF_STRING, (UIntPtr)5, Words.Get("pick"));
        AppendMenuW(menu, MF_STRING | (view?.Folder is { Length: > 0 } ? 0u : MF_GRAYED), (UIntPtr)6, Words.Get("open"));
        if (view?.Needs is { Length: > 0 })
        {
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)7, Words.Get("install") + " " + view.Needs);
        }
        AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenuW(menu, MF_STRING, (UIntPtr)4, Words.Get("quit"));
        GetCursorPos(out var at);
        SetForegroundWindow(hWnd);
        uint cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, at.X, at.Y, hWnd, IntPtr.Zero);
        PostMessageW(hWnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        switch (cmd)
        {
            case 1: Toggle(); break;
            case 2: Previous(); break;
            case 3: Next(); break;
            case 4: Quit("quit from the tray"); break;
            case 5: PickFolder(); break;
            case 6: OpenFolder(); break;
            case 7: OpenStorePage(); break;
        }
    }

    // Asks for the music folder, as the fence's button does: what is chosen is played at once.
    static void PickFolder()
    {
        string? chosen = FolderDialog.Pick(Words.Get("dialogTitle"), folder);
        if (chosen is not null) _ = SetFolder(chosen);
    }

    // The music folder in Explorer.
    static void OpenFolder()
    {
        string? where = folder;
        if (where is null || !Directory.Exists(where)) return;
        try { Process.Start(new ProcessStartInfo(where) { UseShellExecute = true }); }
        catch (Exception e) { Log("cannot open the folder: " + e.Message); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hWnd;
        public uint Message;
        public IntPtr WParam, LParam;
        public uint Time;
        public POINT Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconExW(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassExW(ref WNDCLASSEXW cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    static extern void PostQuitMessage(int code);

    [DllImport("user32.dll")]
    static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint elapse, IntPtr timerProc);

    [DllImport("user32.dll")]
    static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hWnd, IntPtr param);

    [DllImport("user32.dll")]
    static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string? name);
}
