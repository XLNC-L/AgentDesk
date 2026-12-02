using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Interop;

namespace AgentDesk.Desktop;

/// <summary>
/// 右下角的托盘图标。主窗口收进来之后，这是唯一还能把它叫回来的把手。
/// <para>
/// 菜单用 WPF 的 <see cref="ContextMenu"/> 而不是 WinForms 的 ContextMenuStrip：
/// 后者是系统旧样式，右键一弹出来就和整套 Fluent 界面脱节。
/// </para>
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Window _owner;
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly ContextMenu _menu;
    private readonly MenuItem _statusItem;

    /// <summary>菜单打开期间挂上的全局鼠标钩子，点在外面那一下就能立刻收到。</summary>
    private IntPtr _hook;
    private Native.LowLevelMouseProc? _hookProc;

    private bool _disposed;

    /// <summary>单击图标：回到主界面（专注模式下就是退出专注）。</summary>
    public event Action? OpenRequested;

    /// <summary>菜单里点「专注模式」。</summary>
    public event Action? FocusRequested;

    /// <summary>菜单里点「退出」。</summary>
    public event Action? ExitRequested;

    public TrayIcon(Window owner)
    {
        _owner = owner;

        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "AgentDesk",
            Visible = true,
        };

        // 单击就回来：Win11 的图标默认收在「显示隐藏的图标」面板里，
        // 那一下点击会先把面板收掉，双击的第二下落在别处，反而收不到。
        _icon.MouseClick += OnMouseClick;

        _statusItem = new MenuItem
        {
            Header = "空闲",
            IsEnabled = false,
            FontWeight = FontWeights.SemiBold,
        };

        _menu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            PlacementTarget = owner,
            StaysOpen = false,
        };

        // 和控制中心那套菜单一个底色，别在托盘上冒出一个纯白菜单。
        _menu.SetResourceReference(Control.ForegroundProperty, "AdTextPrimary");
        _menu.SetResourceReference(Control.BackgroundProperty, "AdCardBackground");

        _menu.Items.Add(Item("打开主界面", () => OpenRequested?.Invoke()));
        _menu.Items.Add(Item("专注模式（小窗）", () => FocusRequested?.Invoke()));
        _menu.Items.Add(new Separator());
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("退出 AgentDesk", () => ExitRequested?.Invoke()));

        _menu.Opened += (_, _) => HookOutsideClick();
        _menu.Closed += (_, _) => UnhookOutsideClick();
    }

    private static object Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>主窗口收起来的时候给一句提示，只给一次。</summary>
    public void Balloon(string title, string text)
    {
        try
        {
            _icon.ShowBalloonTip(3000, title, text, System.Windows.Forms.ToolTipIcon.None);
        }
        catch
        {
            // 通知区域被系统关掉时这里会失败，不影响功能。
        }
    }

    /// <summary>托盘提示和菜单里的状态行跟着会话状态走。</summary>
    public void SetStatus(string line, string tip)
    {
        _statusItem.Header = line;

        // NotifyIcon.Text 有 63 字符上限，超了老版本直接抛异常。
        var text = "AgentDesk · " + tip;
        if (text.Length > 63)
        {
            text = text[..60] + "…";
        }

        try
        {
            _icon.Text = text;
        }
        catch
        {
            // 同上，纯粹是提示文字。
        }
    }

    private void OnMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
        {
            OpenRequested?.Invoke();
            return;
        }

        if (e.Button != System.Windows.Forms.MouseButtons.Right)
        {
            return;
        }

        // 托盘右键这一下先被 NotifyIcon 吃掉，直接弹菜单会被它自己点掉。
        // 挪到下一个消息循环再开，菜单才稳。
        Application.Current?.Dispatcher.BeginInvoke(ShowMenu);
    }

    private void ShowMenu()
    {
        _menu.IsOpen = false;
        _menu.Placement = PlacementMode.MousePoint;
        _menu.IsOpen = true;

        // 主窗口收在托盘里的时候，这个菜单没有"活动的 owner 窗口"，
        // 系统不会替它处理「点别处就关」。把菜单自己的 popup 拿到前台，
        // 是托盘菜单一直以来的老办法（WinForms 的 ContextMenuStrip 内部也是这么做的）。
        var handle = PopupHandle();
        if (!_owner.IsVisible && handle != IntPtr.Zero)
        {
            Native.SetForegroundWindow(handle);
        }
    }

    /// <summary>菜单相当于挂在它自己的 popup 窗口里，判断"点在菜单上"要靠它。</summary>
    private IntPtr PopupHandle()
    {
        if (PresentationSource.FromVisual(_menu) is HwndSource direct)
        {
            return direct.Handle;
        }

        if (VisualTreeHelper.GetParent(_menu) is Popup { Child: Visual child }
            && PresentationSource.FromVisual(child) is HwndSource source)
        {
            return source.Handle;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 菜单打开时挂全局鼠标钩子：托盘图标弹出的菜单没有 owner 窗口，
    /// WPF 的 StaysOpen=false 落不到实处，点在外面不会自己关。
    /// 钩子只在菜单开着的时候挂着，点一下就摘。
    /// </summary>
    private void HookOutsideClick()
    {
        if (_hook != IntPtr.Zero)
        {
            return;
        }

        _hookProc = OnLowLevelMouse;
        _hook = Native.SetWindowsHookEx(Native.WhMouseLl, _hookProc, Native.GetModuleHandle(null), 0);
    }

    private void UnhookOutsideClick()
    {
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _hookProc = null;
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _menu.IsOpen)
        {
            var message = wParam.ToInt32();
            var pressed = message == Native.WmLButtonDown
                || message == Native.WmRButtonDown
                || message == Native.WmMButtonDown;

            if (pressed && !IsCursorOverMenu())
            {
                // 别在钩子回调里直接改 WPF 的可视树，挪到下一轮消息循环收尾。
                Application.Current?.Dispatcher.BeginInvoke(new Action(() => _menu.IsOpen = false));
            }
        }

        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private bool IsCursorOverMenu()
    {
        if (!Native.CursorPosition(out var point))
        {
            return true;
        }

        // 优先用菜单 popup 的窗口矩形：菜单刚打开时 WPF 还没布好版，
        // 用 PointFromScreen 换算会把整块菜单判成"外面"，菜单一闪就没了。
        var handle = PopupHandle();
        if (handle != IntPtr.Zero && Native.TryGetWindowRect(handle, out var rect))
        {
            return rect.Contains(point);
        }

        // 拿不到 popup 句柄时退回 WPF 坐标，前提是布局已经完成。
        if (_menu.ActualWidth > 0 && _menu.ActualHeight > 0)
        {
            try
            {
                var origin = _menu.PointToScreen(new System.Windows.Point(0, 0));
                return point.X >= origin.X && point.Y >= origin.Y
                    && point.X <= origin.X + _menu.ActualWidth
                    && point.Y <= origin.Y + _menu.ActualHeight;
            }
            catch
            {
                // 换算不出来就当还在菜单上，宁可这次不关。
            }
        }

        return true;
    }

    private static class Native
    {
        public const int WhMouseLl = 14;
        public const int WmLButtonDown = 0x0201;
        public const int WmRButtonDown = 0x0204;
        public const int WmMButtonDown = 0x0207;

        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out RawPoint point);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RawRect rect);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string? moduleName);

        [StructLayout(LayoutKind.Sequential)]
        private struct RawPoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static bool TryGetWindowRect(IntPtr handle, out System.Windows.Rect rect)
        {
            if (GetWindowRect(handle, out var raw) && raw.Right > raw.Left)
            {
                rect = new System.Windows.Rect(raw.Left, raw.Top, raw.Right - raw.Left, raw.Bottom - raw.Top);
                return true;
            }

            rect = System.Windows.Rect.Empty;
            return false;
        }

        public static bool CursorPosition(out System.Windows.Point point)
        {
            if (GetCursorPos(out var raw))
            {
                point = new System.Windows.Point(raw.X, raw.Y);
                return true;
            }

            point = default;
            return false;
        }
    }

    private static Icon LoadIcon()
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AgentDesk.ico"));
            if (stream is not null)
            {
                using var data = stream.Stream;
                // ico 里有多档尺寸，按当前 DPI 下的小图标尺寸挑最贴的那张。
                return new Icon(data, System.Windows.Forms.SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // 资源没了也要有个图标，退回系统默认。
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnhookOutsideClick();
        _menu.IsOpen = false;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
