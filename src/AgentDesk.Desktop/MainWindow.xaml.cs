using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgentDesk.Core.Contract;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;

namespace AgentDesk.Desktop;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private static readonly Brush GrayDot = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    private static readonly Brush GreenDot = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
    private static readonly Brush AmberDot = new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x2A));
    private static readonly Brush RedDot = new SolidColorBrush(Color.FromRgb(0xCD, 0x46, 0x42));

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private System.Windows.Controls.Button? _maximizeCaptionButton;
    private RdpSurface? _surface;

    /// <summary>盯着本机键鼠：人一动手打在画面上就自动把座位让过去，agent 暂停观察。</summary>
    private InputWatcher? _inputWatcher;

    /// <summary>上一次自动接管的时间（TickCount64），用来节流：连续点击不能每一下都发一条 IPC。</summary>
    private long _lastAutoTakeoverAt;

    /// <summary>自动接管开关（设置里关掉之后只剩手动按钮和 CLI）。</summary>
    private bool _autoTakeover = true;

    /// <summary>副标题的"保护期"：接管/交还的提示在这之前不被状态轮询改写。</summary>
    private DateTime _subtitleHoldUntil;
    private bool _polling;
    private bool _connectRequested;
    /// <summary>连续连不上的次数：用来把重试间隔越拉越长，别一直 6 秒硬撞。</summary>
    private int _connectFailures;
    private bool _connecting;
    private bool _watchMode;
    private bool _paused;

    /// <summary>上一次轮询时"人是否占着座位"。用来抓 true→false 那一下，补一句「已自动交回」。</summary>
    private bool _lastTakeoverPaused;
    private bool _badgeOn = true;
    private string _lastState = "";
    private int _lastSessionId;
    private StatusDto? _lastStatus;
    private PipWindow? _pip;
    private TrayIcon? _tray;

    /// <summary>托盘看护：定时探测图标还在不在，丢了就捞回来并记账。</summary>
    private TrayWatchdog? _trayWatch;
    private bool _trayBalloonShown;
    private DateTime _lastConnectAttempt = DateTime.MinValue;
    private int _settleToken;
    private int _deskToken;
    private bool _deskApplied;

    /// <summary>
    /// 用户点了「注销会话」的时刻。非 default 表示注销在途：这期间轮询到旧状态
    /// （Host 还没来得及把状态切过去）也不能去连画面，否则界面会一直转"正在连接画面"。
    /// </summary>
    private DateTime _logoffAskedAt;
    /// <summary>
    /// 当前进程有没有管理员令牌。没有的话子会话建不出来、画面也接不进来，
    /// 所以这种情况整个界面只留一张"去提权"的卡，别的都别让人误以为能用。
    /// </summary>
    private readonly bool _elevated = IsElevatedProcess();

    /// <summary>
    /// 提权重启时自己带上的开关：重启后停在这儿等用户动手，不自动接管会话、不自动拉后台服务。
    /// 免得只是点了「立即提权」，程序就在背后把分身建起来了。
    /// </summary>
    private readonly bool _manualStart = Environment.GetCommandLineArgs()
        .Any(arg => string.Equals(arg, "--manual", StringComparison.OrdinalIgnoreCase));

    /// <summary>用户这次动手了没有（点了启动按钮 / 让 agent 接管）。</summary>
    private bool _userStarted;

    /// <summary>带 --manual 启动的时刻，用来分辨"这之后才收到的命令"。</summary>
    private readonly long _manualSince = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>收进托盘后开始倒计时，到点把画面控件整个丢掉（设置里开启才用）。</summary>
    private DispatcherTimer? _trayReleaseTimer;

    /// <summary>画面已被释放，等用户回来自动重连。</summary>
    private bool _surfaceReleased;

    /// <summary>
    /// 已经请后台常驻的 Host 让过一次画面了（一个子会话只接受一个 RDP 客户端）。
    /// 只在首次连接和后续每次重连时再发，避免每秒轮询都去敲一遍门。
    /// </summary>
    private bool _surfaceYielded;

    /// <summary>画面体检：连续几轮发现"该显示画面但格子没了"。</summary>
    private int _healthSuspect;
    /// <summary>上次给画面做重建修复的时刻，防止把重连做成循环。</summary>
    private DateTime _lastHealthRepair = DateTime.MinValue;
    /// <summary>上次写体检记录的时刻（60 秒一条）。</summary>
    private DateTime _lastHealthLog = DateTime.MinValue;

    /// <summary>界面心跳：轮询每转一圈加一，看门狗只看这个数字动不动。</summary>
    private volatile int _uiBeat;

    /// <summary>窗口关掉了：心跳本来就该停，别让看门狗把它当成卡死又重开一个。</summary>
    private volatile bool _watchdogStop;

    /// <summary>后台服务在不在（轮询结果缓存，UI 线程读这个，不再自己探端点）。</summary>
    private bool _hostOnline;

    /// <summary>后台常驻：窗口在屏幕外，会话等 agent 第一条命令再建；关窗口不退出。</summary>
    private bool _backgroundMode;

    /// <summary>进后台之前窗口在哪，回来时放回原处。</summary>
    private double _backgroundLeft = double.NaN;
    private double _backgroundTop = double.NaN;

    private static bool IsElevatedProcess()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        _badgeOn = App.Settings.BadgeOn;
        BadgeItem.IsChecked = _badgeOn;

        // 托盘常驻：窗口收起来之后，右下角那个图标是唯一的入口。
        _tray = new TrayIcon(this);
        _tray.OpenRequested += RestoreFromTray;
        _tray.FocusRequested += EnterFocusMode;
        _tray.ExitRequested += QuitFromTray;
        _tray.SetStatus("空闲", "待命");

        // 图标建好立刻接管：之后的每一秒它是不是还在，都有人盯着。
        _trayWatch = new TrayWatchdog(_tray);

        // 有人又双击了一次 exe：那个进程已经在喊"把老窗口亮出来"，这里负责真的亮。
        SingleInstance.Activated += () =>
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    App.Log("第二次启动被拦下：把已有窗口亮到前台");
                    BringToFront();
                }));
            }
            catch (Exception ex)
            {
                App.Log("亮窗口失败：" + ex.Message);
            }
        };

        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            // 窗口关了，心跳停是正常的：先告诉看门狗别再管。
            _watchdogStop = true;
            _timer.Stop();
            // 画中画不设 Owner（设了主窗口最小化会跟着最小化），所以关主窗口时得手动收掉，
            // 否则它会留在屏幕上一个孤儿窗，进程也退不干净。
            if (_pip is not null)
            {
                _pip.Close();
                _pip = null;
            }

            _trayWatch?.Dispose();
            _trayWatch = null;

            _tray?.Dispose();
            _tray = null;

            _surface?.Dispose();
            _surface = null;

            _inputWatcher?.Dispose();
            _inputWatcher = null;
        };
    }

    /// <summary>新建一个干净的 RDP 控件塞进画面格子。还没连上之前藏起来，免得露出 ActiveX 白底。</summary>
    private void CreateSurface()
    {
        _surface = new RdpSurface();
        _surface.ConnectFailed += OnSurfaceConnectFailed;
        SurfaceSlot.Children.Add(_surface.Host);
        _surface.Host.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 扔掉当前的 RDP 控件（不碰会话本身）。重连前必须走这条路：
    /// 控件实例经历过一次 258 之后就再也连不上了，只有换一个新实例才行。
    /// </summary>
    private void DropSurface()
    {
        if (_surface is null)
        {
            return;
        }

        var surface = _surface;
        _surface = null;
        try
        {
            surface.ConnectFailed -= OnSurfaceConnectFailed;
        }
        catch
        {
            // 解绑失败不影响后面重建。
        }

        try
        {
            SurfaceSlot.Children.Remove(surface.Host);
        }
        catch
        {
            // 已经不在树上了就算了。
        }

        try
        {
            surface.Dispose();
        }
        catch
        {
            // 释放失败不影响新建。
        }
    }

    /// <summary>
    /// 连接半路断了（16 秒的 TCP 超时、被别的客户端顶掉）：不能再让界面一直转圈，
    /// 得把原因摆出来、给一个「再试一次」。断线原因在后台线程给，这里切回 UI 线程。
    /// </summary>
    private void OnSurfaceConnectFailed(string reason)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            _connectRequested = false;
            _connectFailures++;

            // 这句话要能指导人下一步做什么，光报错没用。
            var hint = reason.Contains("516") || reason.Contains("超时") || reason.Contains("没有扩展原因")
                ? "这台机器上的画面会话可能正被另一个程序占着（比如别的远程桌面工具、豆包这类自带沙箱的应用）。\n"
                  + "关掉它再点「再试一次」；一直不行就注销会话重新开一个。"
                : "点「再试一次」重连；还不行就点右上角齿轮里的「注销会话」，让它重新建一个。";

            // 258 是客户端许可层的问题，等多久都不会好，只有把许可缓存清掉重新协商才有救。
            // 第一次失败先让它自然重试（可能是偶发），连续两次还报 258 才动手，别每次抖动都去写注册表。
            if (reason.Contains("258") && _connectFailures >= 2)
            {
                var cleared = LicenseCache.TryClear(out var note);
                App.Log($"258 兜底（第 {_connectFailures} 次失败）：{note}");
                if (cleared)
                {
                    hint = "已经清掉这台机器的远程桌面许可缓存，下一次重连会重新协商许可。\n"
                           + "点「再试一次」；一般一次就能连上，还不行就注销会话重开一个。";
                }
            }

            // 顺手查一下"到底是谁占着"。只报出来，不在界面上替人下手：
            // 占用方可能是别人正在用的程序，杀不杀由人决定（CLI 的 occupant --kick 才动手）。
            var action = "再试一次";
            var occupant = await Task.Run(TryFindOccupant);
            if (occupant is { Ok: true, Occupants.Count: > 0 })
            {
                var first = occupant.Occupants![0];
                hint += $"\n\n占着会话的是 {first.Name}（PID {first.Pid}"
                        + (first.Session > 0 ? $"，Windows 会话 {first.Session}" : string.Empty)
                        + "）。子会话同一时刻只认一个画面客户端，它先占住了，AgentDesk 就只能在门外等。"
                        + (string.IsNullOrWhiteSpace(first.Path) ? string.Empty : $"\n位置：{first.Path}")
                        + (occupant.Occupants.Count > 1
                            ? $"\n另外还有 {occupant.Occupants.Count - 1} 个也在加载 RDP 控件。"
                            : string.Empty)
                        + $"\n关掉它再点「再试一次」；不想关它就在这里等，它退出后画面会自动接上。";
            }

            ActionText.Text = "画面没连上";
            ShowOverlay("画面没连上",
                "RDP 客户端等了十几秒没等到子会话回应。\n\n" + hint + "\n\n技术原因：" + reason,
                action, dot: RedDot);
        }));
    }

    private static OccupantDto? TryFindOccupant()
    {
        try
        {
            return new IpcClient().Send<OccupantDto>(Commands.Occupant);
        }
        catch (Exception)
        {
            // 查不到就按"不知道"处理，不影响重连这条主路。
            return null;
        }
    }

    /// <summary>
    /// 预览画面在屏幕上的矩形（物理像素）。没连上、被藏起来、窗口最小化时返回 null——
    /// 这些时候人点在那个位置也不算"接管"，他点的其实是别的东西。
    /// </summary>
    private System.Drawing.Rectangle? PreviewScreenRect()
    {
        try
        {
            if (!_autoTakeover || _watchMode || _surface is not { } surface || !surface.IsConnected
                || surface.Host.Visibility != Visibility.Visible
                || WindowState == WindowState.Minimized
                || SurfaceSlot.ActualWidth < 8 || SurfaceSlot.ActualHeight < 8)
            {
                // 观看模式不该有"接管"：这会儿输入本来就该被挡住，人在这个位置点
                // 只是在看画面，把他算成"动手了"只会弹一句自相矛盾的提示。
                return null;
            }

            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceSlot);
            var origin = SurfaceSlot.PointToScreen(new System.Windows.Point(0, 0));
            var width = (int)Math.Round(SurfaceSlot.ActualWidth * dpi.DpiScaleX);
            var height = (int)Math.Round(SurfaceSlot.ActualHeight * dpi.DpiScaleY);
            if (width < 8 || height < 8)
            {
                return null;
            }

            return new System.Drawing.Rectangle(
                (int)Math.Round(origin.X), (int)Math.Round(origin.Y), width, height);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 钩子回调（输入线程）→ 甩到 UI 线程，节流之后让 Host 把座位交给人工。
    /// <para>
    /// 1.2 秒内只发一条：连续点击是同一段操作，没必要每一下都问一次 Host。
    /// Host 那边收到续期就只把到期时间往后推，不会再拍一次快照。
    /// </para>
    /// </summary>
    private void OnHumanTouchedPreview()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_autoTakeover)
            {
                return;
            }

            // 没有外部 agent 在操作这个分身时，"接管"只是凭空占住座位：
            // 顶栏那个按钮已经灰了，自动接管这条路也得一起停。
            // 人直接在画面上干活照旧，动作该记的审计一条不少（那是 Host 侧记的，和这里无关）。
            if (!_agentAttached)
            {
                if (!_autoTakeoverSkippedLogged)
                {
                    _autoTakeoverSkippedLogged = true;
                    App.Log("画面上有输入，但现在没有 agent 在操作分身：不自动接管");
                }

                return;
            }

            var now = Environment.TickCount64;
            if (now - _lastAutoTakeoverAt < 1200)
            {
                return;
            }

            _lastAutoTakeoverAt = now;
            _ = AutoTakeoverAsync();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>自动接管：滑动过期——只要还在动就一直续，停手够设置里的秒数就自动交回。</summary>
    private async Task AutoTakeoverAsync()
    {
        var seconds = App.Settings.AutoReleaseSecondsEffective;
        try
        {
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Takeover, new
            {
                seconds,
                auto = true,
                reason = "检测到你在操作画面",
            }));

            if (response?.Ok == true)
            {
                MarkTakeoverLocal(true);
                HoldSubtitle($"你接管了画面：agent 已暂停，停手 {seconds} 秒自动交回",
                    "你在这段时间里的窗口增删、控件改动和时长，会在交还时一起告诉 agent。", 6);
                _tray?.SetStatus(SubtitleText.Text, "人工接管中");
            }
        }
        catch (Exception ex)
        {
            App.Log("自动接管没发出去：" + ex.Message);
        }
    }

    /// <summary>
    /// 把一句话压在副标题上几秒。状态轮询每秒都会重写副标题，
    /// 不这么做的话「你接管了画面」和交还摘要只会闪一下就被冲掉。
    /// </summary>
    private void HoldSubtitle(string text, string? tip, int seconds)
    {
        SubtitleText.Text = text;
        SubtitleText.ToolTip = tip ?? text;
        _subtitleHoldUntil = DateTime.UtcNow.AddSeconds(seconds);
        FitSubtitleToWindow();
    }

    /// <summary>顶栏「接管 / 交还」按钮：人在画面里动手之外，还可以直接点这里。</summary>
    private async void OnTakeoverClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var paused = _lastStatus?.Paused == true;
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(
                Commands.Takeover,
                paused
                    ? new { released = true }
                    : new { seconds = 90, reason = "在控制台上点了接管" }));

            if (response is null)
            {
                HoldSubtitle("后台服务没响应，这次接管没生效", null, 6);
                return;
            }

            if (!response.Ok)
            {
                HoldSubtitle(response.Message ?? "接管失败", null, 6);
                return;
            }

            if (!paused)
            {
                // 按钮立刻翻成「交还」，不等下一轮 status：点了没反应是最难受的。
                MarkTakeoverLocal(true);
                HoldSubtitle("你接管了画面：agent 暂停 90 秒，随时可以点「交还」",
                    "到点会自动交回。交回时 agent 会收到你动了多久、改了什么。", 6);
                return;
            }

            // 交回：回执本身就是"人干了什么"的摘要。顶栏只有一行、还要跟右边那排按钮抢地方，
            // 所以这里只留"交回了 + 你操作了几秒"，完整摘要挂提示里。
            var summary = response.Message ?? "已交回给 agent";
            MarkTakeoverLocal(false);
            var seconds = System.Text.RegularExpressions.Regex.Match(summary, @"操作了 (\d+) 秒");
            var brief = seconds.Success
                ? $"已交回给 agent，你操作了 {seconds.Groups[1].Value} 秒，摘要已发出"
                : "已交回给 agent，摘要已发出";
            HoldSubtitle(brief, summary, 10);
            App.Log("控制台交还：" + summary);
            _tray?.SetStatus("已交回给 agent", "人工接管结束");
        }
        catch (Exception ex)
        {
            App.Log("控制台接管失败：" + ex.Message);
            HoldSubtitle("接管失败：" + ex.Message, null, 6);
        }
    }

    /// <summary>
    /// 第一次真要连画面时才把控件建出来（延迟加载）。
    /// 空状态、只看托盘的时候不占 mstscax 那份内存。
    /// </summary>
    private void EnsureSurface()
    {
        if (_surface is not null)
        {
            return;
        }

        try
        {
            CreateSurface();
            UpdateSurfaceLayout();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateSurfaceLayout();
                ApplySurfaceClip();
            }), DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            App.Log("创建 RDP 控件失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 注销后把整个 RDP 控件丢掉重建。
    /// <para>
    /// 复用同一个 mstscax 实例会带着上一轮的 zoom 系数、SmartSizing、会话分辨率和控件尺寸，
    /// 新会话连上来按旧状态渲染——表现就是画面被放大裁掉一块、边上还冒出滚动条。
    /// 换一个新实例最省事，裁剪区、_deskApplied 也随之归零。
    /// </para>
    /// </summary>
    private void RebuildSurface()
    {
        var old = _surface;
        _surface = null;
        try
        {
            if (old is not null)
            {
                SurfaceSlot.Children.Remove(old.Host);
                old.Dispose();
            }
        }
        catch (Exception ex)
        {
            App.Log("释放旧 RDP 控件失败：" + ex.Message);
        }

        // 这里不急着建新的：mstscax 空转也要占一份内存，
        // 注销之后本来就没画面可看，等下一次真要连的时候 EnsureSurface 再建。
        TrimMemory();
        _connectRequested = false;
        _deskApplied = false;
        _lastConnectAttempt = DateTime.MinValue;
        _displayModeDirty = true;
        _displayLayoutDirty = true;
        App.Log("已重建 RDP 控件");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // RDP 控件等真正要连的时候再建（见 EnsureSurface）：
        // mstscax 一装上就先吃几十兆，空着的时候没必要背着。
        // 拖边框时别每帧都去重排 HWND：那会把 Refresh / RedrawWindow / 改 WinForms 尺寸
        // 这些重活全跑一遍，肉眼就是一顿一顿的。先让 WPF 自己把框缩好（纯几何、很轻），
        // 停手 240ms 之后再一次性把窗口和会话分辨率对齐。
        SurfaceArea.SizeChanged += (_, _) => { UpdateSurfaceLayout(); QueueSettle(); };
        SurfaceFrame.SizeChanged += (_, _) => { UpdateSurfaceLayout(); QueueSettle(); };
        SurfaceSlot.SizeChanged += (_, _) => QueueSettle();

        // 顶栏中间那行（谁在干什么）会随窗口宽度伸缩：窄了先收它，别让它把右边按钮挤出去。
        SizeChanged += (_, _) => FitSubtitleToWindow();

        // 人一动手就自动让座：钩子装在 UI 线程（要有消息泵），回调只做判断，IPC 甩到后台。
        _autoTakeover = App.Settings.AutoTakeover;
        try
        {
            _inputWatcher = new InputWatcher(PreviewScreenRect,
                () => _surface?.ScreenHandle ?? IntPtr.Zero,
                OnHumanTouchedPreview,
                () => !(SettingsPane.IsKeyboardFocusWithin || EnvPane.IsKeyboardFocusWithin));
            App.Log(_inputWatcher.Active
                ? $"自动接管已就绪（{(App.Settings.AutoTakeover ? "开" : "关")}）：人在画面上动手就暂停 agent，停手 {App.Settings.AutoReleaseSecondsEffective} 秒交回"
                : "自动接管没装上钩子");
        }
        catch (Exception ex)
        {
            App.Log("自动接管初始化失败：" + ex.Message);
        }
        // 抽屉是浮层，开关它不改画面尺寸，但 RDP 窗口得重新裁一刀，不然会盖到面板上。
        SettingsPane.IsVisibleChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ApplySurfaceClip), DispatcherPriority.Loaded);
        EnvPane.IsVisibleChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ApplySurfaceClip), DispatcherPriority.Loaded);
        UpdateSurfaceLayout();

        ApplyButtonIcons();
        ApplyCaptionButtonNames();
        FitToWorkArea();
        ApplyWatchUi();

        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        StartUiWatchdog();
        _ = PollAsync();
        App.Log("主窗口已打开，开始轮询后台服务");

        // 没提权也照常打开：界面上摆一张「点启动再提权」的卡，不主动弹窗打断人。
        if (!_elevated)
        {
            App.Log("未提权：界面先照常打开，等用户点启动再请求管理员");
        }

        // 刚才那次提权是「开永久管理员权限」发起的：窗口出来就把开机任务补上。
        // 延到 Loaded 再跑，是为了让弹窗（万一失败）能盖在已经画好的界面上。
        if (App.PendingApplyAlwaysAdmin)
        {
            App.PendingApplyAlwaysAdmin = false;
            App.Log("提权重启到位：开始补建开机任务 " + AdminLaunch.TaskName);
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (await ApplyAlwaysAdminAsync())
                    {
                        App.Settings.Save();
                        ActionText.Text = "永久管理员权限已开：下次开机起自动以管理员身份启动";
                    }
                }
                catch (Exception ex)
                {
                    App.Log("补建开机任务失败：" + ex);
                }
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// 1300×830 是按 100% 缩放定的尺寸，系统一开 150%/200% 它换算成物理像素就会超出屏幕：
    /// 标题栏顶到屏幕外、底栏钻到任务栏底下。这里按当前显示器的工作区收一次，只收不放，
    /// 尺寸和位置都折算回 WPF 的 DIP，避免和 WPF 自己的 DPI 比例对不上。
    /// </summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        var width = Math.Min(Width, area.Width);
        var height = Math.Min(Height, area.Height);
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
        {
            return;
        }

        Width = width;
        Height = height;
        Left = area.Left + Math.Max(0, (area.Width - width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - height) / 2);
    }

    /// <summary>
    /// 标题栏的最小化 / 最大化 / 关闭是 WPF-UI 模板自己生成的，模板里没有无障碍名称，
    /// 读屏走到那儿只会念「按钮」。按模板部件名补上，UIA 工具和讲述人才分得清哪个是关窗口。
    /// 最大化那个按钮在最大化之后会变成还原，名字得跟着窗口状态改，不然读屏会念错。
    /// </summary>
    private void ApplyCaptionButtonNames()
    {
        NameCaptionPart("PART_MinimizeButton", "最小化窗口", "minimize");
        NameCaptionPart("PART_RestoreButton", "还原窗口", "restore");
        NameCaptionPart("PART_CloseButton", "关闭窗口", "close");

        _maximizeCaptionButton = FindCaptionPart("PART_MaximizeButton");
        if (_maximizeCaptionButton is null)
        {
            return;
        }

        StateChanged += (_, _) => UpdateMaximizeCaptionName();
        UpdateMaximizeCaptionName();
    }

    private void UpdateMaximizeCaptionName()
    {
        if (_maximizeCaptionButton is null)
        {
            return;
        }

        var maximized = WindowState == WindowState.Maximized;
        System.Windows.Automation.AutomationProperties.SetName(
            _maximizeCaptionButton, maximized ? "还原窗口" : "最大化窗口");
        System.Windows.Automation.AutomationProperties.SetAutomationId(
            _maximizeCaptionButton, maximized ? "restore" : "maximize");
    }

    private void NameCaptionPart(string partName, string name, string automationId)
    {
        var button = FindCaptionPart(partName);
        if (button is null)
        {
            return;
        }

        System.Windows.Automation.AutomationProperties.SetName(button, name);
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, automationId);
    }

    private System.Windows.Controls.Button? FindCaptionPart(string partName) =>
        TitleBarRoot?.Template?.FindName(partName, TitleBarRoot) as System.Windows.Controls.Button;

    /// <summary>
    /// 按设置决定画面框的尺寸：锁定比例时取 16:9 的最大内接矩形并居中，
    /// 抽屉打开、窗口拉伸都不会把画面压扁；关掉锁定就让它铺满（会变形）。
    /// 尺寸变了要再把 ActiveX 子窗口推一次，否则画面会停在旧位置。
    /// </summary>
    /// <summary>
    /// 逼 HwndHost 重新量一次：它可以被 Collapsed 或被压窄后把自身期望尺寸钉死，
    /// 光设 Width/Height 没用，必须让测量失效再走一遍布局。
    /// </summary>
    private void ForceHostRelayout()
    {
        if (_surface is null)
        {
            return;
        }

        var host = _surface.Host;
        host.Width = double.NaN;
        host.Height = double.NaN;
        host.InvalidateMeasure();
        host.InvalidateArrange();
        SurfaceSlot.InvalidateMeasure();
        SurfaceSlot.UpdateLayout();
    }

    /// <summary>
    /// 算一次 RDP 窗口的裁剪区域：铺满时按画面区裁，抽屉浮在上面时把被盖住的那条也剪掉。
    /// 画面区尺寸本身不变，所以开关抽屉不会引起画面重新缩放、比例重算。
    /// </summary>
    private void ApplySurfaceClip()
    {
        if (_surface is null || SurfaceArea.ActualWidth < 1 || SurfaceArea.ActualHeight < 1)
        {
            return;
        }

        // 窗口正在关（或者被收进托盘、还没上屏）的时候，这个可视元素已经脱离 PresentationSource，
        // GetDpi / PointToScreen 会直接抛 "This Visual is not connected to a PresentationSource"。
        // 关窗最后一刻定时器还可能走一拍，这里必须先认一下，别把关闭流程弄崩。
        if (!IsVisible || WindowState == WindowState.Minimized
            || PresentationSource.FromVisual(SurfaceArea) is null)
        {
            return;
        }

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceArea);
        var origin = SurfaceArea.PointToScreen(new System.Windows.Point(0, 0));
        var width = SurfaceArea.ActualWidth * dpi.DpiScaleX;
        var height = SurfaceArea.ActualHeight * dpi.DpiScaleY;

        var pane = 0.0;
        if (SettingsPane.Visibility == Visibility.Visible)
        {
            pane = SettingsPane.ActualWidth;
        }
        else if (EnvPane.Visibility == Visibility.Visible)
        {
            pane = EnvPane.ActualWidth;
        }

        // 锁比例 + 铺满时框比区域大（自适应缩放与 1:1 都一样），必须靠 SetWindowRgn 把溢出的边剪掉，
        // 否则 HwndHost 是真正的窗口，会直接盖到标题栏、状态栏上。
        var clip = App.Settings.LockAspect && App.Settings.FillScreen;
        if (pane > 1)
        {
            width -= pane * dpi.DpiScaleX;
            clip = true;
        }

        _surface.SetClipRect(
            (int)Math.Round(origin.X),
            (int)Math.Round(origin.Y),
            (int)Math.Round(Math.Max(1, width)),
            (int)Math.Round(height),
            clip);
    }

    private void UpdateSurfaceLayout()
    {
        if (!IsLoaded)
        {
            return;
        }

        var width = SurfaceArea.ActualWidth;
        var height = SurfaceArea.ActualHeight;
        if (width < 32 || height < 32)
        {
            return;
        }

        // 自适应缩放：会话分辨率钉死，画面由 RDP 客户端缩进这个框。
        // 框只决定显示区域形状——固定比例决定等比/拉伸，铺满决定裁边/留边。
        if (App.Settings.AdaptiveScale)
        {
            if (!App.Settings.LockAspect)
            {
                // 不锁比例：框跟着区域走，画面按这块形状缩进去，拉伸但绝不裁边。
                SurfaceFrame.Width = Math.Floor(width);
                SurfaceFrame.Height = Math.Floor(height);
            }
            else if (App.Settings.FillScreen)
            {
                // 锁比例 + 铺满：等比放大到盖住整块区域，多出来的两条边由裁剪区剪掉。
                CoverFrame(width, height, 16.0 / 9.0);
            }
            else
            {
                // 锁比例 + 不铺满：等比内接，四周留边，什么都不裁。
                FitFrame(width, height, 16.0 / 9.0);
            }

            return;
        }

        // 钉死分辨率：格子就是这一档的实际像素（窗口放不下时等比降级），
        // 画面 1:1 居中显示，多出来的地方留边。这时锁定比例/铺满都不参与。
        if (FixedDesktopSize is (var fixedW, var fixedH))
        {
            var areaDpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceArea);
            var pxW = width * areaDpi.DpiScaleX;
            var pxH = height * areaDpi.DpiScaleY;
            var scale = Math.Min(1.0, Math.Min(pxW / fixedW, pxH / fixedH));
            SurfaceFrame.Width = Math.Floor(fixedW * scale);
            SurfaceFrame.Height = Math.Floor(fixedH * scale);
            return;
        }

        if (!App.Settings.LockAspect)
        {
            // 自适应：框直接拉满，会话分辨率同样拉满，像素 1:1，画面不会被拉伸变形。
            SurfaceFrame.Width = Math.Floor(width);
            SurfaceFrame.Height = Math.Floor(height);
            return;
        }

        const double ratio = 16.0 / 9.0;

        if (App.Settings.FillScreen)
        {
            // 铺满：框直接跟着区域走，会话分辨率也改成同样大小（1:1 像素对齐）。
            // 以前按 16:9 放大到盖住区域再把多出来的边剪掉，桌面最外两列图标就被裁没了。
            SurfaceFrame.Width = Math.Floor(width);
            SurfaceFrame.Height = Math.Floor(height);
            return;
        }

        FitFrame(width, height, ratio);
    }

    /// <summary>按给定宽高比在区域里取最大内接矩形（contain）：四周留边，不裁也不拉伸。</summary>
    private void FitFrame(double areaWidth, double areaHeight, double ratio)
    {
        var targetWidth = areaWidth;
        var targetHeight = areaWidth / ratio;
        if (targetHeight > areaHeight)
        {
            targetHeight = areaHeight;
            targetWidth = areaHeight * ratio;
        }

        SurfaceFrame.Width = Math.Floor(targetWidth);
        SurfaceFrame.Height = Math.Floor(targetHeight);
    }

    /// <summary>按给定宽高比取能盖住区域的矩形（cover）：等比放大到两边都够，多出来的部分由裁剪区剪掉。</summary>
    private void CoverFrame(double areaWidth, double areaHeight, double ratio)
    {
        var targetWidth = areaWidth;
        var targetHeight = areaWidth / ratio;
        if (targetHeight < areaHeight)
        {
            targetHeight = areaHeight;
            targetWidth = areaHeight * ratio;
        }

        SurfaceFrame.Width = Math.Floor(targetWidth);
        SurfaceFrame.Height = Math.Floor(targetHeight);
    }

    /// <summary>设置里钉死的会话分辨率；跟随窗口时返回 null。</summary>
    private (int W, int H)? FixedDesktopSize => App.Settings.DesktopSize switch
    {
        "1280x720" => (1280, 720),
        "1600x900" => (1600, 900),
        "1920x1080" => (1920, 1080),
        "2560x1440" => (2560, 1440),
        _ => null,
    };

    private void RelayoutSurface()
    {
        if (_surface is null)
        {
            return;
        }

        UpdateSurfaceLayout();
        QueueSettle();
    }

    /// <summary>
    /// 抽屉收起后要等这一轮布局落定再算一次：立刻算会拿到抽屉还占着宽度的旧值，
    /// 结果画面停在缩小后的尺寸上，看起来就是"关了侧栏窗口没复原"。
    /// </summary>
    private void RelayoutSurfaceDeferred() =>
        Dispatcher.BeginInvoke(new Action(RelayoutSurface), DispatcherPriority.Loaded);

    /// <summary>
    /// 尺寸还在变的时候什么都不做，只在停手之后算一次。
    /// 拖动边框时 WPF 每秒能报几十次 SizeChanged，逐次重排窗口就会一顿一顿。
    /// </summary>
    private void QueueSettle()
    {
        var token = ++_settleToken;
        _ = SettleAsync(token);
    }

    private async Task SettleAsync(int token)
    {
        await Task.Delay(240);
        if (token != _settleToken || _surface is null)
        {
            return;
        }

        ForceHostRelayout();
        _surface.ResyncBounds(SurfaceSlot);

        // 铺满模式下画面框比格子大，窗口得按黑边外沿裁一刀；
        // 抽屉浮在上面时，被盖住的那条也要剪掉，否则 RDP 窗口会盖到面板上。
        ApplySurfaceClip();

        // 自适应缩放：会话分辨率不动，控件尺寸变了 RDP 自己会把画面缩进去，这里什么都不用做。
        if (App.Settings.AdaptiveScale)
        {
            return;
        }

        // 钉死分辨率时不去改会话尺寸，只保证会话就是那一档（放不下就等比降级）。
        if (FixedDesktopSize is not null)
        {
            ApplyDesktopSize();
        }
        else
        {
            _ = FollowDesktopSizeAsync();
        }
    }

    /// <summary>
    /// 画面格子定了之后，把会话分辨率也拉到同样大小；不然最大化后画面只会缩在左上角。
    /// 等得更久一点：拖窗口时中途改分辨率会让桌面一直重排，看着像画面在变形。
    /// </summary>
    private async Task FollowDesktopSizeAsync()
    {
        if (App.Settings.AdaptiveScale || FixedDesktopSize is not null)
        {
            return;
        }

        var token = ++_deskToken;
        await Task.Delay(560);
        if (token != _deskToken || _surface is null || SurfaceSlot.ActualWidth < 1)
        {
            return;
        }

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceSlot);
        var width = (int)Math.Round(SurfaceSlot.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Round(SurfaceSlot.ActualHeight * dpi.DpiScaleY);
        _surface.ResizeDesktop(width, height);
    }

    // ---------------------------------------------------------------- 状态轮询

    private async Task PollAsync()
    {
        _uiBeat++;

        if (_polling)
        {
            return;
        }

        _polling = true;
        try
        {
            // 没有管理员令牌也照常跑状态：界面显示「后台服务未运行 / 启动并连接」，
            // 权限说明等用户真去点启动那一刻再弹（见 OnOverlayActionClick）。
            // 提前把整块画面换成「缺少管理员权限」的卡，等于一打开就先吓人一跳。

            var running = await Task.Run(IpcClient.IsHostRunning);

            // 顺手把结果记下来：诊断框和卡片每次刷新都读这个缓存，
            // 别在 UI 线程上再探一遍端点（探不通时那一下就是一次肉眼可见的卡顿）。
            _hostOnline = running;
            if (!running)
            {
                CloseSessionPreview();
                SetDot(GrayDot);
                SubtitleText.Text = "没有 Agent 在操作";
                StatusText.Text = "后台服务未运行";
                _tray?.SetStatus("空闲", "后台服务未运行");

                // 后台服务都不在了，接管/交还必然用不上：跟着一起灰。
                _agentAttached = false;
                SetTakeoverLabel(false);

                // 刚点过「启动并连接」：Host 起来要两三秒，这段时间别把卡片刷回去，
                // 否则转圈一闪就被「尚未启动」顶掉，看着像点了没反应。
                if (_startingUp && DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(12))
                {
                    _connectRequested = false;
                    return;
                }

                _startingUp = false;

                // 不自动拉起：初始状态就停在"尚未启动"这张卡上，等用户点「启动并连接」。
                // 和 BetterGI 的分身面板一致——建会话是有代价的动作，不该背着人做。
                if (!_paused)
                {
                    ShowOverlay("桌面分身尚未启动",
                        "点击「启动并连接」，AgentDesk 将创建独立桌面并建立 RDP 连接。",
                        "启动并连接", dot: RedDot);
                }

                _connectRequested = false;
                return;
            }

            var status = await Task.Run(() => new IpcClient().Send<StatusDto>(Commands.Status));
            if (status is null)
            {
                StatusText.Text = "Host 无响应";
                return;
            }

            ApplyStatus(status);
            HealthTick();
        }
        catch (Exception ex)
        {
            StatusText.Text = "查询失败：" + ex.Message;
            App.Log("轮询失败：" + ex.Message);
        }
        finally
        {
            _polling = false;
        }
    }

    private void UpdateTakeoverAvailability(StatusDto status, bool paused)
    {
        // "有 agent 在操作"的判据：会话真在跑，而且至少有一个外部调用方动过手。
        // 控制台自己的轮询不算（Host 那边专门挡掉了 ConsoleClient）。
        // 已经被人占着座位时一律可用——否则"交还"会跟着一起灰掉，人就被锁在画面上了。
        var attached = paused
                       || (status.State == "Running" && !string.IsNullOrWhiteSpace(status.ClientName));

        if (_agentAttached && !attached)
        {
            _autoTakeoverSkippedLogged = false;
        }

        _agentAttached = attached;
    }

    /// <summary>有没有外部 agent 正在操作这个分身：接管/交还、自动接管都看它。</summary>
    private bool _agentAttached;

    /// <summary>「画面上有人动，但没 agent 可接管」这条日志只写一次，别按键刷屏。</summary>
    private bool _autoTakeoverSkippedLogged;

    private void ApplyStatus(StatusDto status)
    {
        _lastState = status.State;
        _lastSessionId = status.ChildSessionId;
        _lastStatus = status;
        _startingUp = false;
        UpdateSessionPreview(status);

        // Agent 卡死后 Host 正在自愈（或刚自愈完）。文案不在这里抢着写：
        // 先照常把画面和按钮状态刷完，最后再盖上去，免得恢复期间把别的刷新挡住。
        var recovery = status.AgentRecovery;

        var connectedSession = status.ChildSessionId > 0 ? $"分身会话 {status.ChildSessionId}" : "无子会话";

        // 顶部讲"谁在操作、在干什么"，底部讲连接本身——原来两行都在说"Agent 运行中"，纯重复。
        // 接管/交还这类"刚发生的事"要留住几秒（HoldSubtitle），别被下一秒的轮询冲成「空闲」。
        if (DateTime.UtcNow >= _subtitleHoldUntil)
        {
            SubtitleText.Text = DescribeAgentActivity(status);
            SubtitleText.ToolTip = BuildActivityTip(status, SubtitleText.Text);
            FitSubtitleToWindow();
        }
        StatusText.Text = $"后台服务在线 · {connectedSession} · {StateText(status.State)}";
        _tray?.SetStatus(SubtitleText.Text, $"{connectedSession} · {StateText(status.State)}");

        // 画中画得有会话才有画面。注销之后还让人点，就会顺手建一个新会话，
        // 看着像"注销没生效"；托盘菜单和顶栏那个按钮一起跟着走。
        var pipAvailable = PipAvailable(status);
        _tray?.SetPipEnabled(pipAvailable);
        PipButton.IsEnabled = pipAvailable;

        if (_watchMode != status.WatchMode && !_busyWithClick)
        {
            _watchMode = status.WatchMode;
            ApplyWatchUi();
        }

        // 人动手之后走开、到点被 Host 自动交回：这时候没人点任何按钮，界面容易看不出变化。
        // 只补一句「已自动交回」，不覆盖刚写完的交还摘要（那段时间 _subtitleHoldUntil 还没到）。
        if (_lastTakeoverPaused && !status.Paused && DateTime.UtcNow >= _subtitleHoldUntil)
        {
            HoldSubtitle("已自动交回给 agent：你停手够时长了",
                "这次你动了多久、开了关了哪些窗口、改了哪些控件，都已经写进交接记录，agent 下次动手前会看到。", 6);
        }

        _lastTakeoverPaused = status.Paused;

        // 「接管 / 交还」按钮跟着状态走：人正占着座位时点它就是交还。
        // 但刚点完 / 刚自动接管的那几秒，status 还是旧的，照它画会让图标翻回去再翻回来。
        var shownPaused = status.Paused;
        if (Environment.TickCount64 < _takeoverLocalUntilTicks && shownPaused != _takeoverLocalPaused)
        {
            shownPaused = _takeoverLocalPaused;
        }

        UpdateTakeoverAvailability(status, shownPaused);
        SetTakeoverLabel(shownPaused, App.Settings.ShowIcons && App.Settings.IconOnly);

        // 前台由控制台建会话。后台由 Host 建，等 Agent 就绪后再让可见窗口接画面。
        var live = status is { State: "Running", ChildSessionId: > 0 }
            || (!status.BackgroundHost && status.State is "Launching" or "Ready" or "WaitingForSession" or "Connecting");

        // 前台模式下，Host 把 agent 的 start 请求写进 status，由控制台建会话。
        // 这个判断必须放在 Failed 分支前面：会话一旦丢失，状态就停在 Failed，
        // 如果先 return，下面接管重建那段永远走不到，界面会死锁在「会话启动失败」，点「再试一次」也没反应。
        var pendingStart = status.StartRequestedAtUnixMs > 0
            && status.StartRequestedAtUnixMs != _autoStartStamp
            && !_paused
            && _elevated
            && !_startingUp;

        if (status.State == "Failed" && !pendingStart)
        {
            SetDot(RedDot);
            if (!_paused)
            {
                ShowOverlay("子会话没起来", status.LastError ?? "后台服务报告了失败，但没有给出原因。", "再试一次", dot: RedDot);
                ActionText.Text = "会话启动失败";
            }

            _connectRequested = false;
            return;
        }

        if (pendingStart)
        {
            _autoStartStamp = status.StartRequestedAtUnixMs;

            // 已经在起的路上：再接管一次只会把 RDP 控件按 0 ms 重建一遍，
            // 重建完连不上，画面在「正在连接画面…」卡好几分钟（实测连刷 20+ 条连接失败）。
            if (status.State is "Enabling" or "Connecting" or "WaitingForSession" or "Ready" or "Launching")
            {
                App.Log($"收到 agent 的 start 请求，但会话正在 {status.State}，这次不重复建");
                return;
            }

            // 刚建过一次就别再建：注销后重建要十几秒，这期间 status 还会回旧状态。
            if (_lastAutoStartAt != default && (DateTime.Now - _lastAutoStartAt).TotalSeconds < 5)
            {
                App.Log("收到 agent 的 start 请求，距上次建会话不到 5 秒，这次跳过");
                return;
            }

            _lastAutoStartAt = DateTime.Now;
            // Idle 时重启会丢失正在处理的 start 请求。
            var rebuild = status.State is "LoggedOff" or "Failed";
            _overlayRestartHost = rebuild;
            App.Log($"收到 agent 的 start 请求（{status.State}），控制台接管建会话");
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await StartSessionAsync(rebuild);
                }
                catch (Exception ex)
                {
                    App.Log("接管建会话失败：" + ex.Message);
                }
            });
            return;
        }
        // 用户自己点了注销：这不是"正在准备"，别再摆那句让人干等的文案。
        if (status.State == "LoggingOff")
        {
            _connectRequested = false;
            ActionText.Text = "正在注销分身…";
            ShowOverlay("正在注销分身…", "后台服务将继续待命。", null, dot: AmberDot, busy: true);
            return;
        }

        if (status.State == "LoggedOff")
        {
            _logoffAskedAt = default;
            SetDot(AmberDot);
            _connectRequested = false;
            _deskApplied = false;
            if (!_paused)
            {
                ActionText.Text = "会话已注销，画面已断开";
                ShowOverlay("桌面分身已注销",
                    "点击「重新开一个分身」开始新会话。",
                    "重新开一个分身", restartHost: true, dot: RedDot);
                ApplyLoggedOffDetail();
            }

            return;
        }

        // 后台常驻且会话还没建：这不是"正在准备"，是压根没开始，说清楚省得人干等。
        if (status.BackgroundHost && status.State == "Idle")
        {
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("后台常驻中",
                    "AI 首次操作时会自动创建分身，也可以手动启动。",
                    "启动并连接", dot: AmberDot);
                ActionText.Text = "后台常驻 · 等 agent 来活儿";
            }

            return;
        }

        if (!live)
        {
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("正在准备子会话…", "后台服务正在建会话，建好后会自动连上画面，不用管它。", null, dot: AmberDot, busy: true);
                ActionText.Text = "正在准备子会话…";
            }

            return;
        }

        SetDot(_surface?.IsConnected == true ? GreenDot : AmberDot);
        RestoreOverlayHint();

        if (_paused)
        {
            return;
        }

        // 注销已经发出去了：Host 那边可能还在收尾（会话里真有程序拦着会慢几秒）。
        // 这段时间绝不能再抢着连画面——连上去又被注销踢掉，界面只会来回闪"正在连接"。
        if (_logoffAskedAt != default)
        {
            var waited = (int)(DateTime.UtcNow - _logoffAskedAt).TotalSeconds;
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("正在注销分身…",
                    waited < 20
                        ? $"子会话里的程序正在退出（已经等了 {waited} 秒）。这一步不会动别的东西，等它自己走完。"
                        : $"已经等了 {waited} 秒还没收干净，可能有程序在弹「要保存吗」。切到分身里看一眼，或者等一下它会自己走完。",
                    null, dot: AmberDot, busy: true);
                ActionText.Text = "正在注销分身…";
            }

            return;
        }

        // 提权重启进来的：后台服务和会话可能都还在，但不替用户做主去接画面。
        // 例外是 agent 自己动手了（Host 这段时间收过命令），那就说明确实要用，直接接进来。
        if (_manualStart && !_userStarted)
        {
            if (status.LastCommandAtUnixMs >= _manualSince)
            {
                _userStarted = true;
            }
            else
            {
                SetDot(AmberDot);
                if (!_paused)
                {
                    ShowOverlay("桌面分身已就绪",
                        "后台服务和会话都在。点「启动并连接」把画面接过来，或者直接让 agent 动手。",
                        "启动并连接", dot: AmberDot);
                    ActionText.Text = "等你点启动";
                }

                return;
            }
        }

        EnsureSurfaceConnected(status);

        if (_surface?.IsConnected == true)
        {
            if (!_deskApplied)
            {
                _deskApplied = true;

                // 缩放属性连接前设会把连接踢掉，只能等连上之后再打开。
                if (App.Settings.AdaptiveScale)
                {
                    _surface.EnableAdaptive();
                    _surface.ForceRepaint();
                }

                UpdateSurfaceLayout();
                QueueSettle();
            }

            HideOverlay();
            ActionText.Text = _watchMode ? "观看模式：键鼠进不去子会话（AI 照常操作）" : "画面已连通，可以直接在画面里操作";
        }
        else
        {
            _deskApplied = false;
            ShowOverlay("正在连接画面…",
                "会话已经起来了，RDP 正在把画面接进窗口。\n"
                + "第一次在这台电脑上连，会弹出 Windows 凭据框：用户名已经填好，你只要输密码。\n"
                + "框里那句「登录没有成功」是上一次自动尝试的结果，不用管它。",
                null, dot: AmberDot, busy: true);
            ActionText.Text = "正在连接画面…";
        }

        UpdateBadge();

        if (!string.IsNullOrWhiteSpace(recovery))
        {
            // 恢复很快（半秒级），这里多半显示的是「刚恢复完成」那条，
            // 不然人只会看到程序莫名闪一下，不知道刚才自愈过。
            var done = recovery!.StartsWith("刚自动恢复");
            SetDot(done ? GreenDot : AmberDot);
            SubtitleText.Text = done ? "Agent 刚自动恢复完成" : "Agent 卡住了，正在自动恢复";
            StatusText.Text = recovery!;
            ActionText.Text = done ? "自愈完成，可以继续下令" : "正在重新拉起 Agent，几秒后自动恢复";
            _tray?.SetStatus(SubtitleText.Text, recovery!);
        }
    }

    private static string StateText(string state) => state switch
    {
        "Idle" => "空闲",
        "Enabling" => "正在开启子会话支持",
        "Connecting" => "正在连接",
        "WaitingForSession" => "等待系统注册会话",
        "Ready" => "会话已就绪",
        "Launching" => "正在启动 Agent",
        "Running" => "Agent 运行中",
        "LoggingOff" => "正在注销",
        "LoggedOff" => "已注销",
        "Failed" => "失败",
        _ => state,
    };

    /// <summary>把 IPC 命令翻成人话：这行字是给人看的，不是给日志看的。文案在 Core 里，命令行工具共用。</summary>
    private static string DescribeCommand(string command) => CommandText.Describe(command);

    /// <summary>
    /// 顶部那行"谁在干活"。有外部 agent 接入（它带了自己的 client 名）就报它的名字，
    /// 否则就是子会话里那个 AgentDesk.Agent 在执行控制台转发过去的动作。
    /// </summary>
    private static string DescribeAgentActivity(StatusDto status)
    {
        var who = string.IsNullOrWhiteSpace(status.ClientName) ? "AgentDesk Agent" : status.ClientName!;

        // "看得见结果"的动作优先；没有就退回最近一条命令（比如正在移动鼠标）。
        var command = status.LastAction ?? status.LastCommand;
        var at = status.LastAction is not null ? status.LastActionAtUnixMs : status.LastCommandAtUnixMs;
        if (string.IsNullOrEmpty(command) || at <= 0)
        {
            return $"{who} · 空闲";
        }

        // 抓帧是小窗和控制台自己为了看画面发起的，不是谁在操作，别读成「正在截屏」。
        if (command is "agentCapture" or "capture")
        {
            return $"{who} · 空闲";
        }

        var seconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at) / 1000;
        var ago = seconds < 1 ? "刚刚"
            : seconds < 60 ? $"{seconds} 秒前"
            : $"{seconds / 60} 分钟前";

        // 最近这条命令被危险动作准入拒了：别再说「正在注销会话」，
        // 那会让人以为后台正忙、其实什么都没发生（顶栏卡在这儿一分钟就会有人来问）。
        if (!string.IsNullOrEmpty(status.LastRefusal) && status.LastRefusalAtUnixMs >= at)
        {
            var refusedSeconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - status.LastRefusalAtUnixMs) / 1000;
            var refusedAgo = refusedSeconds < 1 ? "刚刚"
                : refusedSeconds < 60 ? $"{refusedSeconds} 秒前"
                : $"{refusedSeconds / 60} 分钟前";
            return $"{who} · 被拒：{DescribeCommand(status.LastRefusal).Replace("正在", string.Empty)}"
                   + $"（{refusedAgo}）";
        }

        return $"{who} · {DescribeCommand(command)}（{ago}）";
    }

    /// <summary>
    /// 顶栏那句是缩写版：被拒的完整原因放悬停里。
    /// 原因动辄四十多字（"注销会把子会话立刻关掉：里面所有窗口、没保存的文件、agent 手上的上下文全没了。"），
    /// 直接铺在标题栏上会把右边五个按钮挤到窗口外面。
    /// </summary>
    private static object BuildActivityTip(StatusDto status, string shown)
    {
        var text = shown;
        if (!string.IsNullOrEmpty(status.LastRefusal)
            && status.LastRefusalAtUnixMs > 0
            && shown.Contains("被拒", StringComparison.Ordinal))
        {
            text += Environment.NewLine + (status.LastRefusalReason ?? "没有给出原因");
        }

        return new TextBlock
        {
            Text = text.Trim(),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 460,
        };
    }

    /// <summary>
    /// 按窗口宽度给顶栏文字留位置：右边按钮占的宽度是固定的，
    /// 剩下的才归中间那句，超了省略号、鼠标悬停看全文。
    /// </summary>
    private void FitSubtitleToWindow()
    {
        // 图标 + 标题 + 五个按钮 + 圆点 + 窗口按钮，实测约 800 px。
        const double chrome = 820;
        var room = ActualWidth - chrome;
        SubtitleText.MaxWidth = Math.Max(96, Math.Min(360, room));
    }

    // ---------------------------------------------------------------- 画面
    /// <summary>
    /// UI 线程看门狗：白屏那次进程活着、UIA 只剩 5 个按钮，最像"界面线程卡住不刷新"。
    /// <para>
    /// 早先的做法是往界面队列塞探针再等回音，实测不行：界面线程卡死时它往往正握着
    /// Dispatcher 的锁，探针连"投递"这一步都会堵住，看门狗跟着一起僵。
    /// 现在改成读心跳——轮询每转一圈把计数加一，这边只看这个数动不动，
    /// 全程不碰 Dispatcher，界面真死了它照样活着。
    /// </para>
    /// </summary>
    private void StartUiWatchdog()
    {
        var thread = new System.Threading.Thread(() =>
        {
            var lastBeat = -1;
            var lastChange = DateTime.UtcNow;
            var warned = false;

            while (!_watchdogStop)
            {
                System.Threading.Thread.Sleep(2000);

                var beat = _uiBeat;
                if (beat != lastBeat)
                {
                    lastBeat = beat;
                    lastChange = DateTime.UtcNow;
                    warned = false;
                    continue;
                }

                var idle = (DateTime.UtcNow - lastChange).TotalSeconds;
                if (idle >= 5 && !warned)
                {
                    warned = true;
                    App.Log($"[看门狗] 界面心跳停了 {idle:F0} 秒（{DateTime.Now:HH:mm:ss}）");
                }

                // 15 秒是个提醒线，60 秒就当真卡死处理：重开一个自己，相当于替用户做那次"杀进程重启"。
                if (idle >= 60)
                {
                    AutoRestart("界面卡死超过 60 秒");
                    return;
                }
            }
        })
        {
            IsBackground = true,
            Name = "AgentDesk.UiWatchdog"
        };
        thread.Start();
    }

    /// <summary>
    /// 界面线程真卡死了，进程自己是刷不回来的——重开一个自己，然后退出这次。
    /// 子会话、后台服务、Agent 都不受影响，新窗口起来会重新连上画面。
    /// 同一个进程只干一次：10 分钟内已经重开过就只记日志，避免来回重启。
    /// </summary>
    private static void AutoRestart(string reason)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                App.Log("[看门狗] 找不到自己的 exe，没法自动重开");
                return;
            }

            var marker = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDesk", "last-auto-restart.txt");
            if (File.Exists(marker)
                && DateTime.Now - File.GetLastWriteTime(marker) < TimeSpan.FromMinutes(10))
            {
                App.Log("[看门狗] 10 分钟内已经自动重开过一次，这次只记日志、不再重开（避免反复重启）");
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {reason}");
            }
            catch
            {
                // 标记写不下去也照样重开：它只是防循环用的。
            }

            // --manual 是"等我点启动"的意思，自动重开时不该带上，否则回来了还要人再点一次。
            var args = Environment.GetCommandLineArgs().Skip(1)
                .Where(a => !string.Equals(a, "--manual", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Contains(' ') ? "\"" + a + "\"" : a);

            // 先把单实例的地盘让出去，不然新进程敲得到门、以为自己多余就退了。
            SingleInstance.ReleaseForRestart(TimeSpan.FromSeconds(3));

            var info = new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false };
            Process.Start(info);
            App.Log($"[看门狗] {reason}，已重开一个自己（{exe} {string.Join(' ', args)}），这次退出");

            // 不用 Environment.Exit：界面线程真卡住时它会等着托管收尾，可能一直退不掉
            // （实测把 UI 线程挂起时，老进程能拖到线程恢复才真正消失）。直接杀自己最干脆。
            NativeMemory.TerminateProcess(NativeMemory.GetCurrentProcess(), 3);
        }
        catch (Exception ex)
        {
            App.Log("[看门狗] 自动重开失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 画面体检：本该显示画面、格子却被压成 0（或控件被隐藏）时先重排，
    /// 重排还救不回来就把画面控件整个重建一次。顺带每分钟留一条状态快照。
    /// </summary>
    private void HealthTick()
    {
        // 主窗口被收起来的时候（专注模式的小窗、托盘、最小化），画面格子本来就是不可见的，
        // 那不是故障。以前没拦这一手，进画中画几秒后看门狗就开始"重排 → 重建画面 → 再连一次"，
        // 在要靠密码的机器上等于每隔几秒弹一次凭据框，画面反而被折腾成白的。
        var windowShowing = IsVisible && WindowState != WindowState.Minimized
                            && _pip is not { IsVisible: true };

        var expectSurface = windowShowing && _surface is { IsConnected: true } && _lastState == "Running" && !_paused
                            && OverlayMask.Visibility != Visibility.Visible;
        var slotW = SurfaceSlot.ActualWidth;
        var slotH = SurfaceSlot.ActualHeight;
        var collapsed = expectSurface && (slotW < 100 || slotH < 100 || !SurfaceSlot.IsVisible);

        _healthSuspect = collapsed ? _healthSuspect + 1 : 0;

        if (_healthSuspect == 3)
        {
            App.Log($"[看门狗] 画面格子没了（{slotW:F0}x{slotH:F0}，可见={SurfaceSlot.IsVisible}），先重排");
            SurfaceSlot.InvalidateMeasure();
            UpdateLayout();
            UpdateSurfaceLayout();
            QueueSettle();
        }
        else if (_healthSuspect >= 8 && (DateTime.UtcNow - _lastHealthRepair).TotalSeconds > 30)
        {
            _lastHealthRepair = DateTime.UtcNow;
            App.Log("[看门狗] 重排没救回来，重建画面控件再连一次");
            _connectRequested = false;
            _deskApplied = false;
            EnsureSurface();
            QueueSettle();
            // 下一轮 ApplyStatus 确认会话仍在后再接画面。
        }

        if ((DateTime.UtcNow - _lastHealthLog).TotalSeconds >= 60)
        {
            _lastHealthLog = DateTime.UtcNow;
            try
            {
                using var self = Process.GetCurrentProcess();
                self.Refresh();
                App.Log($"[体检] 状态={_lastState} 画面={(_surface?.IsConnected == true ? "已连" : "未连")} "
                        + $"窗口={ActualWidth:F0}x{ActualHeight:F0} 格子={slotW:F0}x{slotH:F0} "
                        + $"遮罩={OverlayMask.Visibility} 内存={self.WorkingSet64 / 1048576}MB 句柄={self.HandleCount}");
            }
            catch (Exception ex)
            {
                App.Log("[体检] 记录失败：" + ex.Message);
            }
        }
    }

    // 只允许从 ApplyStatus 进入。托盘还原、控件重建都不能凭缓存发起 RDP。
    private async void EnsureSurfaceConnected(StatusDto status)
    {
        // 画面在托盘里被释放了：别偷偷重建重连。
        // 轮询一秒一次，不拦住的话刚释放就立刻又建一个，等于白省一轮内存。
        // 用户回到主界面时（ExitFocusMode）会把标记清掉并主动重连。
        if (_surfaceReleased || (status.BackgroundHost && (!IsVisible || !ShowInTaskbar)))
        {
            return;
        }

        if (_connectRequested || _connecting)
        {
            return;
        }

        // 布局还没铺开就连接的话，RDP 控件会先按一个很小的尺寸画，等下次布局才补齐。
        if (!IsLoaded || SurfaceSlot.ActualWidth < 240 || SurfaceSlot.ActualHeight < 160)
        {
            return;
        }

        // 断开状态隔一会儿才重试一次，避免抖动式重连。
        // 连不上时逐次拉长间隔：等凭据框的那段时间里，每 6 秒硬连一次都会抛一个异常，
        // 日志和界面都被刷得看不出真问题。
        // 后台常驻例外：这时对面要先松手才连得上，前几次失败是正常等待，间隔压短（3~8 秒）。
        var retrySeconds = _connectFailures <= 0
            ? 6
            : status.BackgroundHost
                ? Math.Min(8, 3 + _connectFailures)
                : Math.Min(30, 10 + _connectFailures * 5);
        if (_lastConnectAttempt != DateTime.MinValue && (DateTime.Now - _lastConnectAttempt).TotalSeconds < retrySeconds)
        {
            return;
        }

        // 258（没有远程桌面客户端访问许可证）这类失败会把 RDP 控件实例的内部连接状态弄脏：
        // 现场规律很稳定——控制台启动后第一次连接必成，之后同一个进程里所有重连都报 258。
        // 靠退避等待解决不了，唯一稳的路子是把控件整个扔掉重建，等于把客户端状态清零。
        if (_connectFailures > 0 && _surface is not null)
        {
            App.Log($"重连前重建 RDP 控件（累计失败 {_connectFailures} 次）");
            DropSurface();
        }

        EnsureSurface();
        if (_surface is null)
        {
            return;
        }

        // 后台常驻时 Host 自己连着子会话（它是会话的载体）。一个子会话同时只接受一个 RDP 客户端，
        // 控制台这时候直连只会拿到 ExtendedDisconnectReason=0 的"内部错误"，然后无限重试。
        // 连之前先请 Host 断开自己的控件：会话不注销，Agent 继续在里头干活，控制台随后接上同一个会话。
        // 首次连接和每次重连各发一次即可（Host 那边幂等：本来没连着就直接回 true）。
        if (status.BackgroundHost && (!_surfaceYielded || _connectFailures > 0))
        {
            _surfaceYielded = true;
            try
            {
                var reply = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.YieldSurface));
                App.Log("请 Host 让出画面：" + (reply.Ok ? "成功" : "没成") + " · " + reply.Message);
                if (reply.Ok)
                {
                    // 断开是异步落地的：会话要从 Active 转到 Disconnected，控制台才连得上。
                    // 这个转换耗时不定（实测 1~10 秒），盯着服务端的会话状态比死等固定秒数稳：
                    // 一转到 Disconnected 就立刻去连，不用再撞一次"内部错误"。
                    var deadline = DateTime.UtcNow.AddSeconds(12);
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(400);
                        try
                        {
                            var probe = await Task.Run(() =>
                                new IpcClient().Send<ResponseDto>(Commands.SessionState));
                            if (string.Equals(probe.Message, "Disconnected", StringComparison.OrdinalIgnoreCase))
                            {
                                App.Log("会话已转 Disconnected，开始连画面");
                                break;
                            }
                        }
                        catch
                        {
                            // 查不到就当它还在转，交给超时兜底。
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("请 Host 让出画面出错：" + ex.Message);
            }
        }

        _connecting = true;
        _lastConnectAttempt = DateTime.Now;
        try
        {
            // 自适应缩放时会话一开始就按目标档位建，之后窗口再变也不重设。
            var (connectW, connectH) = App.Settings.AdaptiveScale
                ? FixedDesktopSize ?? (1920, 1080)
                : (1920, 1080);

            // 存过子会话密码就自动登录，不用每次在画面上手输。
            _surface.Password = App.Settings.SessionPassword;

            // RDP 连不到旧会话时会自行新建。控件初始化期间也可能发生注销，
            // 所以接已有画面前，再核对该会话里的 Agent 进程。
            if (status.State == "Running" && !SessionGuard.CollectAgentSessions().Contains(status.ChildSessionId))
            {
                App.Log($"会话 {status.ChildSessionId} 的 Agent 已不在，跳过画面连接");
                return;
            }

            var ok = _surface.Connect(connectW, connectH, out var error);
            _connectRequested = ok;
            _connectFailures = ok ? 0 : _connectFailures + 1;

            // 连接会把客户端的输入开关冲回默认（开）。上次退出前是观看模式的话，
            // 这里必须再压一次，不然界面写着"只读"、人却能在画面里点。
            if (ok)
            {
                _surface.SetInputEnabled(!_watchMode);
            }
            if (!ok)
            {
                ActionText.Text = "画面连接失败：" + error;
                App.Log("RDP 连接失败：" + error);
            }
            else
            {
                App.Log("已发起 ConnectToChildSession");
            }
        }
        finally
        {
            _connecting = false;
        }
    }

    private void ShowOverlay(string title, string body, string? actionText, bool restartHost = false,
        Brush? dot = null, bool busy = false)
    {
        // 弹窗正在等用户回答时先不摆卡片：两层半透明叠一起看不清，关掉后下一轮 poll 会补上。
        if (_modalChoiceTcs is not null)
        {
            return;
        }

        OverlayTitle.Text = title;
        OverlayBody.Text = body;
        OverlayDot.Fill = dot ?? AmberDot;
        _overlayRestartHost = restartHost;
        OverlayAction.Content = actionText ?? "";
        OverlayAction.Visibility = actionText is null ? Visibility.Collapsed : Visibility.Visible;
        // 等待态里按钮按不动——正在起的时候连点会拉出第二个 Host。
        OverlayAction.IsEnabled = !busy;

        // 等待态（建会话、接画面）在同一块位置转圈，别让人盯着一句"正在…"发呆
        OverlayIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        OverlayBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        OverlayMask.Visibility = Visibility.Visible;
        UpdateOverlayDetail();

        // 遮罩是 WPF 元素，盖不住真正的 HWND。没画面的时候必须把它藏起来，
        // 否则裸的 ActiveX 白底会顶在最上面，提示卡片根本看不见。
        SetSurfaceHostVisible(false);
    }

    // ---------------------------------------------------------------- 权限

    /// <summary>没有管理员令牌时，画面区只摆这一张卡：说清原因，给一个去提权的按钮。</summary>
    private void ShowElevationOverlay(string? error = null)
    {
        SetDot(RedDot);
        SubtitleText.Text = "没有 Agent 在操作";
        StatusText.Text = "缺少管理员权限";
        ActionText.Text = "没有管理员权限：分身建不出来";

        // 弹层开着的时候别再摆一遍卡片：两块内容一样，叠在一起只剩乱。
        if (ElevationSheet.Visibility == Visibility.Visible)
        {
            OverlayMask.Visibility = Visibility.Collapsed;
            return;
        }

        if (!_paused)
        {
            ShowOverlay("需要管理员权限",
                error ?? "创建子会话要用管理员权限。没有权限也能打开控制台，但分身建不出来、画面也接不进来。",
                "以管理员身份启动", dot: RedDot);
        }

        // ShowOverlay 会把诊断行刷成通用状态，这里换成权限视角的三行。
        OverlayRdp.Text = "当前权限：标准用户";
        OverlaySession.Text = "无法创建子会话";
        OverlayDetail.Text = "状态: 未授权 | RDP: 未连接 | 分身会话: 无 | 后台服务: 未启动";
    }

    /// <summary>进窗口时弹一次，讲清为什么需要管理员；关掉之后卡片还在，随时能点。</summary>
    private void ShowElevationDialog()
    {
        ElevationError.Visibility = Visibility.Collapsed;
        ElevationSheet.Visibility = Visibility.Visible;
        OverlayMask.Visibility = Visibility.Collapsed;
        App.Log("权限弹层已打开");
    }

    private void OnElevationLaterClick(object sender, RoutedEventArgs e)
    {
        App.Log("点了先看看界面，收起权限弹层");
        ElevationSheet.Visibility = Visibility.Collapsed;
        ShowElevationOverlay();
    }

    private void OnElevationNowClick(object sender, RoutedEventArgs e) => RunElevated();

    /// <summary>以管理员身份重开一个自己，然后把当前这个（没权限的）关掉。</summary>
    private void RunElevated() => RunElevated("--manual");

    /// <summary>
    /// 带参数版的提权重启。返回 true 表示新进程已经发出、当前这个正在退出；
    /// false 表示没成（UAC 被取消、或者启动失败），调用方要把状态退回去。
    /// </summary>
    private bool RunElevated(string arguments)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            ElevationError.Text = "找不到自身路径，没法提权重启。从资源管理器里再双击一次吧。";
            ElevationError.Visibility = Visibility.Visible;
            return false;
        }

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                // 提权只是换个权限跑界面，不代表用户要开分身：带上开关，
                // 新进程起来先停在"等你点启动"，不自己接管会话。
                Arguments = arguments,
            };
            System.Diagnostics.Process.Start(startInfo);
            App.Log("已请求以管理员身份重启" + (arguments == "--manual" ? "" : "（" + arguments + "）"));

            // 这次退出是"换个身份继续"，不是用户要关程序：别让收进托盘 / 注销分身那套流程插进来。
            _forceClose = true;
            _timer.Stop();
            System.Windows.Application.Current.Shutdown();
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // UAC 上点了「否」：留在界面里，把结果说清楚，别假装成功。
            App.Log("用户取消了 UAC，未启动分身");
            ElevationError.Text = "已取消提权。没有管理员权限就建不出子会话，所以分身不会启动——随时可以再试。";
            ElevationError.Visibility = Visibility.Visible;
            ShowElevationOverlay();
            return false;
        }
        catch (Exception ex)
        {
            App.Log("提权重启失败：" + ex);
            ElevationError.Text = "提权失败：" + ex.Message;
            ElevationError.Visibility = Visibility.Visible;
            return false;
        }
    }

    /// <summary>把"现在到底什么状态"写进卡片里的诊断框，免得只剩一句干等。</summary>
    private void UpdateOverlayDetail()
    {
        var rdp = _surface?.IsConnected == true;
        var host = _hostOnline;
        var state = string.IsNullOrEmpty(_lastState) ? "未启动" : StateText(_lastState);

        OverlayRdp.Text = rdp ? "RDP 已连接" : "RDP 未连接";
        OverlaySession.Text = _lastSessionId > 0 ? $"桌面分身会话 {_lastSessionId}" : "桌面分身会话未创建";

        // 写成"分身会话 N（Windows 会话号）"：这个数字是系统的登录会话 ID，
        // 不是"第几次启动"，每次重建分身都会换一个，所以别让人误以为是序号。
        OverlayDetail.Text = $"状态: {state} | RDP: {(rdp ? "已连接" : "未连接")} | " +
                             $"分身会话: {(_lastSessionId > 0 ? _lastSessionId + "（Windows 会话号）" : "无")} | " +
                             $"后台服务: {(host ? "在线" : "未运行")}";
    }

    private void HideOverlay()
    {
        OverlayMask.Visibility = Visibility.Collapsed;
        if (!_paused)
        {
            SetSurfaceHostVisible(true);
        }
    }

    /// <summary>
    /// 注销后的诊断行要照实说：Host 那边状态还没轮询过来的时候，
    /// 直接读 status 会写出"RDP 已连接 · 会话 9"这种自相矛盾的话。
    /// </summary>
    private void ApplyLoggedOffDetail()
    {
        OverlayRdp.Text = "RDP 未连接";
        OverlaySession.Text = "桌面分身会话已注销";
        OverlayDetail.Text = $"状态: 已注销 | RDP: 未连接 | 分身会话: 无 | " +
                             $"后台服务: {(_hostOnline ? "在线" : "未运行")}";

        // 画面区现在是空的：那句"连接成功后…"留在注销状态里读起来像还在等连接。
        OverlayHint.Text = "会话已注销，这块区域空着。点「重新开一个分身」会新建一个子会话（约 15 秒）。";
    }

    /// <summary>把画面区那句提示恢复成连接前的默认说法。</summary>
    private void RestoreOverlayHint()
    {
        var wanted = "连接成功后，这块区域会换成子会话的真实画面。\n键鼠可以直接在画面里操作，不用切窗口。";
        if (OverlayHint.Text != wanted)
        {
            OverlayHint.Text = wanted;
        }
    }

    private void SetSurfaceHostVisible(bool visible)
    {
        if (_surface is null)
        {
            return;
        }

        // 弹窗开着的时候画面控件必须一直藏着：它是独立 HWND，永远画在 WPF 之上，
        // 放回来就把遮罩和卡片一起盖掉了。等弹窗关掉再恢复。
        if (visible && _modalChoiceTcs is not null)
        {
            return;
        }

        var target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_surface.Host.Visibility != target)
        {
            _surface.Host.Visibility = target;
        }

        if (visible)
        {
            // 从 Collapsed 回来时它记着隐藏前的尺寸，必须重排，否则画面停在旧大小。
            ForceHostRelayout();
            _ = SettleAsync(++_settleToken);
        }
    }

    // ---------------------------------------------------------------- 工具条按钮

    private async void OnWatchClick(object sender, RoutedEventArgs e)
    {
        var next = !_watchMode;
        _busyWithClick = true;
        try
        {
            var response = await Task.Run(() =>
                new IpcClient().Send<ResponseDto>(Commands.WatchMode, new { enabled = next }));
            if (response?.Ok != true)
            {
                ActionText.Text = "观看模式切换失败：" + (response?.Message ?? "后台服务无响应");
                return;
            }

            _watchMode = next;
            ApplyWatchUi();
            UpdateBadge();
            ActionText.Text = next ? "观看模式已开启：鼠标键盘不会进子会话，AI 照常操作" : "观看模式已关闭：可以直接操作子会话";
        }
        catch (Exception ex)
        {
            ActionText.Text = "观看模式切换失败：" + ex.Message;
        }
        finally
        {
            _busyWithClick = false;
        }
    }

    private void ApplyWatchUi()
    {
        _surface?.SetInputEnabled(!_watchMode);
        SetButtonLabel(WatchButton, _watchMode ? "退出观看" : "观看模式",
            App.Settings.ShowIcons && App.Settings.IconOnly);
        WatchIcon.Symbol = _watchMode ? SymbolRegular.EyeOff24 : SymbolRegular.Eye24;
        WatchButton.Appearance = _watchMode
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
    }

    private void ApplyButtonIcons()
    {
        var show = App.Settings.ShowIcons;
        var iconOnly = show && App.Settings.IconOnly;

        WatchButton.Icon = show ? WatchIcon : null;
        TakeoverButton.Icon = show ? TakeoverIcon : null;
        PauseButton.Icon = show ? PauseIcon : null;
        ShotButton.Icon = show ? ShotIcon : null;
        PipButton.Icon = show ? PipIcon : null;
        MenuButton.Icon = show ? MenuIcon : null;

        SetButtonLabel(WatchButton, _watchMode ? "退出观看" : "观看模式", iconOnly);
        SetTakeoverLabel(_takeoverLabelPaused ?? false, iconOnly);
        SetButtonLabel(PauseButton, _paused ? "继续预览" : "暂停预览", iconOnly);
        SetButtonLabel(ShotButton, "抓一帧", iconOnly);
        SetButtonLabel(PipButton, "画中画", iconOnly);
        SetButtonLabel(MenuButton, "控制中心", iconOnly);
    }

    /// <summary>
    /// 「接管 / 交还」这一个按钮两种状态：文字、图标、悬停提示都跟着换。
    /// 只留图标时文字进提示，免得人看不出这一下是接管还是交还。
    /// </summary>
    /// <param name="iconOnly">
    /// 传 null 就按当前设置算。点按钮和自动接管那条路不走设置页，以前默认 false，
    /// 结果按钮会先长出「交还」两个字、下一秒轮询又收回图标——就是那个闪。
    /// </param>
    private void SetTakeoverLabel(bool paused, bool? iconOnly = null)
    {
        var only = iconOnly ?? (App.Settings.ShowIcons && App.Settings.IconOnly);
        var enabled = _agentAttached;

        // 这一句每秒的 status 轮询都会走到。内容没变就别碰按钮：
        // 每帧重设 ToolTip 会让鼠标停在上头时提示反复弹出、按钮跟着闪。
        if (_takeoverLabelPaused == paused && _takeoverLabelIconOnly == only && _takeoverLabelEnabled == enabled)
        {
            return;
        }

        _takeoverLabelPaused = paused;
        _takeoverLabelIconOnly = only;
        _takeoverLabelEnabled = enabled;

        var text = paused ? "交还" : "接管";

        // 这里不用 SetButtonLabel：它先把提示设成两个字的标签，再被下面的长说明覆盖。
        // 鼠标正停在按钮上时，这两次赋值会让提示"冒出来—缩回去"，看起来就是闪。
        TakeoverButton.Content = only ? null : text;
        TakeoverButton.Padding = only ? new Thickness(8, 0, 8, 0) : new Thickness(11, 0, 11, 0);
        TakeoverButton.IsEnabled = enabled;

        // 灰着的时候要说明白为什么灰：不然人只会以为程序坏了，反复去点。
        TakeoverButton.ToolTip = !enabled
            ? "现在没有 agent 在操作这个分身，接管 / 交还都用不上。等 agent 连上来动手之后，这个按钮才会亮。"
            : paused
                ? "把画面交回给 agent：交还时它会收到你动了多久、改了什么。"
                : "把画面交给你：agent 的点击输入暂停，你直接操作。也可以直接在画面上动手，会自动接管。";

        TakeoverIcon.Symbol = paused ? SymbolRegular.ArrowUndo24 : SymbolRegular.HandRight24;
    }

    private bool? _takeoverLabelPaused;
    private bool _takeoverLabelIconOnly;
    private bool _takeoverLabelEnabled;

    /// <summary>本地说了算的接管状态，持续到 <see cref="_takeoverLocalUntilTicks"/>。</summary>
    private bool _takeoverLocalPaused;
    private long _takeoverLocalUntilTicks;

    /// <summary>
    /// 点了按钮或自动接管之后，Host 的 status 还会落后一拍（命令在路上）。
    /// 那一拍里轮询会把按钮按旧状态重画一次，人看到的就是图标跳一下、提示闪一下。
    /// 这几秒内以本地为准，等 status 追上来再交给它。
    /// </summary>
    private void MarkTakeoverLocal(bool paused, int holdMs = 3000)
    {
        _takeoverLocalPaused = paused;
        _takeoverLocalUntilTicks = Environment.TickCount64 + holdMs;
        SetTakeoverLabel(paused);
    }

    /// <summary>只留图标时摘掉文字、按钮收成正方形，文字挪进悬停提示。</summary>
    private static void SetButtonLabel(Wpf.Ui.Controls.Button button, string text, bool iconOnly)
    {
        button.Content = iconOnly ? null : text;
        button.ToolTip = iconOnly ? text : null;
        button.Padding = iconOnly ? new Thickness(8, 0, 8, 0) : new Thickness(11, 0, 11, 0);
    }

    private void UpdateBadge()
    {
        var show = _badgeOn && _lastState is "Running" or "Launching";
        WatchBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BadgeText.Text = _watchMode ? "观看中 · 键鼠屏蔽" : "可接管";
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        if (_surface is not null)
        {
            _surface.Host.Visibility = _paused ? Visibility.Collapsed : Visibility.Visible;
        }
        SetButtonLabel(PauseButton, _paused ? "继续预览" : "暂停预览",
            App.Settings.ShowIcons && App.Settings.IconOnly);
        PauseIcon.Symbol = _paused ? SymbolRegular.Play24 : SymbolRegular.Pause24;
        PauseButton.Appearance = _paused
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
        if (_paused)
        {
            ShowOverlay("预览已暂停", "子会话还在后台跑，点「继续预览」把画面接回来。", null, dot: GrayDot);
        }
        else
        {
            HideOverlay();
            _lastConnectAttempt = DateTime.MinValue;
            _connectRequested = _surface?.IsConnected == true;
        }
    }

    /// <summary>
    /// 专注模式：点「画中画」就把主窗口收起来，只留那个置顶小窗。
    /// 小窗里点 ×、点「恢复」、双击画面都回主界面；主界面回到前台时小窗关掉。
    /// </summary>
    private void OnPipClick(object sender, RoutedEventArgs e)
    {
        if (_pip is { IsVisible: true })
        {
            // 主窗口还看得见的时候点按钮，等于退出专注模式。
            ExitFocusMode();
            return;
        }

        EnterFocusMode();
    }

    /// <summary>
    /// 画中画有没有东西可看：得有一个真在跑的会话。注销 / 空闲 / 失败时都没有，
    /// 这时候点它只会顺带把新会话建起来，用户会以为注销没生效。
    /// </summary>
    private static bool PipAvailable(StatusDto? status) =>
        status is { ChildSessionId: > 0 }
        && status.State is not ("Idle" or "LoggingOff" or "LoggedOff" or "Failed");

    /// <summary>进专注模式：只留小窗，主窗口（和任务栏图标）一起收掉。托盘的「专注模式」走同一条路。</summary>
    private void EnterFocusMode()
    {
        // 兜底：托盘菜单和按钮都已经变灰了，这里再拦一道，防的是状态还没轮询过来的那几百毫秒。
        if (!PipAvailable(_lastStatus))
        {
            ActionText.Text = "还没有分身会话，画中画没有画面可看";
            return;
        }

        ShowSessionPreview(activate: true);
    }

    private bool _previewOffered;

    private void UpdateSessionPreview(StatusDto status)
    {
        if (status.State is "Idle" or "LoggingOff" or "LoggedOff" or "Failed")
        {
            CloseSessionPreview();
            return;
        }

        // 每轮会话只自动弹一次。用户已经打开主窗口或主动收起小窗时，不再打断。
        if (!_previewOffered && status.BackgroundHost && _backgroundMode)
        {
            _previewOffered = true;
            if (!IsVisible || !ShowInTaskbar)
            {
                ShowSessionPreview(activate: false);
            }
        }

        if (_pip is { IsVisible: true })
        {
            _pip.UpdateStatus(status);
            if (status.State == "Running")
            {
                SetPipState(true);
            }
        }
    }

    private void CloseSessionPreview()
    {
        _previewOffered = false;
        if (_pip is { IsVisible: true })
        {
            _pip.RefreshPause();
            _pip.Hide();
            SetPipState(false);
            App.Log("分身已结束，收起画中画");
        }
    }

    private void ShowSessionPreview(bool activate)
    {
        if (_pip is null)
        {
            _pip = new PipWindow(this);
            _pip.RestoreRequested += ExitFocusMode;
            // 窗口被别人真关掉（关闭主窗口、系统关窗、以后可能的快捷键）时，
            // 字段要跟着置空，否则下次点按钮会在一个已关闭的窗口上 Show()，直接抛异常。
            _pip.Closed += (_, _) =>
            {
                _pip = null;
                SetPipState(false);
            };
        }

        _pip.ShowAgain(activate);
        _pip.UpdateStatus(_lastStatus);
        SetPipState(true);
        ActionText.Text = "已进入专注模式：鼠标移上去点「恢复」回来";

        // 主窗口收掉，屏幕只剩小窗。任务栏图标一起消失，别再让人以为程序挂了。
        Hide();
    }

    /// <summary>托盘单击 / 菜单「打开主界面」：从托盘（或专注模式）回到主界面。</summary>
    private void RestoreFromTray()
    {
        BackgroundLog.Write("托盘点击 · 回到主界面");
        ExitFocusMode();
    }

    /// <summary>托盘菜单「退出」：这是明确要退，不再问。</summary>
    /// <summary>
    /// 托盘菜单里点「退出」= 全退：注销分身（子会话、agent 一起停）再关控制台，
    /// 不放着一个看不见的后台服务继续跑。
    /// </summary>
    private void QuitFromTray()
    {
        BackgroundLog.Write("托盘菜单 · 点了退出（注销分身并关控制台）");
        _askingClose = true;
        Dispatcher.InvokeAsync(async () =>
        {
            _timer.Stop();
            App.Exiting = true;
            try
            {
                await ShutdownAgentAsync("正在注销分身…");
            }
            finally
            {
                _askingClose = false;
                _forceClose = true;
                _timer.Stop();
                if (_pip is not null)
                {
                    _pip.Close();
                    _pip = null;
                }

                Close();
            }
        });
    }

    /// <summary>把控制台收进托盘：任务栏、屏幕都腾出来，后台照跑，操作不打断。</summary>
    private void HideToTray(string note)
    {
        BackgroundLog.Write("收进托盘 · " + note);

        if (_pip is { IsVisible: true })
        {
            _pip.Hide();
            _pip.RefreshPause();
            SetPipState(false);
        }

        Hide();
        ActionText.Text = note;

        if (!_trayBalloonShown)
        {
            _trayBalloonShown = true;
            _tray?.Balloon("AgentDesk 还在跑", "单击右下角托盘图标回来（图标可能收在 ∧ 里）；右键可以退出。");
        }

        // 窗口收起来了，顺手把托管堆和闲置工作集还回去。
        // 只做一次、且只在收托盘时做：主界面又看不见，几百毫秒的停顿无感。
        TrimMemory();

        // 设置里开了「收进托盘 60 秒后释放画面」：待够一分钟就把 mstscax 整个丢掉。
        // agent 在子会话里干活不依赖这块画面缓冲，后台照跑；回来时重连一次就行。
        if (App.Settings.ReleaseSurfaceOnTray && _surface is { IsConnected: true })
        {
            ScheduleTrayRelease();
        }
    }

    /// <summary>60 秒后释放画面。期间回到主界面就取消。</summary>
    private void ScheduleTrayRelease()
    {
        if (_trayReleaseTimer is null)
        {
            _trayReleaseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _trayReleaseTimer.Tick += (_, _) =>
            {
                _trayReleaseTimer!.Stop();
                ReleaseSurfaceForTray();
            };
        }

        _trayReleaseTimer.Stop();
        _trayReleaseTimer.Start();
        App.Log("已在托盘待命：60 秒后释放画面");
    }

    private void CancelTrayRelease()
    {
        if (_trayReleaseTimer is { IsEnabled: true })
        {
            _trayReleaseTimer.Stop();
            App.Log("回到主界面，取消释放画面");
        }
    }

    /// <summary>
    /// 把画面控件整个丢掉，只留托盘。
    /// 复用 RebuildSurface 那套归零动作：_connectRequested / _deskApplied 必须清掉，
    /// 否则回来时以为还连着、不重连，界面就是一块空白。
    /// </summary>
    private void ReleaseSurfaceForTray()
    {
        if (_surface is null)
        {
            return;
        }

        var before = 0L;
        try { before = Process.GetCurrentProcess().PrivateMemorySize64; } catch { }

        var old = _surface;
        _surface = null;
        try
        {
            SurfaceSlot.Children.Remove(old.Host);
            old.Dispose();
        }
        catch (Exception ex)
        {
            App.Log("释放画面失败：" + ex.Message);
        }

        _connectRequested = false;
        _connecting = false;
        _deskApplied = false;
        _lastConnectAttempt = DateTime.MinValue;
        _displayModeDirty = true;
        _displayLayoutDirty = true;
        _surfaceReleased = true;

        TrimMemory();

        try
        {
            var after = Process.GetCurrentProcess().PrivateMemorySize64;
            App.Log($"收托盘满 60 秒，已释放画面：Private {before / 1048576} MB → {after / 1048576} MB");
        }
        catch
        {
            App.Log("收托盘满 60 秒，已释放画面");
        }
    }

    /// <summary>
    /// 回收一轮托管堆，再让系统把闲置的物理页收走。
    /// 画面还在跑的时候 RDP 自己的缓冲是原生内存，这里碰不到，降的主要是控制台自己那一份。
    /// </summary>
    private void TrimMemory()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Optimized, false, false);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Optimized, false, false);

                // WS 回收：Private 不变，但任务管理器「内存」那一列会回到真实用到的量。
                var process = Process.GetCurrentProcess();
                _ = NativeMemory.EmptyWorkingSet(process.Handle);
            }
            catch (Exception ex)
            {
                App.Log("收托盘回收内存失败：" + ex.Message);
            }
        }), DispatcherPriority.ApplicationIdle);
    }

    private static class NativeMemory
    {
        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

        /// <summary>把闲置的物理页还给系统（等价于 psapi 的 EmptyWorkingSet）。</summary>
        public static bool EmptyWorkingSet(IntPtr processHandle) =>
            SetProcessWorkingSetSize(processHandle, new IntPtr(-1), new IntPtr(-1));

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        public static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);
    }

    /// <summary>
    /// 第二次启动被拦下时，把已有窗口从「收在托盘 / 最小化 / 被别的窗口挡着」拉回前台。
    /// </summary>
    /// <summary>
    /// 后台常驻（登录时由计划任务带 <c>--background</c> 拉起）：窗口搬到屏幕外、托盘留个图标，
    /// 后台服务先起来但先不建会话——agent 第一条命令到了再按需建，省得白占那个唯一的子会话名额。
    /// </summary>
    internal async void EnterBackgroundMode()
    {
        _backgroundMode = true;
        BackgroundLog.Write("进入后台常驻 · 窗口摆到屏幕外，只留托盘");

        // Show() 之后窗口还没被摆位，Left/Top 可能是 NaN——那样记下来的是个空值，
        // 回头叫回窗口就只能算出个离屏坐标（实测停在 -21845）。这里按工作区居中兜个底。
        var area = SystemParameters.WorkArea;
        var width = double.IsNaN(Width) || Width <= 0 ? (ActualWidth > 0 ? ActualWidth : 1300) : Width;
        var height = double.IsNaN(Height) || Height <= 0 ? (ActualHeight > 0 ? ActualHeight : 830) : Height;
        // 后台常驻时 App 会在 Show 之前就把窗口摆到 -32000，所以「已经在屏幕外」也要按工作区居中算，
        // 否则回头点托盘叫回来，窗口会停在一个看不见的地方。
        _backgroundLeft = double.IsNaN(Left) || Left < -30000 ? area.Left + Math.Max(0, (area.Width - width) / 2) : Left;
        _backgroundTop = double.IsNaN(Top) || Top < -30000 ? area.Top + Math.Max(0, (area.Height - height) / 2) : Top;

        MoveOffscreen("后台常驻：agent 随时可用");
        _tray?.SetStatus("后台常驻", "等 agent 的命令");
        App.Log($"后台常驻模式：不显示主窗口，会话按需创建（记下位置 {_backgroundLeft:F0},{_backgroundTop:F0}）");

        if (!_elevated)
        {
            App.Log("后台常驻：当前没有管理员权限，后台服务拉不起来，等用户打开窗口再提权");
            return;
        }

        try
        {
            if (await Task.Run(IpcClient.IsHostRunning))
            {
                return;
            }

            await StartHostAsync();
        }
        catch (Exception ex)
        {
            App.Log("后台常驻：拉起后台服务失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 护栏在上一次启动里拦下了一个误启动的副本：事情已经处理完，不需要任何操作，
    /// 所以在底部状态条留一句就够，不弹模态框——弹了反而像出了故障。
    /// </summary>
    internal void ShowGuardNotice()
    {
        ActionText.Text = "已自动拦下一次误启动，不影响使用";
    }

    /// <summary>把窗口挪到屏幕外：看着像关了，其实布局和画面连接都还在。</summary>
    private void MoveOffscreen(string note)
    {
        ShowInTaskbar = false;
        Left = -32000;
        Top = -32000;
        ActionText.Text = note;
    }

    /// <summary>从后台回到人眼前：任务栏图标回来，窗口挪回原来的位置（每次都算一遍，幂等）。</summary>
    private void RestoreFromBackground()
    {
        if (!_backgroundMode)
        {
            return;
        }

        ShowInTaskbar = true;
        var area = SystemParameters.WorkArea;
        var width = double.IsNaN(Width) || Width <= 0 ? (ActualWidth > 0 ? ActualWidth : 1300) : Width;
        var height = double.IsNaN(Height) || Height <= 0 ? (ActualHeight > 0 ? ActualHeight : 830) : Height;
        var left = double.IsNaN(_backgroundLeft) ? area.Left + Math.Max(0, (area.Width - width) / 2) : _backgroundLeft;
        var top = double.IsNaN(_backgroundTop) ? area.Top + Math.Max(0, (area.Height - height) / 2) : _backgroundTop;

        // 分辨率变小过也不至于跑到屏幕外：夹回工作区。
        left = Math.Min(Math.Max(left, area.Left), Math.Max(area.Left, area.Right - width));
        top = Math.Min(Math.Max(top, area.Top), Math.Max(area.Top, area.Bottom - height));

        if (Math.Abs(Left - left) > 0.5 || Math.Abs(Top - top) > 0.5)
        {
            Left = left;
            Top = top;
        }
    }

    private void BringToFront()
    {
        try
        {
            RestoreFromBackground();
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            ShowInTaskbar = true;
            Activate();
            Topmost = true;
            Topmost = false;

            // Activate 在别的进程正占着前台时会被系统忽略，补一记 Win32 的强制置前。
            // 另外顺手处理"窗口被 Win32 藏起来"这种 WPF 自己不知道的形态：Show() 只管 WPF 那一层。
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                if (!NativeMemory.IsWindowVisible(handle))
                {
                    NativeMemory.ShowWindow(handle, 5); // SW_SHOW
                }

                if (NativeMemory.IsIconic(handle))
                {
                    NativeMemory.ShowWindow(handle, 9); // SW_RESTORE
                }

                NativeMemory.SetForegroundWindow(handle);
            }

            CancelTrayRelease();
        }
        catch (Exception ex)
        {
            App.Log("亮窗口失败：" + ex.Message);
        }
    }

    /// <summary>从小窗回到主界面：先亮主窗口，再收掉小窗（顺序反了会闪一下桌面）。</summary>
    private void ExitFocusMode()
    {
        // 回来了就别再释放画面。
        CancelTrayRelease();

        RestoreFromBackground();

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;

        if (_pip is not null)
        {
            _pip.Hide();
            _pip.RefreshPause();
        }

        SetPipState(false);
        ActionText.Text = "已回到主界面";

        // 从托盘打开只恢复界面。先问 Host，避免用上次的 Running 或尚未初始化的状态建会话。
        _surfaceReleased = false;
        UpdateSurfaceLayout();
        QueueSettle();
        _ = PollAsync();
    }

    private void SetPipState(bool on)
    {
        // 入口只在标题栏那一个按钮上，菜单里的重复项已经删了。
        PipButton.Appearance = on
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;

        // 小窗里画面整体缩小，指示圈跟着放大一档，不然"agent 在点哪儿"就看不见了。
        // 发不出去（会话没起、后台服务不在）也无所谓，这只是观感。
        if (_lastStatus?.State != "Running" || !_hostOnline)
        {
            _pipPointerSize = false;
            return;
        }

        if (_pipPointerSize != on)
        {
            _pipPointerSize = on;
            var size = on ? PipPointerSize : NormalPointerSize;
            _ = Task.Run(() =>
            {
                try { new IpcClient().Send<ResponseDto>(Commands.Pointer, new { size }); }
                catch { /* 后台服务不在，下次画中画切换会再发 */ }
            });
        }
    }

    /// <summary>指示圈在普通窗口里的直径（子会话桌面像素）。</summary>
    private const int NormalPointerSize = 80;

    /// <summary>画中画小窗里的直径：画面大约缩到一半，圈也得粗一点才看得见。</summary>
    private const int PipPointerSize = 136;

    /// <summary>上次是按哪一档发的，避免每次界面刷新都发一遍同样的命令。</summary>
    private bool? _pipPointerSize;

    private async void OnShotClick(object sender, RoutedEventArgs e)
    {        ShotButton.IsEnabled = false;
        ActionText.Text = "正在抓一帧…";
        try
        {
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Snapshot));
            if (response?.Ok == true && !string.IsNullOrEmpty(response.Message))
            {
                if (App.Settings.OpenShotFolder)
                {
                    ActionText.Text = "已保存：" + response.Message;
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{response.Message}\"") { UseShellExecute = true });
                }
                else
                {
                    // 关掉"打开文件夹"的人多半在连拍：只留路径，别让资源管理器一窗接一窗。
                    ActionText.Text = "已保存（没打开文件夹）：" + response.Message;
                }
            }
            else
            {
                ActionText.Text = "抓帧失败：" + (response?.Message ?? "后台服务无响应");
            }
        }
        catch (Exception ex)
        {
            ActionText.Text = "抓帧失败：" + ex.Message;
        }
        finally
        {
            ShotButton.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------- 控制中心

    private void OnMenuClick(object sender, RoutedEventArgs e)
    {
        if (MenuButton.ContextMenu is null)
        {
            return;
        }

        MenuButton.ContextMenu.PlacementTarget = MenuButton;
        MenuButton.ContextMenu.IsOpen = true;
    }

    // ---------------------------------------------------------------- 设置

    private UiSettings? _settingsBackup;

    // 设置抽屉开着的时候，画面相关项有没有被动过。只有动过才重排/重设会话分辨率：
    // 以前关抽屉每次都无条件"关缩放 → 重设分辨率 → 再开缩放 → 整窗重绘"，
    // 明明只是改了图标显示，画面也要白闪两下。
    private bool _displayModeDirty;   // 画面自适应缩放 / 会话分辨率
    private bool _displayLayoutDirty; // 固定比例 / 铺满可用区域

    /// <summary>
    /// 设置做成右侧抽屉：RDP 画面是真正的 HWND，WPF 浮层盖不住它，
    /// 以前把画面藏掉再弹对话框，看起来就像"打开设置画面就黑了"。
    /// </summary>
    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        _settingsBackup = App.Settings.Clone();
        _displayModeDirty = false;
        _displayLayoutDirty = false;

        ThemeSystemRadio.IsChecked = App.Settings.Theme == "system";
        ThemeDarkRadio.IsChecked = App.Settings.Theme == "dark";
        ThemeLightRadio.IsChecked = App.Settings.Theme == "light";
        IconCheck.IsChecked = App.Settings.ShowIcons;
        IconOnlyCheck.IsChecked = App.Settings.IconOnly;
        IconOnlyCheck.IsEnabled = App.Settings.ShowIcons;
        AutoTakeoverCheck.IsChecked = App.Settings.AutoTakeover;
        AutoReleaseBox.Text = App.Settings.AutoReleaseSecondsEffective.ToString();
        AutoReleaseBox.IsEnabled = App.Settings.AutoTakeover;
        AdaptiveCheck.IsChecked = App.Settings.AdaptiveScale;
        AspectCheck.IsChecked = App.Settings.LockAspect;
        FillCheck.IsChecked = App.Settings.FillScreen;
        FillCheck.IsEnabled = App.Settings.LockAspect;
        ShotFolderCheck.IsChecked = App.Settings.OpenShotFolder;
        SelectResolutionItem(App.Settings.DesktopSize);
        CloseAskRadio.IsChecked = App.Settings.CloseAction == "ask";
        CloseTrayRadio.IsChecked = App.Settings.CloseAction == "tray";
        CloseExitRadio.IsChecked = App.Settings.CloseAction == "exit";
        ReleaseCheck.IsChecked = App.Settings.ReleaseSurfaceOnTray;
        AlwaysAdminCheck.IsChecked = App.Settings.AlwaysAdmin;
        // 以"系统里真有这个任务"为准：任务被人删了、被组策略清了，这里就不该还显示勾着。
        BackgroundCheck.IsChecked = App.Settings.BackgroundOnLogon && BackgroundLaunch.IsInstalled();
        SessionPasswordBox.Password = App.Settings.SessionPassword;
        SyncSurfaceOptionStates();
        RefreshRuleTargets();

        SettingsPane.Visibility = Visibility.Visible;
        EnvPane.Visibility = Visibility.Collapsed;
        ActionText.Text = "设置：改完点保存生效";
    }

    /// <summary>一键复制：把接入说明塞进剪贴板，按钮上闪一下确认（状态行一直在刷，靠它留不住）。</summary>
    private async void OnCopyPromptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var http = AgentDesk.Core.Contract.HttpEndpointStore.Load();
            System.Windows.Clipboard.SetText(AgentDesk.Core.Contract.PromptText.Build(http));
            ActionText.Text = "提示词已复制"
                              + (http is null ? "（后台服务没跑，只写了命令行和 MCP 两种方式）" : "（含 HTTP 地址和令牌）");
            await FlashCopyAsync(PromptCopyButton, "已复制 ✓");
        }
        catch (Exception ex)
        {
            ActionText.Text = "复制失败：" + ex.Message;
        }
    }

    private async void OnCopyMcpClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var mcp = AgentDesk.Core.Contract.PromptText.McpPath;
            if (!System.IO.File.Exists(mcp))
            {
                ActionText.Text = "没找到 agentdesk-mcp.exe：先构建 AgentDesk.Mcp，或把 MCP 放到控制台同目录";
                return;
            }

            var path = mcp.Replace("\\", "\\\\");
            var json = "{\n  \"mcpServers\": {\n    \"agentdesk\": {\n      \"command\": \"" + path + "\"\n    }\n  }\n}";
            System.Windows.Clipboard.SetText(json);
            ActionText.Text = "MCP 配置已复制：贴进 MCP 客户端的配置文件";
            await FlashCopyAsync(McpCopyButton, "已复制 ✓");
        }
        catch (Exception ex)
        {
            ActionText.Text = "复制失败：" + ex.Message;
        }
    }

    // ── Agent 规则文件：写入 / 一键还原 ─────────────────────────────

    /// <summary>列表里每行的状态文字，写完 / 还原完要回来改它。</summary>
    private readonly Dictionary<string, TextBlock> _ruleStatus = new();

    /// <summary>重建规则文件列表：一行一个文件，带状态和移除按钮。</summary>
    private void RefreshRuleTargets()
    {
        RuleTargetList.Children.Clear();
        _ruleStatus.Clear();

        var targets = App.Settings.RuleTargets;
        RuleEmptyHint.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var path in targets.ToList())
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock
            {
                Text = Path.GetFileName(path),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = path,
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "AdTextPrimary");

            var state = new TextBlock
            {
                Text = File.Exists(path) ? "还没写入" : "文件不见了",
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = path,
            };
            state.SetResourceReference(TextBlock.ForegroundProperty, "AdTextSecondary");

            info.Children.Add(name);
            info.Children.Add(state);
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            var remove = new UiButton
            {
                Content = "移除",
                Padding = new Thickness(10, 2, 10, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            remove.Click += (_, _) =>
            {
                App.Settings.RuleTargets.Remove(path);
                App.Settings.Save();
                RefreshRuleTargets();
                ActionText.Text = "已从列表移除；文件里写进去的内容还在，要撤点「一键还原」";
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            RuleTargetList.Children.Add(row);
            _ruleStatus[path] = state;
        }
    }

    /// <summary>选规则文件。只收本机已有文件，不做自动扫描——各家把规则放哪儿没个准。</summary>
    private void OnRuleAddClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要接入的 agent 规则文件",
            Filter = "规则文件|*.md;*.mdc;*.txt;*.cursorrules;*.instructions|所有文件|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var added = 0;
        foreach (var path in dialog.FileNames)
        {
            if (App.Settings.RuleTargets.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            App.Settings.RuleTargets.Add(path);
            added++;
        }

        App.Settings.Save();
        RefreshRuleTargets();
        ActionText.Text = added > 0
            ? $"已添加 {added} 个文件，点「写入全部」生效"
            : "这些文件已经在列表里了";
    }

    /// <summary>逐个写入。一个文件失败不影响其余文件。</summary>
    private async void OnRuleApplyAllClick(object sender, RoutedEventArgs e)
    {
        var targets = App.Settings.RuleTargets.ToList();
        if (targets.Count == 0)
        {
            ActionText.Text = "先选一个规则文件";
            return;
        }

        var ok = 0;
        var problems = new List<string>();
        foreach (var path in targets)
        {
            var good = RuleWriter.TryApply(path, out var message);
            if (good)
            {
                ok++;
            }
            else
            {
                problems.Add(Path.GetFileName(path) + "：" + message);
            }

            if (_ruleStatus.TryGetValue(path, out var state))
            {
                state.Text = (good ? "已写入 · " : "失败 · ") + message;
            }

            await Task.Yield();
        }

        ActionText.Text = problems.Count == 0
            ? $"写入完成：{ok} 个文件"
            : $"写入 {ok} 个，{problems.Count} 个没成功——" + problems[0];
    }

    /// <summary>一键还原：把每个文件里的受管段落整段删掉，成功的从列表摘掉。</summary>
    private async void OnRuleRevertAllClick(object sender, RoutedEventArgs e)
    {
        var targets = App.Settings.RuleTargets.ToList();
        if (targets.Count == 0)
        {
            ActionText.Text = "列表是空的，没有要还原的文件";
            return;
        }

        var confirmed = await ShowModalAsync("把所有文件里的 AgentDesk 段落撤掉？",
            "只删两端标记之间的那一段，文件里其他内容一个字不动。还原之后列表也会清空。",
            "还原", "取消", SymbolRegular.ArrowUndo24);
        if (!confirmed)
        {
            return;
        }

        var ok = 0;
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstProblem = string.Empty;

        foreach (var path in targets)
        {
            var good = RuleWriter.TryRevert(path, out var message);
            if (good)
            {
                ok++;
            }
            else
            {
                failed.Add(path);
                firstProblem = firstProblem.Length == 0 ? Path.GetFileName(path) + "：" + message : firstProblem;
            }

            if (_ruleStatus.TryGetValue(path, out var state))
            {
                state.Text = (good ? "已还原 · " : "还原失败 · ") + message;
            }

            await Task.Yield();
        }

        // 还原成功的从列表摘掉；失败的留着，好让人知道哪个还得手工收拾。
        App.Settings.RuleTargets.RemoveAll(path => !failed.Contains(path));
        App.Settings.Save();
        RefreshRuleTargets();

        ActionText.Text = failed.Count == 0
            ? $"已还原 {ok} 个文件"
            : $"还原 {ok} 个，{failed.Count} 个没成功——" + firstProblem;
    }

    private static async Task FlashCopyAsync(System.Windows.Controls.ContentControl button, string text)
    {
        var original = button.Content;
        button.Content = text;
        await Task.Delay(1500);
        button.Content = original;
    }

    private void OnThemeRadioChecked(object sender, RoutedEventArgs e)    {        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.Theme = (sender as RadioButton)?.Tag as string ?? "system";
        App.ApplyTheme();
    }

    /// <summary>关窗口时的行为：只在设置抽屉打开时改，关抽屉靠「保存 / 取消」决定留不留。</summary>
    private void OnCloseActionChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.CloseAction = (sender as RadioButton)?.Tag as string ?? "ask";
    }

    private void OnIconCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.ShowIcons = IconCheck.IsChecked == true;

        // 图标都没了，「只显示图标」就是一句空话：跟着关掉并灰掉。
        IconOnlyCheck.IsEnabled = App.Settings.ShowIcons;
        if (!App.Settings.ShowIcons && App.Settings.IconOnly)
        {
            App.Settings.IconOnly = false;
            IconOnlyCheck.IsChecked = false;
        }

        ApplyButtonIcons();
    }

    private void OnIconOnlyChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.IconOnly = IconOnlyCheck.IsChecked == true;

        // 反过来也可以：勾了只显示图标，说明用户要图标，自动把「显示图标」补上。
        if (App.Settings.IconOnly && !App.Settings.ShowIcons)
        {
            App.Settings.ShowIcons = true;
            IconCheck.IsChecked = true;
        }

        ApplyButtonIcons();
    }

    /// <summary>
    /// 自动接管开关：勾上就立刻生效，不用等「保存」——人勾这一下就是想马上试。
    /// 关掉之后钩子还挂着（它只是发通知），只是通知进来时不再发接管。
    /// </summary>
    private void OnAutoTakeoverChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.AutoTakeover = AutoTakeoverCheck.IsChecked == true;
        _autoTakeover = App.Settings.AutoTakeover;
        AutoReleaseBox.IsEnabled = App.Settings.AutoTakeover;
        App.Log($"自动接管 → {(_autoTakeover ? "开" : "关")}");
    }

    private void OnAutoReleaseCommitting(object sender, RoutedEventArgs e) => CommitAutoReleaseSeconds();

    private void OnAutoReleaseKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter)
        {
            return;
        }

        CommitAutoReleaseSeconds();
        e.Handled = true;
    }

    /// <summary>停手几秒交回：只收 5~600 的整数，填坏了就退回上次的值，别让人对着一个空框猜。</summary>
    private void CommitAutoReleaseSeconds()
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        if (!int.TryParse(AutoReleaseBox.Text.Trim(), out var seconds))
        {
            AutoReleaseBox.Text = App.Settings.AutoReleaseSecondsEffective.ToString();
            return;
        }

        var clamped = Math.Clamp(seconds, 5, 600);
        App.Settings.AutoReleaseSeconds = clamped;
        AutoReleaseBox.Text = clamped.ToString();
        if (clamped != seconds)
        {
            ActionText.Text = "自动交回时间按 5~600 秒算";
        }
    }

    /// <summary>「抓一帧」之后要不要跳资源管理器。立刻生效，不用等保存——下一张就按它走。</summary>
    private void OnShotFolderChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.OpenShotFolder = ShotFolderCheck.IsChecked == true;
    }

    private void OnAspectCheckChanged(object sender, RoutedEventArgs e)    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.LockAspect = AspectCheck.IsChecked == true;
        _displayLayoutDirty = true;
        FillCheck.IsEnabled = App.Settings.LockAspect && (App.Settings.AdaptiveScale || FixedDesktopSize is null);
        if (!App.Settings.LockAspect)
        {
            FillCheck.IsChecked = false;
        }

        RelayoutSurface();
    }

    private void OnFillCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.FillScreen = FillCheck.IsChecked == true;
        _displayLayoutDirty = true;
        RelayoutSurface();
    }

    /// <summary>
    /// 省内存：只有「收进托盘 60 秒后释放画面」这样一个开关。
    /// 16 位色深和关远端壁纸都试过——对本地子会话的画面缓冲几乎没影响（实测 ±5 MB、壁纸照画），
    /// 所以没做成开关，别给人一个按了没用的东西。
    /// </summary>
    private void OnAlwaysAdminChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        // 这里只改内存里的开关，建/删任务留给「保存」那一下：
        // 建任务要管理员权限，失败还得能退回去，别在勾选瞬间就把系统改了。
        App.Settings.AlwaysAdmin = AlwaysAdminCheck.IsChecked == true;
    }

    private void OnMemoryOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.ReleaseSurfaceOnTray = ReleaseCheck.IsChecked == true;
    }

    /// <summary>
    /// 登录时自动在后台启动：勾选只改内存里的开关，建/删任务留给「保存」——
    /// 建任务要管理员权限，失败还得能退回去，别在勾选那一下就把系统改了。
    /// </summary>
    private void OnBackgroundCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.BackgroundOnLogon = BackgroundCheck.IsChecked == true;
    }

    private void OnAdaptiveCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.AdaptiveScale = AdaptiveCheck.IsChecked == true;
        _displayModeDirty = true;
        SyncSurfaceOptionStates();
        UpdateSurfaceLayout();
        _ = ApplyDisplayModeAsync();
        ShowResolutionHint();
    }

    private void OnResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        var tag = (ResCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        App.Settings.DesktopSize = tag;
        _displayModeDirty = true;

        SyncSurfaceOptionStates();
        UpdateSurfaceLayout();
        _ = ApplyDisplayModeAsync();
        ShowResolutionHint();
    }

    /// <summary>选固定档位时告诉用户当前实际在跑多大，窗口放不下会等比降级。</summary>
    private void ShowResolutionHint()
    {
        if (App.Settings.AdaptiveScale)
        {
            var (aw, ah) = FixedDesktopSize ?? (1920, 1080);
            ActionText.Text = $"自适应缩放：会话固定 {aw}×{ah}，窗口怎么变都不重设";
            return;
        }

        if (FixedDesktopSize is not (var fw, var fh))
        {
            ActionText.Text = "画面分辨率：跟随窗口";
            return;
        }

        var slot = SlotPixels();
        var scale = Math.Min(1.0, Math.Min((double)slot.W / fw, (double)slot.H / fh));
        ActionText.Text = scale < 0.999
            ? $"窗口放不下 {fw}×{fh}，现在按 {Math.Round(fw * scale)}×{Math.Round(fh * scale)} 跑；拉大窗口会自动补满"
            : $"画面分辨率：{fw}×{fh}";
    }

    private int _displayToken;

    /// <summary>
    /// 切缩放模式 / 换分辨率档位时统一走这里。顺序很关键：
    /// 先在"不缩放"的状态下把会话分辨率定好，等它重排落定，再打开客户端缩放，
    /// 最后逼一次整窗重绘。反过来的话客户端会在旧帧上只补画脏区，画面就定格了。
    /// </summary>
    private async Task ApplyDisplayModeAsync()
    {
        var token = ++_displayToken;
        if (_surface is null || !_surface.IsConnected)
        {
            return;
        }

        _surface.DisableAdaptive();
        ApplyDesktopSize();

        await Task.Delay(360);
        if (token != _displayToken || _surface is null || !_surface.IsConnected)
        {
            return;
        }

        if (App.Settings.AdaptiveScale)
        {
            _surface.EnableAdaptive();
        }

        _surface.ForceRepaint();
        ApplySurfaceClip();
    }

    /// <summary>
    /// 定会话分辨率：选固定档位就用档位尺寸，但窗口放不下时按比例缩到能放得下的最大值
    /// （mstscax 在子会话模式下没法把大画面缩进小控件，会话一旦比控件大就只会露左上角）。
    /// </summary>
    private void ApplyDesktopSize()
    {
        if (_surface is null)
        {
            return;
        }

        // 自适应缩放：会话钉在一个档位（下拉选的，没选就是 1920×1080），
        // 窗口多大都不再改它，画面交给 RDP 客户端缩放。
        if (App.Settings.AdaptiveScale)
        {
            var (aw, ah) = FixedDesktopSize ?? (1920, 1080);
            _surface.ResizeDesktop(aw, ah);
            return;
        }

        var slot = SlotPixels();
        if (FixedDesktopSize is (var fw, var fh))
        {
            var scale = Math.Min(1.0, Math.Min((double)slot.W / fw, (double)slot.H / fh));
            _surface.ResizeDesktop((int)Math.Round(fw * scale), (int)Math.Round(fh * scale));
            return;
        }

        _surface.ResizeDesktop(slot.W, slot.H);
    }

    /// <summary>画面格子当前的像素尺寸（物理像素）。</summary>
    private (int W, int H) SlotPixels()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceSlot);
        return ((int)Math.Round(SurfaceSlot.ActualWidth * dpi.DpiScaleX),
                (int)Math.Round(SurfaceSlot.ActualHeight * dpi.DpiScaleY));
    }

    /// <summary>选了固定分辨率，锁定比例和铺满就没意义了，灰掉避免误会。</summary>
    private void SyncSurfaceOptionStates()
    {
        // 自适应缩放时比例/铺满只影响显示框，永远可用；
        // 1:1 模式下选了固定档位，这两个就没意义了。
        var usable = App.Settings.AdaptiveScale || FixedDesktopSize is null;
        AspectCheck.IsEnabled = usable;
        FillCheck.IsEnabled = usable && App.Settings.LockAspect;
    }

    private void SelectResolutionItem(string tag)
    {
        foreach (var item in ResCombo.Items)
        {
            if (item is ComboBoxItem c && (c.Tag as string) == tag)
            {
                ResCombo.SelectedItem = c;
                return;
            }
        }

        ResCombo.SelectedIndex = 0;
    }

    private async void OnSettingsSave(object sender, RoutedEventArgs e)
    {
        if (!await ApplyAlwaysAdminAsync())
        {
            return;
        }

        // 关掉自启动时先别问，等设置落盘、抽屉收起再问，不然弹窗盖在抽屉上像出错了。
        var askStopBackground = ApplyBackgroundService();

        // 停手秒数可能还没离开输入框（直接点保存），这里再收一次。
        CommitAutoReleaseSeconds();
        _autoTakeover = App.Settings.AutoTakeover;

        // 密码框平时不往外读，只在保存这一刻取一次；变了就顺手喂给当前控件，
        // 下次重连直接生效，不用再关一次程序。
        var password = SessionPasswordBox.Password;
        if (!string.Equals(password, App.Settings.SessionPassword, StringComparison.Ordinal))
        {
            App.Settings.SessionPassword = password;
            if (_surface is not null)
            {
                _surface.Password = password;
            }

            App.Log(string.IsNullOrEmpty(password)
                ? "已清除子会话密码，以后连接会弹凭据框"
                : "已保存子会话密码（DPAPI 加密），下次连接自动登录");
        }

        App.Settings.Save();
        CloseSettings();
        ActionText.Text = "设置已保存";

        if (askStopBackground)
        {
            await AskStopBackgroundAsync();
        }
    }

    /// <summary>
    /// 「登录时自动在后台启动」落地：勾上就建登录任务（要管理员），取消就删掉。
    /// 返回值表示"删完任务后要不要问一句正在跑的这个怎么办"。
    /// </summary>
    private bool ApplyBackgroundService()
    {
        var want = App.Settings.BackgroundOnLogon;
        var installed = BackgroundLaunch.IsInstalled();

        if (want == installed)
        {
            // 界面和系统对齐：任务不在就别让设置里挂着"开"。
            App.Settings.BackgroundOnLogon = installed;
            return false;
        }

        if (want)
        {
            if (!AdminLaunch.IsElevated())
            {
                RevertBackground();
                ShowError("要先有管理员权限", "建登录任务是系统级授权，得用管理员身份才行。"
                    + "先把界面提到管理员（右上角「控制中心 → 退出」后重新以管理员身份打开，或在权限卡上点「立即提权」），再来勾这一项。");
                return false;
            }

            var exe = Environment.ProcessPath;
            try
            {
                BackgroundLaunch.Install(exe!);
                App.Log($"已建后台常驻任务 {BackgroundLaunch.TaskName}（{exe}）");
                ActionText.Text = "后台常驻已开：下次登录起自动待命";

                // 两个登录任务不能并存：一次登录会把两个控制台都拉起来，后起的那个敲一下门，
                // 就把已经在后台的这个叫回前台——界面自己跳出来，后台常驻等于没做成。
                // 后台任务本身已经是最高权限，那个前台任务留着纯属添乱，顺手清掉。
                if (AdminLaunch.IsInstalled())
                {
                    try
                    {
                        AdminLaunch.Uninstall();
                        App.Settings.AlwaysAdmin = false;
                        AlwaysAdminCheck.IsChecked = false;
                        App.Log($"已删掉重复的开机任务 {AdminLaunch.TaskName}（和后台常驻二选一）");
                    }
                    catch (Exception ex)
                    {
                        App.Log("删重复的开机任务失败：" + ex.GetBaseException().Message);
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("建后台常驻任务失败：" + ex);
                RevertBackground();
                ShowError("没建成后台启动任务", "建计划任务失败：" + ex.GetBaseException().Message
                    + "\n\n开关已退回关闭状态，可以稍后再试，或者用「环境自检」看看任务计划程序有没有被组策略挡住。");
                return false;
            }

            return false;
        }

        try
        {
            BackgroundLaunch.Uninstall();
            App.Log($"已删后台常驻任务 {BackgroundLaunch.TaskName}");
            ActionText.Text = "后台常驻已关：下次登录不再自动启动";
        }
        catch (Exception ex)
        {
            App.Log("删后台常驻任务失败：" + ex);
            RevertBackground();
            ShowError("没删掉后台启动任务", "删计划任务失败：" + ex.GetBaseException().Message
                + "\n\n任务还在，下次登录仍会自动启动。可以再点一次保存，或在「任务计划程序」里删掉 "
                + BackgroundLaunch.TaskName + "。");
            return false;
        }

        return true;
    }

    /// <summary>开关退回原状，界面和内存一起回。</summary>
    private void RevertBackground()
    {
        App.Settings.BackgroundOnLogon = BackgroundLaunch.IsInstalled();
        BackgroundCheck.IsChecked = App.Settings.BackgroundOnLogon;
    }

    /// <summary>
    /// 自启动刚关掉：现在这个还在这儿跑着，问一句要不要顺手停掉。
    /// 停下来就等于退出（会话一起注销），所以默认停在「留着继续跑」。
    /// </summary>
    private async Task AskStopBackgroundAsync()
    {
        var choice = await ShowModalChoiceAsync(
            "现在把后台服务关掉吗？",
            "登录自启动已经关了，但这次打开的这个还在这儿跑。现在关掉就等于退出 AgentDesk："
            + "会话注销、agent 停工，以后要再用得双击图标重新打开。",
            SymbolRegular.Warning24,
            ("留着继续跑", "keep", true),
            ("现在就关", "close", false));

        if (choice != "close")
        {
            return;
        }

        IsEnabled = false;
        _timer.Stop();
        App.Exiting = true;
        await ShutdownAgentAsync("正在关闭后台服务…");
        _forceClose = true;
        Close();
    }

    /// <summary>
    /// 「永久管理员权限」落地：勾上就建登录任务（要管理员），取消就删掉。
    /// <para>
    /// 三种以前会"点了没反应"的情况都在这里接住了：
    /// 1. 勾了但当前是普通权限 → 自己弹 UAC 换个管理员身份重开，新进程起来补建任务（不用人去找哪里提权）；
    /// 2. 后台常驻已经管着开机启动 → 明说二选一，让人自己挑，不再把勾悄悄抹掉；
    /// 3. 建/删任务失败 → 开关退回原状，不留在"设置里写着开、系统里没有"的半开状态。
    /// </para>
    /// </summary>
    private async Task<bool> ApplyAlwaysAdminAsync()
    {
        var want = App.Settings.AlwaysAdmin;
        var installed = AdminLaunch.IsInstalled();

        if (want == installed)
        {
            return true;
        }

        if (want)
        {
            // 后台常驻拉起来的本来就是管理员身份，两个登录任务并存还会把界面弹到脸上。
            // 以前这里是静默把勾归零——人只看到"勾了又没了"，所以改成当面问一句。
            if (BackgroundLaunch.IsInstalled())
            {
                var switchOver = await ShowModalAsync(
                    "和后台常驻二选一",
                    "「登录时自动在后台启动」已经管着开机启动了，它拉起来的本来就是管理员身份，"
                    + "再建一个开机任务只会把界面弹到脸上，后台常驻等于白开。\n\n"
                    + "要改成「永久管理员权限」吗？会关掉后台常驻。",
                    "切换过去", "保持后台常驻");

                if (!switchOver)
                {
                    App.Settings.AlwaysAdmin = false;
                    AlwaysAdminCheck.IsChecked = false;
                    ActionText.Text = "保持后台常驻，永久管理员权限没有开";
                    return true;
                }

                try
                {
                    BackgroundLaunch.Uninstall();
                    App.Settings.BackgroundOnLogon = false;
                    BackgroundCheck.IsChecked = false;
                    App.Log($"已删后台常驻任务 {BackgroundLaunch.TaskName}（改用永久管理员权限）");
                }
                catch (Exception ex)
                {
                    App.Log("删后台常驻任务失败：" + ex);
                    RevertAlwaysAdmin();
                    ShowError("没切过去", "要开永久管理员权限，得先把后台常驻关掉，但删它的登录任务失败了："
                        + ex.GetBaseException().Message
                        + "\n\n可以先把「登录时自动在后台启动」关掉并保存，再回来勾这一项。");
                    return false;
                }
            }

            // 建登录任务是系统级授权。没权限时不再让人自己去找提权入口，直接弹 UAC 换身份重开，
            // 勾选状态先落盘，新进程（已经是管理员）起来接着把任务建上。
            if (!AdminLaunch.IsElevated())
            {
                App.Settings.AlwaysAdmin = true;
                App.Settings.Save();
                App.Log("开永久管理员权限需要提权：勾选已落盘，发起 UAC 提权重启");
                if (RunElevated("--apply-always-admin"))
                {
                    return false;   // 当前这个正在退出，后面的事交给新进程
                }

                // UAC 被取消或者没起来：勾选退回去，别留个假的"已开"。
                App.Settings.AlwaysAdmin = false;
                App.Settings.Save();
                RevertAlwaysAdmin();
                ShowError("已取消提权", "建开机任务是系统级授权，得用管理员身份才行。"
                    + "刚才的提权没有完成，所以这一项没有打开。再勾一次保存，会重新弹提权确认。");
                return false;
            }

            var exe = Environment.ProcessPath;
            try
            {
                AdminLaunch.Install(exe!);
                App.Log($"已建开机任务 {AdminLaunch.TaskName}（{exe}）");
                ActionText.Text = "永久管理员权限已开：下次开机起自动以管理员身份启动";
            }
            catch (Exception ex)
            {
                App.Log("建开机任务失败：" + ex);
                RevertAlwaysAdmin();
                ShowError("没建成开机任务", "建计划任务失败：" + ex.GetBaseException().Message
                    + "\n\n开关已退回关闭状态，可以稍后再试，或者用「环境自检」看看任务计划程序有没有被组策略挡住。");
                return false;
            }

            return true;
        }

        try
        {
            AdminLaunch.Uninstall();
            App.Log($"已删开机任务 {AdminLaunch.TaskName}");
            ActionText.Text = "永久管理员权限已关：下次启动照旧按需提权";
        }
        catch (Exception ex)
        {
            App.Log("删开机任务失败：" + ex);
            ShowError("没删掉开机任务", "删计划任务失败：" + ex.GetBaseException().Message
                + "\n\n任务还在，下次开机仍会以管理员启动。可以再点一次保存，或在「任务计划程序」里删掉 "
                + AdminLaunch.TaskName + "。");
            return false;
        }

        return true;
    }

    /// <summary>开关退回原状，界面和内存一起回。</summary>
    private void RevertAlwaysAdmin()
    {
        App.Settings.AlwaysAdmin = AdminLaunch.IsInstalled();
        AlwaysAdminCheck.IsChecked = App.Settings.AlwaysAdmin;
    }

    /// <summary>
    /// 关抽屉。只有真动过画面相关的项才重排 / 重设会话分辨率，
    /// 否则只把被抽屉盖住的那条露出来，画面本身一点不动——以前无条件切一遍缩放，正好白闪两下。
    /// </summary>
    private void CloseSettings()
    {
        SettingsPane.Visibility = Visibility.Collapsed;
        _settingsBackup = null;

        var mode = _displayModeDirty;
        var layout = _displayLayoutDirty;
        _displayModeDirty = false;
        _displayLayoutDirty = false;

        if (mode)
        {
            RelayoutSurfaceDeferred();
            _ = ApplyDisplayModeAsync();
            return;
        }

        if (layout)
        {
            UpdateSurfaceLayout();
        }

        // 抽屉收起后裁剪区要还回去；参数没变时 SetClipRect 自己会跳过，不会连带重绘。
        ApplySurfaceClip();
    }

    private void OnSettingsCancel(object sender, RoutedEventArgs e)
    {
        if (_settingsBackup is not null)
        {
            App.Settings.CopyFrom(_settingsBackup);
            App.ApplyTheme();
            _autoTakeover = App.Settings.AutoTakeover;
            ApplyButtonIcons();
            _badgeOn = App.Settings.BadgeOn;
            BadgeItem.IsChecked = _badgeOn;
            UpdateBadge();
        }

        // 回滚后画面按"改回原样"的标脏情况走：没动过画面项就完全不动，动过才重设。
        CloseSettings();
        ActionText.Text = "设置已取消";
    }

    /// <summary>
    /// 全程序唯一的弹窗入口：和权限层同一套样子（遮罩 + 圆底图标 + 标题 + 正文 + 右对齐按钮）。
    /// 返回 true 表示点了主按钮。调用方必须 await——弹窗是模态的，别让后面的逻辑抢跑。
    /// </summary>
    private async Task<bool> ShowModalAsync(string title, string body, string primaryText,
        string? secondaryText = null, SymbolRegular icon = SymbolRegular.Warning24)
    {
        // 按钮从左到右：次要的靠左，主按钮（蓝色）永远在最右。
        var buttons = secondaryText is null
            ? new[] { (Text: primaryText, Key: "ok", Primary: true) }
            : new[] { (Text: secondaryText, Key: "back", Primary: false), (Text: primaryText, Key: "ok", Primary: true) };

        var choice = await ShowModalChoiceAsync(title, body, icon, buttons);
        return choice == "ok";
    }

    /// <summary>多按钮版：返回被点中按钮的 Key，点右上角 × 或按 Esc 返回 null。</summary>
    private Task<string?> ShowModalChoiceAsync(string title, string body, SymbolRegular icon,
        params (string Text, string Key, bool Primary)[] buttons)
    {
        // 万一同一个动作被点了两次，先让上一个按"取消"收场，别叠罗汉。
        _modalChoiceTcs?.TrySetResult(null);

        var tcs = new TaskCompletionSource<string?>();
        _modalChoiceTcs = tcs;

        ModalIcon.Symbol = icon;
        ModalTitle.Text = title;
        ModalBody.Text = body;
        ModalButtons.Children.Clear();

        // 弹窗里的按钮和主界面共用一套动效（悬停放大变蓝、按下回缩）
        var plainStyle = TryFindResource("AdAnimButton") as Style;
        var accentStyle = TryFindResource("AdAnimButtonAccent") as Style ?? plainStyle;

        for (var i = 0; i < buttons.Length; i++)
        {
            var (text, key, primary) = buttons[i];
            var button = new UiButton
            {
                Style = primary ? plainStyle : accentStyle,
                Content = text,
                Appearance = primary
                    ? Wpf.Ui.Controls.ControlAppearance.Primary
                    : Wpf.Ui.Controls.ControlAppearance.Secondary,
                MinWidth = 104,
                Margin = new Thickness(i == 0 ? 0 : 10, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            button.Click += (_, _) => CloseModalChoice(key);
            ModalButtons.Children.Add(button);
        }

        // RDP 是真正的 HWND，WPF 的遮罩盖不住它，只能先藏起来。
        SetSurfaceHostVisible(false);
        OverlayMask.Visibility = Visibility.Collapsed;
        ModalSheet.Visibility = Visibility.Visible;
        return tcs.Task;
    }

    private void CloseModalChoice(string? result)
    {
        ModalSheet.Visibility = Visibility.Collapsed;
        var tcs = _modalChoiceTcs;
        _modalChoiceTcs = null;

        // 画面还连着就把 RDP 控件放回来，不然关个弹窗画面就没了。
        if (_surface?.IsConnected == true && !_paused && OverlayMask.Visibility != Visibility.Visible)
        {
            SetSurfaceHostVisible(true);
        }

        tcs?.TrySetResult(result);
    }

    /// <summary>给异常兜底用：主窗口在就弹同一套样子，不在才退回系统消息框。</summary>
    public void ShowError(string title, string body)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await ShowModalAsync(title, body, "知道了", null, SymbolRegular.ErrorCircle24);
        });
    }

    private void OnTopmostClick(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostItem.IsChecked;
        TopmostItem.IsChecked = Topmost;
    }

    private void OnBadgeClick(object sender, RoutedEventArgs e)
    {
        _badgeOn = BadgeItem.IsChecked;
        App.Settings.BadgeOn = _badgeOn;
        App.Settings.Save();
        UpdateBadge();
    }

    private void OnOpenShotsClick(object sender, RoutedEventArgs e)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
    }

    private void OnStartHostClick(object sender, RoutedEventArgs e) => _ = StartHostAsync();

    /// <summary>
    /// 拉起后台服务。
    /// <para>
    /// 里面三件事全是"可能慢"的 IO：探端点、翻目录找 exe、Shell 激活进程。
    /// 全部丢到线程池跑——以前同步在 UI 线程上做，点「启动并连接」后转圈会冻三四秒，
    /// 看着就像程序卡死了。
    /// </para>
    /// </summary>
    private async Task StartHostAsync()
    {
        var clock = Stopwatch.StartNew();

        // 已经在跑就别再拉一个：两个 Host 会抢同一组端点，还会重复建会话。
        if (await Task.Run(IpcClient.IsHostRunning))
        {
            ActionText.Text = "后台服务已在运行，直接连画面…";
            App.Log($"后台服务已在运行，不重复启动（探测 {clock.ElapsedMilliseconds} ms）");
            return;
        }

        var probeMs = clock.ElapsedMilliseconds;
        var path = await Task.Run(FindHostExe);
        if (path is null)
        {
            ActionText.Text = "没找到 AgentDesk.Host.exe";
            App.Log("找不到 Host 可执行文件");
            return;
        }

        var findMs = clock.ElapsedMilliseconds - probeMs;
        try
        {
            // 控制台自己已经是管理员，直接起就行，不会再弹一次 UAC。
            // --background：后台服务起来后先不建会话，等 agent 的命令再建（见 IpcServer.EnsureSessionFor）。
            await Task.Run(() => Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized,
                Arguments = _backgroundMode ? "--background" : string.Empty,
            }));

            ActionText.Text = "已拉起后台服务，等它就绪…";
            App.Log($"已启动 Host：{path}（探测 {probeMs} ms / 找文件 {findMs} ms / 拉起 {clock.ElapsedMilliseconds - probeMs - findMs} ms）");
        }
        catch (Exception ex)
        {
            ActionText.Text = "启动后台服务失败：" + ex.Message;
            App.Log("启动 Host 失败：" + ex.Message);
        }
    }

    private static string? FindHostExe()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && directory is not null; depth++, directory = directory.Parent)
        {
            var beside = Path.Combine(directory.FullName, "AgentDesk.Host.exe");
            if (File.Exists(beside))
            {
                return beside;
            }

            var inTree = Path.Combine(directory.FullName, "src", "AgentDesk.Host", "bin", "Release",
                "net8.0-windows", "AgentDesk.Host.exe");
            if (File.Exists(inTree))
            {
                return inTree;
            }
        }

        return null;
    }

    private async void OnLogoffClick(object sender, RoutedEventArgs e)
    {
        var confirmed = await ShowModalAsync("注销这个分身？",
            "子会话里的程序会被一起关掉，之后要重新建一个会话（约 15 秒）。",
            "注销", "取消", SymbolRegular.SignOut24);
        if (!confirmed)
        {
            return;
        }

        try
        {
            _connectRequested = false;
            _surface?.Disconnect();

            // 从现在起界面按"正在注销"走：不再自动连画面，也不再被旧状态带回"正在连接"。
            _logoffAskedAt = DateTime.UtcNow;
            ShowOverlay("正在注销分身…", "子会话里的程序正在退出，收干净之后这张卡片会变成「已注销」。",
                null, dot: AmberDot, busy: true);
            ActionText.Text = "正在注销分身…";

            // 用户已经在确认框里点了「注销」：这就是显式同意，别再让危险动作准入拦一遍，
            // 否则 Host 直接拒绝、界面只会按「注销失败」收场（顶栏还会一直显示「正在注销会话」）。
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(
                Commands.Logoff, new { allowDangerous = true }));
            if (response?.Ok == true)
            {
                _logoffAskedAt = default;

                // 旧控件别再留着：它带着这一轮的 zoom / 分辨率和尺寸，下次连上来会画歪。
                RebuildSurface();
                ActionText.Text = "会话已注销，画面已断开";
                StatusText.Text = "后台服务在线 · 无子会话 · 已注销";
                SetDot(AmberDot);

                // 当场把画中画入口关掉，不等下一轮轮询：这段时间点它会把新会话建出来。
                _tray?.SetPipEnabled(false);
                PipButton.IsEnabled = false;

                // 不等下一次轮询：注销是用户亲手点的，卡片必须当场换掉。
                ShowOverlay("桌面分身已注销",
                    "点击「重新开一个分身」开始新会话。",
                    "重新开一个分身", restartHost: true, dot: RedDot);
                ApplyLoggedOffDetail();
            }
            else
            {
                // 没注销掉就别把界面卡在"正在注销"：下一轮轮询照常接管画面。
                _logoffAskedAt = default;
                ActionText.Text = "注销失败：" + (response?.Message ?? "后台服务无响应");
                ShowOverlay("注销没成功", "分身还在。再点一次「注销会话」，或者用「退出」整个收掉。", null, dot: AmberDot);
            }
        }
        catch (Exception ex)
        {
            _logoffAskedAt = default;
            ActionText.Text = "注销失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 注销分身：Host 收到 shutdown 会先注销子会话再退出；不听话就强收。
    /// 关窗、重启后台服务都走这里，保证不会留下会话和 Agent 的孤儿进程。
    /// </summary>
    private async Task ShutdownAgentAsync(string note)
    {
        if (!IpcClient.IsHostRunning())
        {
            return;
        }

        ActionText.Text = note;
        try
        {
            // Host 把 shutdown 归在"危险动作"里，要显式确认才执行。
            await Task.Run(() => new IpcClient().Send<ResponseDto>(
                Commands.Shutdown, new { allowDangerous = true }));
        }
        catch (Exception ex)
        {
            App.Log("注销分身失败：" + ex.Message);
        }

        for (var i = 0; i < 80 && IpcClient.IsHostRunning(); i++)
        {
            await Task.Delay(100);
        }

        // 还不走就强收：这一步的结果是用户明确要的。
        if (IpcClient.IsHostRunning())
        {
            try
            {
                foreach (var host in Process.GetProcessesByName("AgentDesk.Host"))
                {
                    host.Kill(true);
                }
            }
            catch (Exception ex)
            {
                App.Log("强制结束 Host 失败：" + ex.Message);
            }

            for (var i = 0; i < 30 && IpcClient.IsHostRunning(); i++)
            {
                await Task.Delay(100);
            }
        }
    }

    private async void OnOverlayActionClick(object sender, RoutedEventArgs e)
    {
        if (_paused)
        {
            OnPauseClick(sender, e);
            return;
        }

        // 卡片上的按钮在没权限时就是"去提权"，不是"启动分身"。
        // 先摆权限说明层（说清为什么、给两个按钮），别一按就直接弹 UAC——
        // 刚打开程序还没想好要不要用的人，被系统弹窗拦一下很烦。
        if (!_elevated)
        {
            ShowElevationDialog();
            return;
        }

        // 用户自己动手了：解除「提权重启后先别动」的门。
        _userStarted = true;
        await StartSessionAsync();
    }

    /// <summary>
    /// 建会话那条路：给个动静 → 建 RDP 控件 → （注销过的先把 Host 重启）→ 拉起 Host → 开始轮询。
    /// 用户点「启动并连接」和 agent 发 <c>start</c>（Host 挂出请求、控制台接单）都走这里。
    /// </summary>
    private async Task StartSessionAsync(bool? restartHost = null)
    {
        // 先把"要不要重启 Host"记在手上：下面那句 ShowOverlay 会把 _overlayRestartHost 改成 false
        // （卡片上此刻的按钮不是「重新开一个分身」），照旧去读字段就会漏掉重启这一步，
        // 结果点了没反应、agent 发 start 也建不出会话。
        var restart = restartHost ?? _overlayRestartHost;

        // 点下去先给动静：卡片转圈、按钮变「正在启动…」并锁住，
        // 不然 Host 起来要两三秒、建会话要十来秒，这段时间界面一点反应没有，看着就是卡死。
        _startingUp = true;
        _startedAt = DateTime.UtcNow;
        ActionText.Text = "正在启动桌面分身…";
        ShowOverlay("正在启动桌面分身…",
            "后台服务正在起来、接着建会话，建好会自动连上画面，这里会自己往下走。",
            "正在启动…", dot: AmberDot, busy: true);

        // 后台 Host 已经在线时，手动启动和 AI 走同一条按需启动路径。
        if (_hostOnline && _lastStatus is { BackgroundHost: true, State: "Idle" or "LoggedOff" or "Failed" })
        {
            try
            {
                var reply = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Start));
                if (reply.Ok)
                {
                    _ = PollAsync();
                    return;
                }

                ShowOverlay("分身启动失败", reply.Message ?? "请检查后台服务。", "再试一次", dot: RedDot);
            }
            catch (Exception ex)
            {
                ShowOverlay("分身启动失败", ex.Message, "再试一次", dot: RedDot);
            }
            finally
            {
                _startingUp = false;
            }

            return;
        }

        // 改属性不等于画出来：这一帧还在渲染队列里，紧接着同步建 RDP 控件会把 UI 线程占满，
        // 人看到的就是"点了没反应、转圈一秒多才动"。先强制布局 + 让出一帧，
        // 再等 140ms 让转圈真转起来，之后才去做建控件那种阻塞活。
        var kickoff = Stopwatch.StartNew();
        UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.Render);
        await Task.Delay(140);
        App.Log($"已进入启动态并画出首帧，用时 {kickoff.ElapsedMilliseconds} ms");

        // 趁启动 Host 的那几秒把 RDP 控件先建出来（mstscax 首次加载要几百毫秒），
        // 等真要连画面的时候就不用再等这一下。
        // 创建 ActiveX 必须在 STA UI 线程，几百毫秒的阻塞躲不掉，只能挑个观感好的位置。
        var buildSurface = Stopwatch.StartNew();
        EnsureSurface();
        App.Log($"创建 RDP 控件耗时 {buildSurface.ElapsedMilliseconds} ms");

        // 会话已经注销、但 Host 还活着：Host 的 start 只挂号不重建，
        // 所以这里把它关掉再拉起来——对外表现就是"重新开一个分身"。
        if (restart && await Task.Run(IpcClient.IsHostRunning))
        {
            _overlayRestartHost = false;
            await ShutdownAgentAsync("正在重启后台服务…");
        }

        _overlayRestartHost = false;

        // 不能在这里同步探端点：连不上时 TCP/文件探测都在 UI 线程上等，
        // 转圈就停在那儿了。StartHostAsync 内部已经是全异步的。
        if (!await Task.Run(IpcClient.IsHostRunning))
        {
            await StartHostAsync();
            return;
        }

        _connectRequested = false;
        _lastConnectAttempt = DateTime.MinValue;
        _ = PollAsync();
    }

    /// <summary>当前卡片上的按钮是不是「重新开一个分身」。</summary>
    private bool _overlayRestartHost;

    /// <summary>刚点过「启动并连接」，还在等 Host 起来。</summary>
    private bool _startingUp;

    /// <summary>已经替 agent 接过哪一条 start 请求（按 Host 给的时间戳去重，避免每秒重开一次）。</summary>
    private long _autoStartStamp;
    private DateTime _lastAutoStartAt;

    private DateTime _startedAt = DateTime.MinValue;

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- 杂项

    private bool _busyWithClick;

    /// <summary>当前在等的那个模态弹窗（同一时间只允许一个）。</summary>
    private TaskCompletionSource<string?>? _modalChoiceTcs;

    /// <summary>用户已经确认过要关，下一轮 Closing 直接放行。</summary>
    private bool _forceClose;

    /// <summary>关闭确认框正开着，避免连点叠窗。</summary>
    private bool _askingClose;

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose)
        {
            _timer.Stop();
            return;
        }

        // 正在问的时候又点了一次 ×：别再叠一个弹窗。
        if (_askingClose)
        {
            e.Cancel = true;
            return;
        }

        // 后台常驻：关窗口还是走原来那个询问（取消 / 注销并关闭 / 只关闭界面）。
        // 唯一区别是没有会话的时候也要问一句——这时候关掉进程，后台服务就没了。
        var warn = ShouldWarnOnClose();

        // 设置里定了固定行为就照办，不再问。
        switch (App.Settings.CloseAction)
        {
            case "tray":
                e.Cancel = true;
                HideToTray("已收进托盘，agent 继续跑");
                return;
            case "exit":
                // 没有分身就直接关；有分身先注销，别把会话和 Agent 留成孤儿。
                if (!warn)
                {
                    _timer.Stop();
                    return;
                }

                e.Cancel = true;
                _askingClose = true;
                Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await ShutdownAgentAsync("正在注销分身…");
                    }
                    finally
                    {
                        _askingClose = false;
                        _timer.Stop();
                        _forceClose = true;
                        Close();
                    }
                });
                return;
        }

        // 没有分身、也没有正在跑的活：直接关，不为一句废话让人多点两下。
        // 后台常驻例外：这时候关掉进程等于把服务停了，照旧问一句。
        if (!warn && !_backgroundMode)
        {
            _timer.Stop();
            return;
        }

        e.Cancel = true;
        _askingClose = true;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // 后台常驻时窗口可能在屏幕外：问之前先挪回来，不然弹窗弹在看不见的地方。
        RestoreFromBackground();

        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var choice = await ShowModalChoiceAsync(
                    "关闭 AgentDesk？",
                    "「注销并关闭」会先收掉分身再关窗口：子会话注销、agent 停工。想让它接着干活就选「保留」——"
                    + "窗口收进右下角托盘，agent 正在做的操作一步都不会被打断。",
                    SymbolRegular.Warning24,
                    ("取消", "cancel", false),
                    ("注销并关闭", "close", false),
                    ("保留，继续跑", "keep", true));

                switch (choice)
                {
                    case "keep":
                        HideToTray("已收进托盘，agent 继续跑");
                        break;
                    case "close":
                        // 先把窗口锁住给个动静，注销通常一秒内完事，然后自己关掉。
                        IsEnabled = false;
                        // 心跳停在前：注销要等一两秒，这期间界面已经开始拆了，
                        // 再让定时器跑会撞上已断开的可视元素。
                        _timer.Stop();
                        App.Exiting = true;
                        await ShutdownAgentAsync("正在注销分身…");
                        _forceClose = true;
                        Close();
                        break;
                }
            }
            finally
            {
                _askingClose = false;
            }
        });
    }

    /// <summary>关掉会不会打断正在干的活：还在建会话、或者会话已经在跑。</summary>
    private bool ShouldWarnOnClose()
    {
        var status = _lastStatus;
        if (status is null || status.ChildSessionId <= 0)
        {
            return false;
        }

        return status.State is "Running" or "Launching" or "Preparing" or "Connecting"
            or "Ready" or "WaitingForSession";
    }

    private void SetDot(Brush brush)
    {
        if (!ReferenceEquals(StatusDot.Fill, brush))
        {
            StatusDot.Fill = brush;
        }
    }
}










