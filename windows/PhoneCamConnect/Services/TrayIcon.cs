using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Localization = PhoneCamConnect.Services.Localization;

namespace PhoneCamConnect.Services;

/// Pure Win32 Shell_NotifyIconW system tray helper (zero WinForms dependency/ambiguity).
public sealed class TrayIcon : IDisposable
{
    private const int WmTrayCallback = 0x8000 + 47; // WM_APP + 47
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int NimAdd = 0x00000000;
    private const int NimModify = 0x00000001;
    private const int NimDelete = 0x00000002;
    private const int NifMessage = 0x00000001;
    private const int NifIcon = 0x00000002;
    private const int NifTip = 0x00000004;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;

    private const uint CmdShow = 1001;
    private const uint CmdToggleStream = 1002;
    private const uint CmdSnapshot = 1003;
    private const uint CmdExit = 1004;

    private HwndSource? _hwndSource;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? ToggleStreamRequested;
    public event Action? SnapshotRequested;
    public event Action? ExitRequested;

    public Func<bool> IsStreamingProvider { get; set; } = () => false;

    public void Attach(Window window, string tooltip = "PhoneCam Connect")
    {
        var helper = new WindowInteropHelper(window);
        var hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        _hIcon = LoadAppIcon();
        var data = CreateNotifyData(hwnd, tooltip);
        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    public void UpdateTooltip(Window window, string tooltip)
    {
        if (!_added || _disposed) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var data = CreateNotifyData(hwnd, tooltip);
        data.uFlags = NifTip;
        Shell_NotifyIconW(NimModify, ref data);
    }

    private NOTIFYICONDATAW CreateNotifyData(IntPtr hwnd, string tooltip) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = hwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayCallback,
        hIcon = _hIcon,
        szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip
    };

    private static IntPtr LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var h = ExtractIconW(IntPtr.Zero, exe, 0);
                if (h != IntPtr.Zero && h != new IntPtr(1))
                    return h;
            }
        }
        catch { }
        return LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION fallback
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayCallback)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == WmLButtonDblClk)
            {
                ShowRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                ShowContextMenu(hwnd);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MfString, CmdShow, Localization.T("tray_show"));
            AppendMenuW(menu, MfString, CmdToggleStream,
                IsStreamingProvider() ? Localization.T("tray_stop") : Localization.T("tray_start"));
            AppendMenuW(menu, MfString, CmdSnapshot, Localization.T("tray_snapshot"));
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdExit, Localization.T("tray_exit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, hwnd, IntPtr.Zero);
            switch (cmd)
            {
                case CmdShow: ShowRequested?.Invoke(); break;
                case CmdToggleStream: ToggleStreamRequested?.Invoke(); break;
                case CmdSnapshot: SnapshotRequested?.Invoke(); break;
                case CmdExit: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added && _hwndSource is not null)
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwndSource.Handle,
                uID = 1
            };
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);
}
