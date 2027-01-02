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

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1200) };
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

    // 切换会话、收起或重建控件后，之前等待让出画面的操作不能再发起连接。
    private int _surfaceGeneration;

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

    /// <summary>
    /// 专注模式（只留画中画小窗）时主窗口被挪到屏幕外，而不是 Hide()。
    /// <para>
    /// Hide() 会把 WindowsFormsHost 的宿主窗口一起藏掉，RDP ActiveX 在宿主不可见时会把连接丢掉：
    /// 等点「恢复」把主窗口 Show 回来，又要重新 ConnectToChildSession——RDP 建连 + 等首帧
    /// 实测 3~7 秒，昨天那次还叠了失败重试，卡到几十秒。挪到屏幕外时窗口始终是 WS_VISIBLE，
    /// 连接一秒都不断，恢复就是把坐标挪回来，画面上是现成的。
    /// </para>
    /// </summary>
    private bool _pipOffscreen;
    private double _pipSavedLeft = double.NaN;
    private double _pipSavedTop = double.NaN;
    private bool _pipSavedShowInTaskbar = true;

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
                    if (HostWake.Requested) return;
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
        var created = _surface;
        _surface.ConnectFailed += reason => OnSurfaceConnectFailed(created, reason);
        SurfaceSlot.Children.Add(_surface.Host);
        _surface.Host.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 扔掉当前的 RDP 控件（不碰会话本身）。重连前必须走这条路：
    /// 控件实例经历过一次 258 之后就再也连不上了，只有换一个新实例才行。
    /// </summary>
    private void InvalidateBackgroundSurface()
    {
        _surfaceGeneration++;
        _connectRequested = false;
        _connectFailures = 0;
        _lastConnectAttempt = DateTime.MinValue;
        _deskApplied = false;
        DropSurface();
    }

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
    private void OnSurfaceConnectFailed(RdpSurface source, string reason)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!ReferenceEquals(_surface, source)) return;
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
    private bool _takeoverPending;

    private async void OnTakeoverClick(object sender, RoutedEventArgs e)
    {
        if (_takeoverPending) return;
        _takeoverPending = true;
        SetTakeoverLabel(_takeoverLabelPaused ?? false);
        HoldSubtitle(_takeoverLabelPaused == true ? "正在交还，整理操作摘要…" : "正在接管，记录当前画面…", null, 5);
        try
        {
            var paused = _takeoverLabelPaused ?? (_lastStatus?.Paused == true);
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
        finally
        {
            _takeoverPending = false;
            SetTakeoverLabel(_takeoverLabelPaused ?? false);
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

        if (App.PendingApplyLaunch)
        {
            App.PendingApplyLaunch = false;
            Dispatcher.InvokeAsync(() =>
            {
                if (ApplyLaunchTasks(App.Settings))
                    ActionText.Text = "已应用登录启动设置";
                else
                    App.Settings.Save(); // 失败时按任务计划程序的实际状态回写。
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
        // 专注模式整块窗口都在屏幕外：这时候按屏幕外坐标算裁剪只会把画面裁成一条缝，
        // 反正人看不见，直接跳过；回来时 ExitFocusMode 会重算一次。
        if (_pipOffscreen || !IsVisible || WindowState == WindowState.Minimized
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

        // 专注模式：整块窗口在屏幕外，没必要为看不见的布局反复 UpdateLayout、
        // 也别拿屏幕外坐标去裁画面或拉会话分辨率。回来时 ExitFocusMode 会再排一次。
        if (_pipOffscreen)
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
        if (_surfaceReleased || _pipOffscreen || (status.BackgroundHost && (!IsVisible || !ShowInTaskbar)))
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

        // 在首次 await 之前占住连接位置。不要让下一次状态轮询启动并行的让出请求。
        _connecting = true;
        _lastConnectAttempt = DateTime.Now;
        var surface = _surface;
        var generation = _surfaceGeneration;
        bool Current() => generation == _surfaceGeneration && ReferenceEquals(surface, _surface)
            && !_surfaceReleased && !_paused && !_forceClose && _logoffAskedAt == default
            && IsVisible && ShowInTaskbar && _hostOnline && _lastStatus is { State: "Running" }
            && _lastStatus.ChildSessionId == status.ChildSessionId;

        try
        {
            if (status.BackgroundHost)
            {
                if (!Current()) return;
                var client = new IpcClient { TimeoutMs = 4000 };
                var reply = await Task.Run(() => client.Send<ResponseDto>(
                    Commands.YieldSurface, new { sessionId = status.ChildSessionId }));
                if (!Current()) return;
                if (!reply.Ok) throw new InvalidOperationException(reply.Message);
                var deadline = Environment.TickCount64 + 12000;
                while (Current())
                {
                    var probe = await Task.Run(() => client.Send<ResponseDto>(Commands.SessionState));
                    if (!Current()) return;
                    if (probe.Ok && probe.Message == "Disconnected") break;
                    if (probe.Message == "None" || Environment.TickCount64 >= deadline)
                        throw new TimeoutException("Host 尚未让出当前分身画面，稍后重试。");
                    await Task.Delay(300);
                }
                if (!Current()) return;
                App.Log($"会话 {status.ChildSessionId} 已转 Disconnected，开始连画面");
            }

            // 自适应缩放时会话一开始就按目标档位建，之后窗口再变也不重设。
            var (connectW, connectH) = App.Settings.AdaptiveScale
                ? FixedDesktopSize ?? (1920, 1080)
                : (1920, 1080);

            // 存过子会话密码就自动登录，不用每次在画面上手输。
            surface.Password = App.Settings.SessionPassword;

            // RDP 连不到旧会话时会自行新建。控件初始化期间也可能发生注销，
            // 所以接已有画面前，再核对该会话里的 Agent 进程。
            if (status.State == "Running" && !SessionGuard.CollectAgentSessions().Contains(status.ChildSessionId))
            {
                App.Log($"会话 {status.ChildSessionId} 的 Agent 已不在，跳过画面连接");
                return;
            }

            var ok = surface.Connect(connectW, connectH, out var error);
            _connectRequested = ok;
            _connectFailures = ok ? 0 : _connectFailures + 1;

            // 连接会把客户端的输入开关冲回默认（开）。上次退出前是观看模式的话，
            // 这里必须再压一次，不然界面写着"只读"、人却能在画面里点。
            if (ok)
            {
                surface.SetInputEnabled(!_watchMode);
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
        catch (Exception ex)
        {
            if (ReferenceEquals(surface, _surface))
            {
                _connectRequested = false;
                _connectFailures++;
                App.Log("画面交接失败：" + ex.GetBaseException().Message);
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
        var enabled = _agentAttached && !_takeoverPending;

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

    private void SaveRuleTargets()
    {
        // 规则文件修改立即生效，但不能把尚未确认的设置一起写入磁盘。
        var saved = _settingsBackup ?? App.Settings;
        saved.RuleTargets = new List<string>(App.Settings.RuleTargets);
        saved.Save();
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
        if (_settingsBackup != null) _settingsBackup.BadgeOn = _badgeOn;
        (_settingsBackup ?? App.Settings).Save();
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
    private Task? _hostStartup;

    private Task StartHostAsync(bool standby = false)
    {
        if (_hostStartup is { IsCompleted: false }) return _hostStartup;
        return _hostStartup = LaunchHostAsync(standby);
    }

    private async Task LaunchHostAsync(bool standby)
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
            // 另一个控制台可能刚刚发出 shutdown，端点消失并不代表进程已经退出。
            await HostLifetime.WaitForExitAsync(HostLifetime.MutexName, 25000);
            if (_stoppingHost || App.Exiting) return;
            // 控制台自己已经是管理员，直接起就行，不会再弹一次 UAC。
            // --background：后台服务起来后先不建会话，等 agent 的命令再建（见 IpcServer.EnsureSessionFor）。
            using var launchedHost = await Task.Run(() => Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized,
                Arguments = standby || _backgroundMode ? "--background" : string.Empty,
            }));

            ActionText.Text = "已拉起后台服务，等它就绪…";
            for (var attempt = 0; attempt < 30; attempt++)
            {
                if (await Task.Run(IpcClient.IsHostRunning)) break;
                await Task.Delay(100);
            }
            App.Log($"已启动 Host：{path}（探测 {probeMs} ms / 找文件 {findMs} ms / 拉起 {clock.ElapsedMilliseconds - probeMs - findMs} ms）");
        }
        catch (Exception ex)
        {
            ActionText.Text = "启动后台服务失败：" + ex.Message;
            App.Log("启动 Host 失败：" + ex.Message);
        }
    }

    internal static string? FindHostExe()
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

    // IPC 关闭后仍需等待 Host 完成注销。
    private bool _stoppingHost;

    private async Task<bool> ShutdownAgentAsync(string note)
    {
        if (_stoppingHost) return false;
        _stoppingHost = true;
        ActionText.Text = note;
        try
        {
            await Task.Run(async () =>
            {
                // IPC 在注销之前关闭，单实例互斥体则一直保留到 Host 退出。
                var wasRunning = IpcClient.IsHostRunning();
                if (wasRunning)
                {
                    var response = new IpcClient { TimeoutMs = 8000 }.Send<ResponseDto>(
                        Commands.Shutdown, new { allowDangerous = true });
                    if (!response.Ok) throw new InvalidOperationException(response.Message);
                }

                await HostLifetime.WaitForExitAsync(HostLifetime.MutexName, 25000);
                if (wasRunning && AgentDesk.Core.ChildSessionMarker.Read() != 0)
                    throw new InvalidOperationException("分身注销尚未确认，请先检查会话状态。");
            });
            return true;
        }
        catch (Exception ex)
        {
            App.Exiting = false;
            IsEnabled = true;
            _askingClose = false;
            _timer.Start();
            var warning = "未确认后台退出，已停止本次操作。" + ex.Message;
            App.Log(warning);
            HoldSubtitle(warning, warning, 10);
            ActionText.Text = warning;
            return false;
        }
        finally
        {
            _stoppingHost = false;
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
        if (restart)
        {
            _overlayRestartHost = false;
            if (!await ShutdownAgentAsync("正在重启后台服务…"))
            {
                _startingUp = false;
                _overlayRestartHost = true;
                return;
            }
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
                if (!warn && !_hostOnline)
                {
                    _timer.Stop();
                    return;
                }

                e.Cancel = true;
                _askingClose = true;
                Dispatcher.InvokeAsync(async () =>
                {
                    if (await ShutdownAgentAsync("正在注销分身…"))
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
                        if (!await ShutdownAgentAsync("正在注销分身…")) return;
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

        return status.State != "LoggedOff";
    }

    private void SetDot(Brush brush)
    {
        if (!ReferenceEquals(StatusDot.Fill, brush))
        {
            StatusDot.Fill = brush;
        }
    }
}

