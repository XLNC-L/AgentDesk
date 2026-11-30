using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AgentDesk.Core.Contract;

namespace AgentDesk.Surface;

/// <summary>
/// 原生画面宿主。
/// <para>
/// 控制台（WinUI 3）自己没法直接宿主 ActiveX，所以由这个独立的小进程提供画面：
/// RDP 控件连上本机子会话后，把它的窗口 SetParent 进控制台窗口，成为一个子窗口，
/// 像素由 RDP 自己解码绘制，不经过任何抓屏或图片传输。
/// </para>
/// <para>
/// 这个进程是普通权限：连接本机子会话不需要管理员，只有创建/注销会话、拉起 Agent 需要。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "logs", "surface.log");

    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进去不影响画面。
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var parent = ParseHandle(args, "--parent");
        var width = ParseInt(args, "--w", 1200);
        var height = ParseInt(args, "--h", 700);
        var x = ParseInt(args, "--x", 0);
        var y = ParseInt(args, "--y", 0);
        var desktopWidth = ParseInt(args, "--desktop-w", 0);
        var desktopHeight = ParseInt(args, "--desktop-h", 0);

        if (parent == IntPtr.Zero)
        {
            Log("没有收到父窗口句柄，退出");
            return 2;
        }

        Log($"启动 pid={Environment.ProcessId} parent=0x{parent.ToInt64():X} rect={x},{y} {width}x{height} desktop={desktopWidth}x{desktopHeight}");

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var session = new SurfaceSession(parent, new Rectangle(x, y, width, height), desktopWidth, desktopHeight);
        Application.Run(session);
        Log("退出");
        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static IntPtr ParseHandle(string[] args, string name)
    {
        var raw = Arg(args, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return IntPtr.Zero;
        }

        return new IntPtr(Convert.ToInt64(raw.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase), 16));
    }

    private static int ParseInt(string[] args, string name, int fallback)
    {
        var raw = Arg(args, name);
        return int.TryParse(raw, out var value) ? value : fallback;
    }
}

/// <summary>
/// 原生画面窗口：一个盖在控制台画面区上的顶层窗口。
/// <para>
/// 为什么不是 SetParent 进控制台窗口：WinUI 3 的内容由 DirectComposition 合成，
/// 永远画在所有子 HWND 之上，挂进去的 RDP 控件会被整块盖成黑色（实测过）。
/// 所以改成独立顶层窗口，按控制台给的屏幕坐标精确摆到画面区上方，
/// 再加上 WS_EX_TRANSPARENT：像素照常画，鼠标事件却穿透给下面的控制台。
/// </para>
/// </summary>
internal sealed class SurfaceSession : ApplicationContext
{
    private const int GwlExStyle = -20;
    private const int GwlpHWndParent = -8;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WmAppBounds = 0x8000 + 1;
    private const int WmAppVisible = 0x8000 + 2;
    private const int WmAppPip = 0x8000 + 3;

    private readonly IntPtr _parent;
    private readonly int _desktopWidth;
    private readonly int _desktopHeight;
    private readonly RdpControl _rdp = new();

    private readonly SurfaceForm _frame = new();
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _connectTimer = new() { Interval = 350 };

    private bool _connected;
    private int _lastState = -1;
    private bool _connectStarted;
    private bool _connectFailuresReported;
    private bool _pip;

    public SurfaceSession(IntPtr parent, Rectangle bounds, int desktopWidth, int desktopHeight)
    {
        _parent = parent;
        _desktopWidth = desktopWidth;
        _desktopHeight = desktopHeight;

        _frame.Text = "AgentDesk 画面";
        _frame.FormBorderStyle = FormBorderStyle.None;
        _frame.ShowInTaskbar = false;
        _frame.StartPosition = FormStartPosition.Manual;
        _frame.BackColor = Color.Black;
        _frame.Bounds = bounds;

        _rdp.Dock = DockStyle.Fill;
        _rdp.BackColor = Color.Black;
        _frame.Controls.Add(_rdp);

        // 顶层但没有边框：只是"贴在控制台画面区上的一块玻璃"。
        // 不加 WS_EX_TRANSPARENT：跨进程的鼠标穿透系统不给，所以自己接事件再转发。
        var exStyle = GetWindowLongPtr(_frame.Handle, GwlExStyle);
        SetWindowLongPtr(_frame.Handle, GwlExStyle, exStyle | WsExNoActivate | WsExToolWindow);

        _self = this;

        _frame.Show();
        SetWindowLongPtr(_frame.Handle, GwlpHWndParent, parent.ToInt64());
        _frame.Hook = message =>
        {
            if (message.Msg == WmAppBounds)
            {
                var x = (short)(message.LParam.ToInt64() & 0xFFFF);
                var y = (short)((message.LParam.ToInt64() >> 16) & 0xFFFF);
                var width = (short)(message.WParam.ToInt64() & 0xFFFF);
                var height = (short)((message.WParam.ToInt64() >> 16) & 0xFFFF);
                if (width > 0 && height > 0)
                {
                    SetWindowPos(_frame.Handle, IntPtr.Zero, x, y, width, height,
                        SwpNoActivate | SwpNoZOrder);
                    ApplyRoundedRegion(width, height);
                }
            }
            else if (message.Msg == WmAppVisible)
            {
                var visible = message.WParam.ToInt64() != 0;
                ShowWindow(_frame.Handle, visible ? SwShowNoActivate : SwHide);
            }
            else if (message.Msg == WmAppPip)
            {
                // 画中画＝只播放画面：置顶、且不再把任何鼠标事件注入子会话。
                _pip = message.WParam.ToInt64() != 0;
                SetWindowPos(
                    _frame.Handle,
                    _pip ? HwndTopmost : HwndNotTopmost,
                    0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoActivate);
                Program.Log(_pip ? "画中画：置顶，输入已停止转发" : "画中画关闭：恢复窗口内显示与输入");
            }
        };
        Program.Log($"控件窗口 0x{_rdp.Handle.ToInt64():X}，画面窗口 0x{_frame.Handle.ToInt64():X}，owner=0x{parent.ToInt64():X}");

        _connectTimer.Tick += (_, _) =>
        {
            _connectTimer.Stop();
            Connect();
        };
        _connectTimer.Start();

        _watch.Tick += (_, _) => Tick();
        _watch.Start();
    }

    protected override void ExitThreadCore()
    {
        _watch.Stop();
        _connectTimer.Stop();
        _input.Dispose();
        base.ExitThreadCore();
    }

    private void Connect()
    {
        if (_connectStarted)
        {
            return;
        }

        _connectStarted = true;

        try
        {
            var ocx = _rdp.Ocx;
            if (ocx is null)
            {
                Program.Log("COM 对象为空，无法连接");
                return;
            }

            var width = _desktopWidth > 0 ? _desktopWidth : 2560;
            var height = _desktopHeight > 0 ? _desktopHeight : 1440;

            Set(ocx, "Server", "localhost");
            Set(ocx, "DesktopWidth", width);
            Set(ocx, "DesktopHeight", height);
            Set(ocx, "ColorDepth", 32);
            Set(ocx, "ConnectingText", "正在连接子会话…");
            Set(ocx, "DisconnectedText", "子会话已断开");

            try
            {
                var secured = Get(ocx, "SecuredSettings2");
                if (secured is not null)
                {
                    Set(secured, "KeyboardHookMode", 1);
                }
            }
            catch (Exception exception)
            {
                Program.Log("SecuredSettings2 跳过：" + exception.GetBaseException().Message);
            }

            var advanced = Get(ocx, "AdvancedSettings7") ?? Get(ocx, "AdvancedSettings2");
            if (advanced is not null)
            {
                Set(advanced, "RDPPort", 3389);
                Set(advanced, "EnableCredSspSupport", true);
                Set(advanced, "EnableWindowsKey", 1);
                Set(advanced, "SmartSizing", true);
            }

            var extended = (IMsRdpExtendedSettings)ocx;
            object flag = true;
            extended.SetProperty("ConnectToChildSession", ref flag);

            ocx.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, ocx, null,
                System.Globalization.CultureInfo.InvariantCulture);
            Program.Log($"已发起 ConnectToChildSession，桌面 {width}x{height}");
        }
        catch (Exception exception)
        {
            Program.Log("连接失败：" + exception.GetBaseException());
            _connectStarted = false;
            if (_connectFailuresReported)
            {
                return;
            }

            _connectFailuresReported = true;
        }
    }

    private void Tick()
    {
        if (!IsWindow(_parent))
        {
            Program.Log("父窗口已销毁，退出");
            ExitThread();
            return;
        }

        try
        {
            var ocx = _rdp.Ocx;
            if (ocx is null)
            {
                return;
            }

            var state = ReadState(ocx);
            if (state != _lastState)
            {
                _lastState = state;
                Program.Log($"Connected={state}");
            }

            if (state != 1)
            {
                return;
            }

            if (!_connected)
            {
                _connected = true;
                Program.Log("子会话已连上（Connected=1）");
            }

            // RDP 的 Input Capture Window 一开着就会把整机键鼠吸进 RDP 管道，
            // 输入我们走 Agent 注入，所以它必须始终关着。
            var input = FindInputCaptureWindow(_rdp.Handle);
            if (input != IntPtr.Zero && IsWindowEnabled(input))
            {
                EnableWindow(input, false);
                Program.Log($"已屏蔽 Input Capture Window 0x{input.ToInt64():X}");
            }

            // 让整个 RDP 控件连子窗口的鼠标都转给我们：控件自己已经把 Input Capture 关了，
            // 不会把事件送进远端，所以这里拦下来算坐标，交给 Host 走 Agent 注入。
            InstallInputHook(_rdp.Handle);
        }
        catch (Exception exception)
        {
            Program.Log("轮询异常：" + exception.GetBaseException().Message);
        }
    }

    private static int ReadState(object ocx)
    {
        try
        {
            var state = Get(ocx, "Connected");
            return state is null ? -1 : Convert.ToInt32(state, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>把画面窗口裁成圆角，和控制台画面区的 WinUI 圆角对齐。</summary>
    private void ApplyRoundedRegion(int width, int height)
    {
        const int radius = 16;
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius);
        if (region == IntPtr.Zero)
        {
            return;
        }

        // SetWindowRgn 成功后区域归系统所有，不能再 DeleteObject。
        if (SetWindowRgn(_frame.Handle, region, true) == 0)
        {
            DeleteObject(region);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

    /// <summary>把控件和它的所有子窗口都挂上同一个鼠标转发 WNDPROC。</summary>
    private void InstallInputHook(IntPtr root)
    {
        InstallInputHookOn(root);
        EnumChildWindows(root, (handle, _) =>
        {
            InstallInputHookOn(handle);
            return true;
        }, IntPtr.Zero);
    }

    private static readonly Dictionary<IntPtr, IntPtr> OldProcs = new();
    private static readonly HashSet<IntPtr> Hooked = new();
    private static SurfaceSession? _self;

    // 必须用静态字段把委托钉住，否则 GC 一收，WNDPROC 就指向野指针。
    private static readonly WndProcDelegate HookDelegate = HookProc;

    private static void InstallInputHookOn(IntPtr window)
    {
        if (window == IntPtr.Zero || Hooked.Contains(window))
        {
            return;
        }

        var newProc = Marshal.GetFunctionPointerForDelegate(HookDelegate);
        var oldProc = SetWindowLongPtrWndProc(window, GwlWndProc, newProc);
        if (oldProc != IntPtr.Zero)
        {
            OldProcs[window] = oldProc;
            Hooked.Add(window);
        }
    }

    private static IntPtr HookProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            _self?.HandleMouse(window, message, wParam, lParam);
        }
        catch (Exception exception)
        {
            Program.Log("转发鼠标失败：" + exception.GetBaseException().Message);
        }

        return OldProcs.TryGetValue(window, out var oldProc)
            ? CallWindowProc(oldProc, window, message, wParam, lParam)
            : DefWindowProc(window, message, wParam, lParam);
    }

    private const int GwlWndProc = -4;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMouseWheel = 0x020A;

    private readonly InputForwarder _input = new();

    /// <summary>把画面窗口里的鼠标事件换算成子会话坐标，再交给后台线程注入。</summary>
    private void HandleMouse(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        // 画中画是"只播放画面"：这一层就把输入掐掉，一个事件都不往后走。
        if (_pip)
        {
            return;
        }

        var point = message == WmMouseWheel
            ? ScreenPoint()
            : ToFramePoint(window, lParam);

        var desktopWidth = _desktopWidth > 0 ? _desktopWidth : _frame.ClientSize.Width;
        var desktopHeight = _desktopHeight > 0 ? _desktopHeight : _frame.ClientSize.Height;
        var client = _frame.ClientSize;
        if (client.Width <= 0 || client.Height <= 0)
        {
            return;
        }

        var x = (int)Math.Round(point.X * (double)desktopWidth / client.Width);
        var y = (int)Math.Round(point.Y * (double)desktopHeight / client.Height);
        x = Math.Clamp(x, 0, desktopWidth - 1);
        y = Math.Clamp(y, 0, desktopHeight - 1);

        switch (message)
        {
            case WmMouseMove:
                // 不节流也不等待：只更新"最新位置"，由后台线程按链路能力发，
                // 这里一点点阻塞都会变成 RDP 绘制卡顿。
                _input.Move(x, y);
                break;

            case WmLButtonDown:
            case WmRButtonDown:
                _input.Move(x, y);
                _input.Send("agentClick",
                    new { x, y, button = message == WmLButtonDown ? "left" : "right" });
                break;

            case WmLButtonUp:
            case WmRButtonUp:
                // 点完把控制台拉回前台，键盘才继续落在控制台的键盘中转框里。
                SetForegroundWindow(_parent);
                break;

            case WmMouseWheel:
                var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                _input.Send("agentWheel", new { x, y, delta });
                break;
        }
    }

    private Point ToFramePoint(IntPtr window, IntPtr lParam)
    {
        var x = (int)(lParam.ToInt64() & 0xFFFF);
        var y = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
        var point = new Point(x, y);
        MapWindowPoints(window, _frame.Handle, ref point, 1);
        return point;
    }

    private Point ScreenPoint()
    {
        GetCursorPos(out var point);
        ScreenToClient(_frame.Handle, ref point);
        return new Point(point.X, point.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrWndProc(IntPtr window, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref Point points, int count);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr window, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    private delegate IntPtr WndProcDelegate(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static IntPtr FindInputCaptureWindow(IntPtr root)
    {
        var found = IntPtr.Zero;
        EnumChildWindows(root, (handle, _) =>
        {
            var text = new StringBuilder(256);
            GetWindowText(handle, text, text.Capacity);
            if (text.ToString().Contains("Input Capture", StringComparison.OrdinalIgnoreCase))
            {
                found = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static void Set(object target, string name, object value) =>
        target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value },
            System.Globalization.CultureInfo.InvariantCulture);

    private static object? Get(object target, string name)
    {
        try
        {
            return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null,
                System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private const int SwpNoActivate = 0x0010;
    private const int SwpNoZOrder = 0x0004;
    private const int SwpNoMove = 0x0002;
    private const int SwpNoSize = 0x0001;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, int flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr value);

    private static long GetWindowLongPtr(IntPtr window, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(window, index).ToInt64() : GetWindowLong(window, index);

    private static void SetWindowLongPtr(IntPtr window, int index, long value)
    {
        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(window, index, new IntPtr(value));
        }
        else
        {
            SetWindowLong(window, index, (int)value);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr window, bool enable);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr parameter);

    private delegate bool EnumChildProc(IntPtr window, IntPtr parameter);
}

[ComImport]
[Guid("302D8188-0052-4807-806A-362B628F9AC5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    void SetProperty(
        [In, MarshalAs(UnmanagedType.BStr)] string propertyName,
        [In, MarshalAs(UnmanagedType.Struct)] ref object value);

    [return: MarshalAs(UnmanagedType.Struct)]
    object GetProperty([In, MarshalAs(UnmanagedType.BStr)] string propertyName);
}

/// <summary>能被控制台"遥控"位置的窗体：控制台通过消息告诉它摆到哪、显示还是隐藏。</summary>
internal sealed class SurfaceForm : Form
{
    public Action<Message>? Hook { get; set; }

    protected override void WndProc(ref Message message)
    {
        Hook?.Invoke(message);
        base.WndProc(ref message);
    }
}

/// <summary>MsRdpClient10（非脚本化版本）。用 CLSID 直接宿主，不需要类型库或 AxImp。</summary>
internal sealed class RdpControl : AxHost
{
    public const string Clsid = "A0C63C30-F08D-4AB4-907C-34905D770C7D";

    public RdpControl() : base(Clsid)
    {
    }

    public object? Ocx => GetOcx();
}
