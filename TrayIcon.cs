using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SPWare.VirtualSoundCanvas
{
    /// <summary>
    /// 알림 영역(트레이) 아이콘. WinForms를 끌어들이지 않으려고 Shell_NotifyIcon을 직접 부른다.
    /// 아이콘을 누르면 Activate, 오른쪽 단추 메뉴의 [열기]는 Activate, [종료]는 ExitRequested.
    /// 메시지는 메인 창과 별개인 메시지 전용 창으로 받아서, 메인 창이 숨겨져 있어도 동작한다.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        private const int WM_APP_TRAY = 0x8001;          // WM_APP + 1
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_NULL = 0x0000;
        private const uint NIM_ADD = 0, NIM_DELETE = 2;
        private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
        private const uint TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100;
        private const uint MF_STRING = 0;
        private const int CmdOpen = 1, CmdExit = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
        [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);

        private readonly HwndSource _window;
        private readonly string _tooltip, _openText, _exitText;
        private readonly System.Drawing.Icon? _icon;
        private readonly uint _taskbarCreated;
        private bool _shown;
        private bool _disposed;

        public event Action? Activate;
        public event Action? ExitRequested;

        public TrayIcon(string tooltip, string openText, string exitText)
        {
            _tooltip = tooltip.Length > 120 ? tooltip.Substring(0, 120) : tooltip;
            _openText = openText;
            _exitText = exitText;
            try { _icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? ""); } catch { }
            _icon ??= System.Drawing.SystemIcons.Application;
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");   // 탐색기가 다시 시작되면 아이콘을 다시 넣는다
            _window = new HwndSource(new HwndSourceParameters("SPWareTrayWindow")
            {
                Width = 0,
                Height = 0,
                ParentWindow = new IntPtr(-3),   // HWND_MESSAGE: 화면에 안 보이는 메시지 전용 창
                WindowStyle = 0,
            });
            _window.AddHook(WndProc);
        }

        private NOTIFYICONDATA Data() => new()
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _window.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = _icon!.Handle,
            szTip = _tooltip,
            szInfo = "",
            szInfoTitle = "",
        };

        public void Show()
        {
            if (_shown || _disposed) return;
            var d = Data();
            _shown = Shell_NotifyIcon(NIM_ADD, ref d);
        }

        public void Hide()
        {
            if (!_shown) return;
            var d = Data();
            Shell_NotifyIcon(NIM_DELETE, ref d);
            _shown = false;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_APP_TRAY)
            {
                int mouse = lParam.ToInt32() & 0xFFFF;
                if (mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK) Activate?.Invoke();
                else if (mouse == WM_RBUTTONUP) ShowMenu();
                handled = true;
            }
            else if (_taskbarCreated != 0 && (uint)msg == _taskbarCreated && _shown)
            {
                _shown = false;
                Show();
            }
            return IntPtr.Zero;
        }

        private void ShowMenu()
        {
            IntPtr menu = CreatePopupMenu();
            try
            {
                AppendMenu(menu, MF_STRING, new UIntPtr(CmdOpen), _openText);
                AppendMenu(menu, MF_STRING, new UIntPtr(CmdExit), _exitText);
                GetCursorPos(out var p);
                SetForegroundWindow(_window.Handle);   // 이걸 안 하면 메뉴 밖을 눌러도 메뉴가 안 닫힌다
                uint cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, p.X, p.Y, _window.Handle, IntPtr.Zero);
                PostMessage(_window.Handle, WM_NULL, IntPtr.Zero, IntPtr.Zero);
                if (cmd == CmdOpen) Activate?.Invoke();
                else if (cmd == CmdExit) ExitRequested?.Invoke();
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            Hide();
            _disposed = true;
            _window.Dispose();
        }
    }
}
