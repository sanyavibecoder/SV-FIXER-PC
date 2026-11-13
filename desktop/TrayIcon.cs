using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ronet111;

/// <summary>
/// Notification-area icon over Shell_NotifyIcon. WinForms NotifyIcon pulled System.Windows.Forms and
/// System.Drawing into a WPF process just for this, so the few calls it needs are made directly.
/// Everything here runs on the UI thread; the hidden window is created on first use.
/// </summary>
internal sealed class TrayIcon(string tip, Action open, Action exit) : IDisposable
{
    private const int CallbackMessage = 0x8001; // WM_APP + 1
    private const int WmLButtonDblClk = 0x0203, WmRButtonUp = 0x0205;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10;
    private const uint NiifInfo = 1;

    private HwndSource? sink;
    private IntPtr icon;
    private uint taskbarCreated;
    private bool visible;
    private bool disposed;
    private string tipText = tip;

    public void Show()
    {
        if (disposed || visible) return;
        EnsureSink();
        visible = Notify(NimAdd, NifMessage | NifIcon | NifTip);
    }

    public void SetTip(string text)
    {
        if (text.Length > 127) text = text[..126] + "…";
        if (text == tipText) return;
        tipText = text;
        if (visible) Notify(NimModify, NifTip);
    }

    public void Hide()
    {
        if (!visible) return;
        Notify(NimDelete, 0);
        visible = false;
    }

    public void ShowBalloon(string title, string text)
    {
        if (!visible) return;
        var data = Data(NifInfo);
        data.szInfo = text;
        data.szInfoTitle = title;
        data.dwInfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref data);
    }

    public void Dispose()
    {
        if (disposed) return;
        Hide();
        disposed = true;
        sink?.RemoveHook(WndProc);
        sink?.Dispose();
        sink = null;
        if (icon != IntPtr.Zero) DestroyIcon(icon);
        icon = IntPtr.Zero;
    }

    private void EnsureSink()
    {
        if (sink is not null) return;
        // A plain hidden top-level window (not message-only): it receives the TaskbarCreated broadcast
        // and can be made foreground, which TrackPopupMenu needs in order to close on an outside click.
        sink = new HwndSource(new HwndSourceParameters("SV FIXER PC tray") { WindowStyle = 0, Width = 0, Height = 0 });
        sink.AddHook(WndProc);
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        var small = new IntPtr[1];
        icon = ExtractIconExW(Environment.ProcessPath!, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero
            ? small[0] : LoadIconW(IntPtr.Zero, (IntPtr)32512 /* IDI_APPLICATION */);
    }

    private NotifyIconData Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = sink!.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = icon,
        szTip = tipText,
        szInfo = "",
        szInfoTitle = ""
    };

    private bool Notify(uint message, uint flags)
    {
        var data = Data(flags);
        return Shell_NotifyIconW(message, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WmLButtonDblClk: handled = true; open(); break;
                case WmRButtonUp: handled = true; ShowMenu(hwnd); break;
            }
        }
        else if (taskbarCreated != 0 && (uint)msg == taskbarCreated && visible)
        {
            // Explorer restarted and dropped every icon.
            Notify(NimAdd, NifMessage | NifIcon | NifTip);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu(IntPtr owner)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, 0, 1, "Открыть SV FIXER PC");
            AppendMenuW(menu, 0, 2, "Выход");
            GetCursorPos(out var point);
            SetForegroundWindow(owner);
            int command = TrackPopupMenu(menu, 0x0100 /* TPM_RETURNCMD */ | 0x0002 /* TPM_RIGHTBUTTON */,
                point.X, point.Y, 0, owner, IntPtr.Zero);
            PostMessageW(owner, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
            if (command == 1) open();
            else if (command == 2) exit();
        }
        finally { DestroyMenu(menu); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll")] private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
