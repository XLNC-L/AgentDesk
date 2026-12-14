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

    /// <summary>「专注模式」那一项：没有会话时要置灰，否则点一下会顺手把新会话建出来。</summary>
    private readonly MenuItem _pipItem;

    /// <summary>菜单打开期间盯着鼠标按键，点在菜单外面就收掉。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _watch = new()
    {
        Interval = TimeSpan.FromMilliseconds(40),
    };

    /// <summary>菜单打开那一刻的前台窗口，用来判断"前台被别人拿走了"。</summary>
    private IntPtr _openForeground;

    /// <summary>
    /// WinForms 的 NotifyIcon 不接受外部查询"图标还在不在"，
    /// 但 Shell_NotifyIconGetRect 需要 (窗口句柄, uID) 这一对，只能从内部字段取。
    /// 字段名在 .NET Framework 里是 <c>window</c> / <c>id</c>，.NET 8 里带了前缀（<c>_window</c> / <c>_id</c>），
    /// 所以按类型找、不按名字死磕；找不到就退化成不探测，不影响图标本身。
    /// </summary>
    private static readonly System.Reflection.FieldInfo? WindowField = typeof(System.Windows.Forms.NotifyIcon)
        .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        .FirstOrDefault(f => typeof(System.Windows.Forms.NativeWindow).IsAssignableFrom(f.FieldType));

    private static readonly System.Reflection.FieldInfo? IdField = typeof(System.Windows.Forms.NotifyIcon)
        .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        .FirstOrDefault(f => (f.FieldType == typeof(uint) || f.FieldType == typeof(int))
            && f.Name.Contains("id", StringComparison.OrdinalIgnoreCase));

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
            // 位置在 ShowMenu 里按光标算：托盘图标在屏幕右下角，
            // 交给 MousePoint 会因为主窗口收起来后没有有效的参照物，
            // 菜单有时会掉到屏幕左上角。
            Placement = PlacementMode.AbsolutePoint,
            StaysOpen = false,
        };

        // 和控制中心那套菜单一个底色，别在托盘上冒出一个纯白菜单。
        _menu.SetResourceReference(Control.ForegroundProperty, "AdTextPrimary");
        _menu.SetResourceReference(Control.BackgroundProperty, "AdCardBackground");

        _menu.Items.Add(Item("打开主界面", () => OpenRequested?.Invoke()));
        _pipItem = Item("专注模式（小窗）", () => FocusRequested?.Invoke());
        _menu.Items.Add(_pipItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("退出 AgentDesk", () => ExitRequested?.Invoke()));

        _menu.Opened += (_, _) => _watch.Start();
        _menu.Closed += (_, _) => _watch.Stop();
        _watch.Tick += (_, _) => WatchOutsideClick();

        BackgroundLog.Write("托盘图标已创建 · " + Describe());
    }

    /// <summary>托盘图标的登记坐标，写日志和探测都用它。</summary>
    internal string Describe()
    {
        var icon = NotifyHandle;
        return $"句柄=0x{icon.ToInt64():X} id={NotifyId} 屏={System.Windows.Forms.SystemInformation.MonitorCount}";
    }

    /// <summary>托盘图标挂在哪个消息窗口上；拿不到返回 0。</summary>
    internal IntPtr NotifyHandle
    {
        get
        {
            try
            {
                return WindowField?.GetValue(_icon) is System.Windows.Forms.NativeWindow window
                    ? window.Handle
                    : IntPtr.Zero;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }
    }

    /// <summary>托盘图标在这块窗口里的 uID；拿不到返回 0。</summary>
    internal int NotifyId
    {
        get
        {
            try
            {
                return IdField?.GetValue(_icon) switch
                {
                    uint u => (int)u,
                    int i => i,
                    _ => 0,
                };
            }
            catch
            {
                return 0;
            }
        }
    }

    /// <summary>图标真的可见着吗。WinForms 的 Visible 只表示"我打算显示"，不代表系统收下了。</summary>
    internal bool Visible
    {
        get
        {
            try
            {
                return _icon.Visible;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 重新登记一次图标。Explorer 重启或图标被系统清掉之后，靠它把图标捞回来。
    /// 先关再开：WinForms 在 Visible 已经为 true 时再赋 true 是空操作，不会重新发 NIM_ADD。
    /// </summary>
    internal bool ReAdd()
    {
        try
        {
            _icon.Visible = false;
            _icon.Visible = true;
            return _icon.Visible;
        }
        catch (Exception ex)
        {
            BackgroundLog.Write("托盘重建失败 · " + ex.GetType().Name + "：" + ex.Message);
            return false;
        }
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// 「专注模式」跟着会话状态开关。注销之后点它只会顺手把新会话建出来，
    /// 用户看到的是"我明明注销了，怎么又冒出来一个"——所以没会话就置灰。
    /// </summary>
    public void SetPipEnabled(bool enabled, string? reason = null)
    {
        if (_pipItem.IsEnabled == enabled)
        {
            return;
        }

        _pipItem.IsEnabled = enabled;
        _pipItem.ToolTip = enabled ? null : reason ?? "还没有分身会话，没有画面可看";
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

        if (Native.CursorPosition(out var point))
        {
            // GetCursorPos 给的是物理像素，WPF 这边是 DIP，按当前 DPI 换一次。
            var dpi = VisualTreeHelper.GetDpi(_owner);
            var x = point.X / dpi.DpiScaleX;
            var y = point.Y / dpi.DpiScaleY;

            _menu.Placement = PlacementMode.AbsolutePoint;
            _menu.HorizontalOffset = x;
            _menu.VerticalOffset = y;
            _menu.IsOpen = true;

            // 托盘在右下角，菜单往右下展开会掉出屏幕，量完尺寸挪到光标上方。
            _menu.UpdateLayout();
            var workArea = SystemParameters.WorkArea;
            if (_menu.ActualHeight > 0 && y + _menu.ActualHeight > workArea.Bottom)
            {
                _menu.VerticalOffset = Math.Max(workArea.Top, y - _menu.ActualHeight - 2);
            }

            if (_menu.ActualWidth > 0 && x + _menu.ActualWidth > workArea.Right)
            {
                _menu.HorizontalOffset = Math.Max(workArea.Left, x - _menu.ActualWidth);
            }
        }
        else
        {
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
        }

        // 主窗口收在托盘里的时候，这个菜单没有"活动的 owner 窗口"，
        // 系统不会替它处理「点别处就关」。把菜单自己的 popup 拿到前台，
        // 是托盘菜单一直以来的老办法（WinForms 的 ContextMenuStrip 内部也是这么做的）。
        var handle = PopupHandle();
        _openForeground = Native.ForegroundWindow();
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
    /// 兜底：菜单没有 owner 窗口，WPF 的 StaysOpen=false 落不到实处，
    /// 每隔 40 ms 看一眼鼠标键——按下了、又不在菜单矩形里，就把菜单收掉。
    /// 不用全局鼠标钩子：钩子回调跑在本进程 UI 线程上，界面一忙整台机器的鼠标都会跟着卡。
    /// </summary>
    private void WatchOutsideClick()
    {
        if (!_menu.IsOpen)
        {
            _watch.Stop();
            return;
        }

        // 一、前台被别家抢走（点了别的窗口 / 任务栏 / 桌面），直接收。
        var foreground = Native.ForegroundWindow();
        if (foreground != IntPtr.Zero && foreground != PopupHandle() && foreground != _openForeground)
        {
            _menu.IsOpen = false;
            return;
        }

        // 二、当着菜单的面按了键、又不在菜单矩形里——多半是点在菜单外的那一下没换前台。
        if (!Native.AnyMouseDown())
        {
            return;
        }

        if (!IsCursorOverMenu())
        {
            _menu.IsOpen = false;
        }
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
        public const int VkLeftButton = 0x01;
        public const int VkRightButton = 0x02;
        public const int VkMiddleButton = 0x04;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out RawPoint point);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RawRect rect);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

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

        public static bool IsPressed(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

        public static IntPtr ForegroundWindow() => GetForegroundWindow();

        /// <summary>左中右三个键当前按着任意一个。</summary>
        public static bool AnyMouseDown() =>
            IsPressed(VkLeftButton) || IsPressed(VkRightButton) || IsPressed(VkMiddleButton);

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
        _watch.Stop();
        _menu.IsOpen = false;
        _icon.Visible = false;
        _icon.Dispose();

        BackgroundLog.Write("托盘图标已销毁 · 主动 Dispose");
    }
}
