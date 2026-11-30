using System.Drawing.Drawing2D;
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
    private const int WmAppRestore = 0x8000 + 4;
    private const int WmAppBadge = 0x8000 + 5;   // 控制台 → 画面：状态层开关/位置

    // 画中画的可塑范围：始终 16:9，宽 480–1600（高 270–900）。再小看不清里面，再大就盖满屏幕。
    private const int PipMinWidth = 480;
    private const int PipMaxWidth = 1600;

    /// <summary>拖动边缘的判定宽度：贴着画面外沿 10 像素以内算改大小，往里算搬窗口。</summary>
    private const int PipEdgeBand = 10;

    /// <summary>按下之后指针要挪过这么远才算拖动，否则当普通点击。</summary>
    private const int PipDragThreshold = 5;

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

    private enum DragKind { None, Pending, Move, Resize }

    // 悬停时盖在画面上的两层：dim 是半透明黑（压暗画面、接鼠标），bar 是右上角那颗「恢复原样」。
    private readonly PipDim _dim = new();
    private readonly PipBar _bar = new();
    private readonly System.Windows.Forms.Timer _hover = new() { Interval = 220 };
    private DragKind _drag;
    private int _dragEdges;          // 位标记：1 左、2 右、4 上、8 下
    private bool _suppressBar;       // 正在拖：浮层先别冒出来
    private Point _dragStart;
    private Rectangle _dragBounds;
    private int _rdpResizes;         // 画面控件被改过几次尺寸（用来证明拖拽期间不再反复重拉伸）
    private readonly AgentBadge _badge = new();
    private readonly System.Windows.Forms.Timer _status = new() { Interval = 500 };
    private readonly IpcClient _statusClient = new();
    private volatile bool _statusBusy;   // 上一次 status 还没回来，别叠着发
    private bool _badgeOn = true;    // 画中画里显不显示 agent 状态层
    private int _badgeCorner;        // 0 左上、1 左下
    private string _badgeText = "";
    private bool _badgeBusy;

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
        _rdp.SizeChanged += (_, _) => _rdpResizes++;
        _frame.Controls.Add(_rdp);
        BuildPipOverlay();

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
                // 画中画＝独立的一扇小窗：控制台会把自己藏起来，所以这里必须切断 owner 关系，
                // 否则 owner 一隐藏，这扇窗跟着一起消失。
                _pip = message.WParam.ToInt64() != 0;
                _suppressBar = false;
                ThawRdp();
                if (_pip)
                {
                    SetWindowLongPtr(_frame.Handle, GwlpHWndParent, 0);
                    SetWindowPos(_frame.Handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    PlaceBar();
                    ShowOverlay(true);
                    Program.Log("画中画：独立置顶小窗，悬停出「恢复原样」、贴边可缩放（输入不转发）");
                }
                else
                {
                    ShowOverlay(false);
                    _drag = DragKind.None;
                    _dragEdges = 0;
                    ReleaseCapture();
                    SetWindowPos(_frame.Handle, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    SetWindowLongPtr(_frame.Handle, GwlpHWndParent, parent.ToInt64());
                    Program.Log("画中画关闭：回到控制台，恢复输入转发");
                }

                UpdateBadgeVisible();
            }
            else if (message.Msg == WmAppBadge)
            {
                _badgeOn = (message.WParam.ToInt64() & 1) != 0;
                _badgeCorner = (int)((message.WParam.ToInt64() >> 1) & 1);
                PlaceBadge();
                UpdateBadgeVisible();
                Program.Log($"状态层：{(_badgeOn ? "开" : "关")}，位置 {(_badgeCorner == 0 ? "左上" : "左下")}");
            }
        };
        Program.Log($"控件窗口 0x{_rdp.Handle.ToInt64():X}，画面窗口 0x{_frame.Handle.ToInt64():X}，owner=0x{parent.ToInt64():X}");

        // 鼠标一落到画面上就把「恢复原样」浮层亮出来，移出去再收起来。
        _hover.Tick += (_, _) => TrackHover();
        _hover.Start();

        _status.Tick += (_, _) => RefreshBadge();
        _status.Start();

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
        _hover.Stop();
        _input.Dispose();
        base.ExitThreadCore();
    }

    /// <summary>
    /// 悬停时的两层叠加：<c>_dim</c> 是压在画面上的一层半透明黑，顺便接住鼠标（搬窗口、拖边）；
    /// <c>_bar</c> 是右上角那颗自绘的「恢复原样」。两层都是 WS_EX_LAYERED 子窗口，
    /// 这样半透明是真的叠在 RDP 画面上，而不是叠在窗体背景上变成一块死黑。
    /// </summary>
    private void BuildPipOverlay()
    {
        _dim.Dock = DockStyle.Fill;
        _dim.Visible = false;
        _frame.Controls.Add(_dim);
        _dim.BringToFront();

        _dim.MouseDown += (_, _) => BeginPipDrag();
        _dim.MouseMove += (_, _) => PipPointerMove();
        _dim.MouseUp += (_, _) => EndPipDrag();

        _bar.Visible = false;
        _bar.Cursor = Cursors.Hand;
        _frame.Controls.Add(_bar);
        _bar.BringToFront();

        _bar.Click += (_, _) =>
        {
            Program.Log("画中画：用户点了「恢复原样」");
            ShowOverlay(false);
            PostMessage(_parent, WmAppRestore, IntPtr.Zero, IntPtr.Zero);
        };

        // 状态层：贴在画面角上的小胶囊，只显示、不接鼠标（拖边/搬窗口的落点要穿过去）。
        _badge.Visible = false;
        _frame.Controls.Add(_badge);
        _badge.BringToFront();
    }

    /// <summary>状态层摆到指定角落：左上/左下，留 12px 边距。</summary>
    private void PlaceBadge()
    {
        var size = _badge.Measure();
        var left = 12;
        var top = _badgeCorner == 0 ? 12 : Math.Max(12, _frame.ClientSize.Height - size.Height - 12);
        _badge.Bounds = new Rectangle(left, top, size.Width, size.Height);
    }

    private void UpdateBadgeVisible()
    {
        var show = _pip && _badgeOn;
        if (_badge.Visible == show)
        {
            return;
        }

        if (show)
        {
            PlaceBadge();
            _badge.BringToFront();
        }

        _badge.Visible = show;
    }

    /// <summary>
    /// 每 500 ms 问一次 Host 的 <c>status</c>，把它记的"最近动态"画到角标上。
    /// <para>
    /// 走 IPC 而不是读 <c>host.log</c>：日志里高频的 <c>agentMove</c> / <c>agentWheel</c>
    /// 根本不落盘，读日志永远只能看到"上一次点击"，显示不出"正在移动鼠标"。
    /// </para>
    /// <para>
    /// 这里只在画中画 + 状态层开着时才跑，平时一个请求都不发。查询丢到后台线程，
    /// Host 卡住也不会把 RDP 的绘制线程一起拖住（<see cref="_statusBusy"/> 防止叠着发）。
    /// </para>
    /// </summary>
    private void RefreshBadge()
    {
        if (!_pip || !_badgeOn || _statusBusy || !_badge.IsHandleCreated)
        {
            return;
        }

        _statusBusy = true;
        Task.Run(() =>
        {
            string? command = null;
            var commandAt = 0L;
            string? action = null;
            var actionAt = 0L;

            try
            {
                var status = _statusClient.Send<StatusDto>(Commands.Status);
                command = status.LastCommand;
                commandAt = status.LastCommandAtUnixMs;
                action = status.LastAction;
                actionAt = status.LastActionAtUnixMs;
            }
            catch
            {
                // Host 没跑 / 正在重启：当作没有动态，下一轮再问。
            }

            try
            {
                _frame.BeginInvoke(new Action(() =>
                {
                    _statusBusy = false;
                    ApplyActivity(command, commandAt, action, actionAt);
                }));
            }
            catch
            {
                // 窗口已经关了，忽略。
            }
        });
    }

    /// <summary>把最近动态翻成一句话。刻意不放坐标，一行就够。</summary>
    private void ApplyActivity(string? command, long commandAt, string? action, long actionAt)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var actionAge = AgeOf(actionAt, now);
        var anyAge = AgeOf(commandAt, now);

        string text;
        bool busy;

        if (!string.IsNullOrEmpty(action) && actionAge < TimeSpan.FromSeconds(20))
        {
            busy = true;
            text = $"分身 · 正在{Verb(action)} · {Ago(actionAge)}";
        }
        else if (!string.IsNullOrEmpty(command) && anyAge < TimeSpan.FromSeconds(20))
        {
            busy = true;
            text = $"分身 · 工作中 · {Ago(anyAge)}";
        }
        else if (!string.IsNullOrEmpty(action))
        {
            busy = false;
            text = $"分身 · 待命 · 上次{Verb(action)} · {Ago(actionAge)}";
        }
        else
        {
            busy = false;
            text = "分身 · 空闲";
        }

        if (text != _badgeText || busy != _badgeBusy)
        {
            _badgeText = text;
            _badgeBusy = busy;
            _badge.SetContent(text, busy);
            PlaceBadge();
        }
    }

    private static TimeSpan AgeOf(long unixMs, long nowMs)
        => unixMs <= 0 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(Math.Max(0, nowMs - unixMs));

    /// <summary>命令名翻成人话。上下文里"分身"已经说清楚了在哪儿，这里只说做了什么。</summary>
    private static string Verb(string command) => command switch
    {
        Commands.AgentClick => "点击",
        Commands.AgentType => "输入文字",
        Commands.AgentKey => "按键",
        Commands.AgentMove => "移动鼠标",
        Commands.AgentWheel => "滚动",
        Commands.AgentCapture => "截屏",
        Commands.Snapshot => "截屏",
        Commands.AgentShell => "启动程序",
        Commands.Start => "启动分身",
        Commands.Logoff => "注销分身",
        Commands.EnvironmentFix => "修复环境",
        _ => command,
    };

    private static string Ago(TimeSpan age)
    {
        if (age == TimeSpan.MaxValue) return "";
        if (age.TotalSeconds < 2) return "刚刚";
        if (age.TotalSeconds < 60) return $"{(int)age.TotalSeconds} 秒前";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes} 分钟前";
        return $"{(int)age.TotalHours} 小时前";
    }

    private void ShowOverlay(bool show)
    {
        if (_dim.Visible == show && _bar.Visible == show)
        {
            return;
        }

        if (show)
        {
            PlaceBar();
            _dim.Visible = true;
            _bar.Visible = true;
            _bar.BringToFront();
        }
        else
        {
            _bar.Visible = false;
            _dim.Visible = false;
        }
    }

    /// <summary>「恢复原样」贴在右上角，离边 12 像素；窗口一缩放就重新贴一次。</summary>
    private void PlaceBar()
    {
        var client = _frame.ClientSize;
        _bar.Size = PipBar.Size_;
        _bar.Location = new Point(Math.Max(8, client.Width - _bar.Width - 12), 12);
        _bar.BringToFront();
    }

    private void TrackHover()
    {
        // 兜底：万一鼠标在窗口外松开（没收到 MouseUp），别让画面停在拖动中的旧尺寸。
        if (_drag == DragKind.None)
        {
            ThawRdp();
        }

        if (!_pip || _suppressBar)
        {
            return;
        }

        ShowOverlay(_frame.Bounds.Contains(Cursor.Position));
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
        // 画中画里，鼠标只用来搬这扇窗、拖边改大小，一个事件都不往子会话送。
        if (_pip)
        {
            HandlePipMouse(window, message, wParam);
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

    /// <summary>
    /// 画中画里的鼠标只有两种用途：拖画面搬窗口、贴着边拖改大小。左键之外一律不理。
    /// 两条入口（画面上那层遮罩，以及遮罩还没出来时直接落在 RDP 控件上的事件）都走这三个方法。
    /// </summary>
    private void HandlePipMouse(IntPtr window, int message, IntPtr wParam)
    {
        switch (message)
        {
            case WmMouseMove:
                PipPointerMove();
                break;

            case WmLButtonDown:
                BeginPipDrag();
                break;

            case WmLButtonUp:
                EndPipDrag();
                break;
        }
    }

    /// <summary>
    /// 拖边改大小的整段过程里把 RDP 控件钉在原地。它每改一次尺寸就得把 2560×1440 的帧
    /// 重拉伸一遍，跟不上鼠标就排队，松手之后还在慢慢补——所以干脆一次都不给它改，
    /// 松手才拉到位（一次重拉伸，瞬间就准）。
    /// </summary>
    private void FreezeRdp()
    {
        _rdpResizes = 0;
        _rdp.Dock = DockStyle.None;
        _rdp.Bounds = new Rectangle(0, 0, _frame.ClientSize.Width, _frame.ClientSize.Height);
    }

    /// <summary>把画面控件恢复到"铺满画面窗口"，这一步会按最终尺寸重拉伸一次。</summary>
    private void ThawRdp()
    {
        if (_rdp.Dock != DockStyle.Fill)
        {
            _rdp.Dock = DockStyle.Fill;
        }
    }

    /// <summary>按下只记位置，等指针真的挪开几个像素才认成拖动——不然一次普通点击也会把窗口带跑。</summary>
    private void BeginPipDrag()
    {
        _dragStart = Cursor.Position;
        _dragBounds = _frame.Bounds;
        _dragEdges = Edges(ScreenPoint());
        _drag = DragKind.Pending;

        // 捕获设在遮罩上：拖到窗口外面指针也不会丢。
        _dim.Capture = true;
    }

    private void PipPointerMove()
    {
        var point = ScreenPoint();

        if (_drag == DragKind.None)
        {
            UpdatePipCursor(point);
            return;
        }

        if (_drag == DragKind.Pending)
        {
            var moved = Math.Abs(Cursor.Position.X - _dragStart.X)
                        + Math.Abs(Cursor.Position.Y - _dragStart.Y);
            if (moved < PipDragThreshold)
            {
                return;
            }

            _drag = _dragEdges != 0 ? DragKind.Resize : DragKind.Move;

            if (_drag == DragKind.Resize)
            {
                FreezeRdp();
            }

            // 拖的时候先把「恢复原样」收起来：它贴在右上角，正好压在角上那条缩放区，
            // 松手落在它上面还会误触。遮罩本身留着——它在最上面，收了就没法继续拖。
            _bar.Visible = false;
            _suppressBar = true;
            Program.Log($"画中画拖拽开始：{(_drag == DragKind.Resize ? "改大小" : "搬窗口")} edges={_dragEdges}");
        }

        DragPip(point);
    }

    private void EndPipDrag()
    {
        if (_drag == DragKind.None)
        {
            return;
        }

        if (_drag != DragKind.Pending)
        {
            Program.Log($"画中画尺寸/位置：{_frame.Bounds.X},{_frame.Bounds.Y} {_frame.Bounds.Width}×{_frame.Bounds.Height}");
        }

        _drag = DragKind.None;
        _dragEdges = 0;
        _suppressBar = false;
        _dim.Capture = false;

        // 松手：遮罩回到 58%，尺寸提示撤掉，画面一次到位。
        _dim.SetAlpha(PipDim.DimAlpha);
        _dim.SetCaption("");
        _dim.Refresh();
        ThawRdp();
        Program.Log($"画面控件改尺寸 {_rdpResizes} 次（一次拖拽应当只重拉伸 1 次）");
    }

    /// <summary>返回贴着的边：1 左、2 右、4 上、8 下，0 表示在画面中间。</summary>
    private int Edges(Point client)
    {
        var size = _frame.ClientSize;
        var edges = 0;
        if (client.X <= PipEdgeBand) edges |= 1;
        if (client.X >= size.Width - PipEdgeBand) edges |= 2;
        if (client.Y <= PipEdgeBand) edges |= 4;
        if (client.Y >= size.Height - PipEdgeBand) edges |= 8;
        return edges;
    }

    private void UpdatePipCursor(Point client)
    {
        var edges = Edges(client);
        var left = (edges & 1) != 0;
        var right = (edges & 2) != 0;
        var top = (edges & 4) != 0;
        var bottom = (edges & 8) != 0;

        Cursor cursor;
        if (left && top) cursor = Cursors.SizeNWSE;
        else if (right && bottom) cursor = Cursors.SizeNWSE;
        else if (right && top) cursor = Cursors.SizeNESW;
        else if (left && bottom) cursor = Cursors.SizeNESW;
        else if (left || right) cursor = Cursors.SizeWE;
        else if (top || bottom) cursor = Cursors.SizeNS;
        else cursor = Cursors.Default;

        if (!ReferenceEquals(_dim.Cursor, cursor))
        {
            // 遮罩在上面，光标状态归它管；只改 Control.Cursor 要等下一次 WM_SETCURSOR 才生效，
            // 所以顺手把当前光标也切过去，贴边时立刻能看到双箭头。
            _dim.Cursor = cursor;
            _rdp.Cursor = cursor;
            Cursor.Current = cursor;
        }
    }

    private void DragPip(Point client)
    {
        var current = Cursor.Position;
        var dx = current.X - _dragStart.X;
        var dy = current.Y - _dragStart.Y;
        var area = Screen.FromPoint(current).WorkingArea;

        if (_drag == DragKind.Move)
        {
            var x = Math.Clamp(_dragBounds.X + dx, area.Left, Math.Max(area.Left, area.Right - _dragBounds.Width));
            var y = Math.Clamp(_dragBounds.Y + dy, area.Top, Math.Max(area.Top, area.Bottom - _dragBounds.Height));
            SetWindowPos(_frame.Handle, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate);
            _dim.Refresh();
            return;
        }

        // 只按宽算，高永远跟 9:16 走——拉伸变形的话画面里的字就没法看了。
        var target = _dragBounds.Width;
        if ((_dragEdges & 2) != 0) target += dx;
        if ((_dragEdges & 1) != 0) target -= dx;
        if ((_dragEdges & 12) != 0)
        {
            var height0 = _dragBounds.Height;
            if ((_dragEdges & 8) != 0) height0 += dy;
            if ((_dragEdges & 4) != 0) height0 -= dy;
            target = (int)Math.Round(height0 * 16.0 / 9.0);
        }

        // 上限不光看 1600：抓左右边时对边钉住，余量就是那条固定边到屏幕边的距离；
        // 只抓上下边时横向不钉死，只要求整块能放进屏幕，出屏了再往回推。
        int upper;
        if ((_dragEdges & 1) != 0) upper = Math.Min(PipMaxWidth, _dragBounds.Right - area.Left);
        else if ((_dragEdges & 2) != 0) upper = Math.Min(PipMaxWidth, area.Right - _dragBounds.X);
        else upper = Math.Min(PipMaxWidth, area.Width);

        var width = Math.Clamp(target, PipMinWidth, Math.Max(PipMinWidth, upper));
        var height = (int)Math.Round(width * 9.0 / 16.0);

        // 横向：抓左/右边时对边钉住、被抓的边跟手；只抓上下边时原地长，放不下才往里推。
        int left;
        if ((_dragEdges & 1) != 0) left = _dragBounds.Right - width;
        else if ((_dragEdges & 2) != 0) left = _dragBounds.X;
        else left = Math.Clamp(_dragBounds.X, area.Left, Math.Max(area.Left, area.Right - width));

        left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - width));

        // 竖向必须让被抓的那条边跟着鼠标：抓上边就钉住底边、抓下边就钉住上边，
        // 否则拖上边时窗口反而往下长，看起来像绕着对角缩放。
        // 只抓左右边时高是被比例带大的，就绕竖直中线对称长，读起来是"缩放"而不是"斜着跑"。
        int top;
        if ((_dragEdges & 4) != 0) top = _dragBounds.Bottom - height;
        else if ((_dragEdges & 8) != 0) top = _dragBounds.Y;
        else top = _dragBounds.Top + (_dragBounds.Height / 2) - (height / 2);

        top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - height));

        if (_frame.Bounds.Width != width || _frame.Bounds.Height != height)
        {
            ApplyRoundedRegion(width, height);
            PlaceBar();
        }

        // RDP 控件重画跟不上鼠标（它要按新尺寸重新拉伸 2560×1440 的画面，一步比一步慢，
        // 看起来就是画面在"慢慢放大缩小"）。所以拖的时候用近乎全黑的板子把画面盖住，
        // 只在中间显示当前尺寸，松手直接把最终尺寸一次到位——画面永远一次就准。
        _dim.SetAlpha(PipDim.SolidAlpha);
        _dim.SetCaption($"{width} × {height}");

        SetWindowPos(_frame.Handle, HwndTopmost, left, top, width, height, SwpNoActivate);

        // 遮罩是分层子窗口：跟着窗口缩放时系统会把旧内容拉伸糊上来（一条条横向条纹），
        // 所以每次改完尺寸都让它整块重画一次。只填一块黑 + 几条线，代价可以忽略。
        _dim.Bounds = new Rectangle(0, 0, width, height);
        _dim.Refresh();

        if (_badge.Visible)
        {
            PlaceBadge();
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

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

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

/// <summary>给子窗口开 WS_EX_LAYERED 并设整体透明度：这样半透明才是叠在 RDP 画面上，而不是叠在窗体背景上。</summary>
internal static class Layered
{
    public const int WsExLayered = 0x00080000;
    private const int LwaAlpha = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);

    public static void Enable(IntPtr window, byte alpha) => SetLayeredWindowAttributes(window, 0, alpha, LwaAlpha);
}

internal static class Shapes
{
    public static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0 || bounds.Width <= d || bounds.Height <= d)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// 悬停时压在画面上的一层半透明黑：把画面压暗、把注意力引到操作上，顺便接住鼠标
/// （画中画里鼠标只用来搬窗口和拖边）。四周画一圈细边、四角画短记号，
/// 明示"贴边可以按住改大小"。
/// </summary>
internal sealed class PipDim : Control
{
    public const byte DimAlpha = 150;

    /// <summary>拖边改大小时用的不透明度：全黑，把画面完全盖住（画面跟不上鼠标，干脆别露）。</summary>
    public const byte SolidAlpha = 255;

    private readonly Font _font = new("Microsoft YaHei UI", 10F, FontStyle.Regular);
    private string _caption = "";

    public PipDim()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer,
            true);
        BackColor = Color.Black;
        Visible = false;
        TabStop = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Layered.WsExLayered;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Layered.Enable(Handle, DimAlpha);
    }

    /// <summary>改整层不透明度：改大小的时候压到几乎全黑，松手再回到 58%。</summary>
    public void SetAlpha(byte alpha)
    {
        if (IsHandleCreated)
        {
            Layered.Enable(Handle, alpha);
        }
    }

    /// <summary>正中间那行尺寸提示，只在改大小时显示。</summary>
    public void SetCaption(string caption)
    {
        if (_caption == caption)
        {
            return;
        }

        _caption = caption;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;

        // 整块压黑：窗口本身带 58% 透明度，所以这里涂满黑就是"压暗"，不会把画面涂死。
        graphics.Clear(Color.Black);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        using (var border = new Pen(Color.FromArgb(70, 255, 255, 255), 1))
        using (var path = Shapes.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 16))
        {
            graphics.DrawPath(border, path);
        }

        // 四角 L 形记号＝可拖拽改大小的把手提示。
        using (var grip = new Pen(Color.FromArgb(190, 255, 255, 255), 2))
        {
            const int length = 14;
            const int pad = 8;
            var right = Width - pad;
            var bottom = Height - pad;

            graphics.DrawLine(grip, pad, pad, pad + length, pad);
            graphics.DrawLine(grip, pad, pad, pad, pad + length);

            graphics.DrawLine(grip, right - length, pad, right, pad);
            graphics.DrawLine(grip, right, pad, right, pad + length);

            graphics.DrawLine(grip, pad, bottom - length, pad, bottom);
            graphics.DrawLine(grip, pad, bottom, pad + length, bottom);

            graphics.DrawLine(grip, right - length, bottom, right, bottom);
            graphics.DrawLine(grip, right, bottom - length, right, bottom);
        }

        if (_caption.Length > 0)
        {
            TextRenderer.DrawText(
                graphics,
                _caption,
                _font,
                new Rectangle(0, 0, Width, Height),
                Color.FromArgb(235, 255, 255, 255),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}

/// <summary>
/// 画中画角上的 agent 状态层：一个小胶囊，左边一个状态点，右边一行字。
/// 只显示、不接鼠标——`WS_EX_TRANSPARENT` 让点击穿到下面那层遮罩，
/// 拖边和搬窗口在它身上照样能抓。
/// </summary>
internal sealed class AgentBadge : Control
{
    private const byte BadgeAlpha = 214;
    private const int WsExTransparent = 0x00000020;

    private readonly Font _font = new("Microsoft YaHei UI", 9F, FontStyle.Regular);
    private string _text = "";
    private bool _busy;

    public AgentBadge()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer,
            true);
        BackColor = Color.Black;
        Visible = false;
        TabStop = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Layered.WsExLayered | WsExTransparent;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Layered.Enable(Handle, BadgeAlpha);
    }

    public Size Measure()
    {
        var text = _text.Length > 0 ? _text : "分身 · 空闲";
        var size = TextRenderer.MeasureText(
            text,
            _font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding);
        return new Size(size.Width + 36, 26);
    }

    public void SetContent(string text, bool busy)
    {
        _text = text;
        _busy = busy;
        var size = Measure();
        if (Width != size.Width || Height != size.Height)
        {
            Size = size;
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.Clear(Color.Black);   // 圆角外侧只有这一层，压得越黑越看不出来
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = Shapes.Rounded(bounds, 8))
        using (var fill = new SolidBrush(Color.FromArgb(255, 30, 32, 36)))
        using (var border = new Pen(Color.FromArgb(255, 70, 72, 80), 1))
        {
            graphics.FillPath(fill, path);
            graphics.DrawPath(border, path);
        }

        using (var dot = new SolidBrush(_busy ? Color.FromArgb(255, 74, 197, 138) : Color.FromArgb(255, 140, 145, 152)))
        {
            graphics.FillEllipse(dot, 11, (Height - 7) / 2, 7, 7);
        }

        TextRenderer.DrawText(
            graphics,
            _text,
            _font,
            new Rectangle(24, 0, Width - 30, Height),
            Color.FromArgb(255, 232, 234, 238),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>右上角那颗自绘的「恢复原样」：圆角、深色、悬停微亮，没有任何系统按钮的白边或高光。</summary>
internal sealed class PipBar : Control
{
    public static readonly Size Size_ = new(112, 34);

    private const byte BarAlpha = 236;
    private bool _hot;

    public PipBar()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer,
            true);
        Size = Size_;
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
        Cursor = Cursors.Hand;
        Visible = false;
        TabStop = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Layered.WsExLayered;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Layered.Enable(Handle, BarAlpha);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hot = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hot = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.Clear(Color.Black);   // 圆角外面的四角只有这一层，压得越黑越看不出来
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = Shapes.Rounded(bounds, 7))
        using (var fill = new SolidBrush(_hot ? Color.FromArgb(255, 64, 64, 70) : Color.FromArgb(255, 42, 42, 47)))
        using (var border = new Pen(Color.FromArgb(255, 96, 96, 104), 1))
        {
            graphics.FillPath(fill, path);
            graphics.DrawPath(border, path);
        }

        TextRenderer.DrawText(
            graphics,
            "恢复原样",
            Font,
            bounds,
            Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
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

