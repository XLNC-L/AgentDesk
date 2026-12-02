using System.Diagnostics;
using System.IO;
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
    private RdpSurface? _surface;
    private bool _polling;
    private bool _connectRequested;
    private bool _connecting;
    private bool _watchMode;
    private bool _paused;
    private bool _badgeOn = true;
    private string _lastState = "";
    private int _lastSessionId;
    private StatusDto? _lastStatus;
    private PipWindow? _pip;
    private TrayIcon? _tray;
    private bool _trayBalloonShown;
    private DateTime _lastConnectAttempt = DateTime.MinValue;
    private int _settleToken;
    private int _deskToken;
    private bool _deskApplied;
    /// <summary>
    /// 当前进程有没有管理员令牌。没有的话子会话建不出来、画面也接不进来，
    /// 所以这种情况整个界面只留一张"去提权"的卡，别的都别让人误以为能用。
    /// </summary>
    private readonly bool _elevated = IsElevatedProcess();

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

        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _timer.Stop();
            // 画中画不设 Owner（设了主窗口最小化会跟着最小化），所以关主窗口时得手动收掉，
            // 否则它会留在屏幕上一个孤儿窗，进程也退不干净。
            if (_pip is not null)
            {
                _pip.Close();
                _pip = null;
            }

            _tray?.Dispose();
            _tray = null;

            _surface?.Dispose();
            _surface = null;
        };
    }

    /// <summary>新建一个干净的 RDP 控件塞进画面格子。还没连上之前藏起来，免得露出 ActiveX 白底。</summary>
    private void CreateSurface()
    {
        _surface = new RdpSurface();
        SurfaceSlot.Children.Add(_surface.Host);
        _surface.Host.Visibility = Visibility.Collapsed;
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

        CreateSurface();
        _connectRequested = false;
        _deskApplied = false;
        _lastConnectAttempt = DateTime.MinValue;
        _displayModeDirty = true;
        _displayLayoutDirty = true;
        App.Log("已重建 RDP 控件");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CreateSurface();
        // 拖边框时别每帧都去重排 HWND：那会把 Refresh / RedrawWindow / 改 WinForms 尺寸
        // 这些重活全跑一遍，肉眼就是一顿一顿的。先让 WPF 自己把框缩好（纯几何、很轻），
        // 停手 240ms 之后再一次性把窗口和会话分辨率对齐。
        SurfaceArea.SizeChanged += (_, _) => { UpdateSurfaceLayout(); QueueSettle(); };
        SurfaceFrame.SizeChanged += (_, _) => { UpdateSurfaceLayout(); QueueSettle(); };
        SurfaceSlot.SizeChanged += (_, _) => QueueSettle();
        // 抽屉是浮层，开关它不改画面尺寸，但 RDP 窗口得重新裁一刀，不然会盖到面板上。
        SettingsPane.IsVisibleChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ApplySurfaceClip), DispatcherPriority.Loaded);
        EnvPane.IsVisibleChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ApplySurfaceClip), DispatcherPriority.Loaded);
        UpdateSurfaceLayout();

        ApplyButtonIcons();
        ApplyWatchUi();

        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        _ = PollAsync();
        App.Log("主窗口已打开，开始轮询后台服务");

        if (!_elevated)
        {
            App.Log("未提权：主窗口内提示需要管理员权限");
            Dispatcher.BeginInvoke(new Action(ShowElevationDialog), DispatcherPriority.ApplicationIdle);
        }
    }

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
        if (_polling)
        {
            return;
        }

        _polling = true;
        try
        {
            // 没有管理员令牌时什么都干不了：先别去碰 Host，直接把权限这张卡摆好。
            if (!_elevated)
            {
                ShowElevationOverlay();
                return;
            }

            var running = await Task.Run(IpcClient.IsHostRunning);
            if (!running)
            {
                SetDot(GrayDot);
                SubtitleText.Text = "没有 Agent 在操作";
                StatusText.Text = "后台服务未运行";
                _tray?.SetStatus("空闲", "后台服务未运行");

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

    private void ApplyStatus(StatusDto status)
    {
        _lastState = status.State;
        _lastSessionId = status.ChildSessionId;
        _lastStatus = status;
        _startingUp = false;
        _pip?.UpdateStatus(status);
        var connectedSession = status.ChildSessionId > 0 ? $"会话 {status.ChildSessionId}" : "无子会话";

        // 顶部讲"谁在操作、在干什么"，底部讲连接本身——原来两行都在说"Agent 运行中"，纯重复。
        SubtitleText.Text = DescribeAgentActivity(status);
        StatusText.Text = $"后台服务在线 · {connectedSession} · {StateText(status.State)}";
        _tray?.SetStatus(SubtitleText.Text, $"{connectedSession} · {StateText(status.State)}");

        if (_watchMode != status.WatchMode && !_busyWithClick)
        {
            _watchMode = status.WatchMode;
            ApplyWatchUi();
        }

        // Connecting 也要算"该我去连"：Host 在这个状态就是在等控制台的
        // ConnectToChildSession 把子会话真建出来，等是等不来的。
        var live = status.State is "Running" or "Launching" or "Ready" or "WaitingForSession" or "Connecting";

        if (status.State == "Failed")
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

        // 用户自己点了注销：这不是"正在准备"，别再摆那句让人干等的文案。
        if (status.State == "LoggedOff")
        {
            SetDot(AmberDot);
            _connectRequested = false;
            _deskApplied = false;
            if (!_paused)
            {
                ActionText.Text = "会话已注销，画面已断开";
                ShowOverlay("桌面分身已注销",
                    "点击「重新开一个分身」，AgentDesk 会重启后台服务并重新建立会话（约 15 秒）。",
                    "重新开一个分身", restartHost: true, dot: RedDot);
                ApplyLoggedOffDetail();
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

        if (_paused)
        {
            return;
        }

        EnsureSurfaceConnected();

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
            ActionText.Text = _watchMode ? "观看模式：画面只读，键鼠进不去子会话" : "画面已连通，可以直接在画面里操作";
        }
        else
        {
            _deskApplied = false;
            ShowOverlay("正在连接画面…", "会话已经起来了，RDP 正在把画面接进窗口。", null, dot: AmberDot, busy: true);
            ActionText.Text = "正在连接画面…";
        }

        UpdateBadge();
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
        return $"{who} · {DescribeCommand(command)}（{ago}）";
    }

    // ---------------------------------------------------------------- 画面

    private void EnsureSurfaceConnected()
    {
        if (_surface is null || _connectRequested || _connecting)
        {
            return;
        }

        // 布局还没铺开就连接的话，RDP 控件会先按一个很小的尺寸画，等下次布局才补齐。
        if (!IsLoaded || SurfaceSlot.ActualWidth < 240 || SurfaceSlot.ActualHeight < 160)
        {
            return;
        }

        // 断开状态隔几秒才重试一次，避免抖动式重连。
        if (_lastConnectAttempt != DateTime.MinValue && (DateTime.Now - _lastConnectAttempt).TotalSeconds < 6)
        {
            return;
        }

        _connecting = true;
        _lastConnectAttempt = DateTime.Now;
        try
        {
            // 自适应缩放时会话一开始就按目标档位建，之后窗口再变也不重设。
            var (connectW, connectH) = App.Settings.AdaptiveScale
                ? FixedDesktopSize ?? (1920, 1080)
                : (1920, 1080);

            var ok = _surface.Connect(connectW, connectH, out var error);
            _connectRequested = ok;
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
        OverlayDetail.Text = "状态: 未授权 | RDP: 未连接 | 会话: 无 | 后台服务: 未启动";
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
    private void RunElevated()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            ElevationError.Text = "找不到自身路径，没法提权重启。从资源管理器里再双击一次吧。";
            ElevationError.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            System.Diagnostics.Process.Start(startInfo);
            App.Log("已请求以管理员身份重启");
            System.Windows.Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // UAC 上点了「否」：留在界面里，把结果说清楚，别假装成功。
            App.Log("用户取消了 UAC，未启动分身");
            ElevationError.Text = "已取消提权。没有管理员权限就建不出子会话，所以分身不会启动——随时可以再试。";
            ElevationError.Visibility = Visibility.Visible;
            ShowElevationOverlay();
        }
        catch (Exception ex)
        {
            App.Log("提权重启失败：" + ex);
            ElevationError.Text = "提权失败：" + ex.Message;
            ElevationError.Visibility = Visibility.Visible;
        }
    }

    /// <summary>把"现在到底什么状态"写进卡片里的诊断框，免得只剩一句干等。</summary>
    private void UpdateOverlayDetail()
    {
        var rdp = _surface?.IsConnected == true;
        var host = IpcClient.IsHostRunning();
        var state = string.IsNullOrEmpty(_lastState) ? "未启动" : StateText(_lastState);

        OverlayRdp.Text = rdp ? "RDP 已连接" : "RDP 未连接";
        OverlaySession.Text = _lastSessionId > 0 ? $"桌面分身会话 {_lastSessionId}" : "桌面分身会话未创建";
        OverlayDetail.Text = $"状态: {state} | RDP: {(rdp ? "已连接" : "未连接")} | " +
                             $"会话: {(_lastSessionId > 0 ? _lastSessionId.ToString() : "无")} | " +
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
        OverlayDetail.Text = $"状态: 已注销 | RDP: 未连接 | 会话: 无 | " +
                             $"后台服务: {(IpcClient.IsHostRunning() ? "在线" : "未运行")}";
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
            ActionText.Text = next ? "观看模式已开启：画面只读，键鼠不会进子会话" : "观看模式已关闭：可以直接操作子会话";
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
        PauseButton.Icon = show ? PauseIcon : null;
        ShotButton.Icon = show ? ShotIcon : null;
        PipButton.Icon = show ? PipIcon : null;
        MenuButton.Icon = show ? MenuIcon : null;

        SetButtonLabel(WatchButton, _watchMode ? "退出观看" : "观看模式", iconOnly);
        SetButtonLabel(PauseButton, _paused ? "继续预览" : "暂停预览", iconOnly);
        SetButtonLabel(ShotButton, "抓一帧", iconOnly);
        SetButtonLabel(PipButton, "画中画", iconOnly);
        SetButtonLabel(MenuButton, "控制中心", iconOnly);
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
        BadgeText.Text = _watchMode ? "观看中 · 只读" : "可接管";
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

    /// <summary>进专注模式：只留小窗，主窗口（和任务栏图标）一起收掉。托盘的「专注模式」走同一条路。</summary>
    private void EnterFocusMode()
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

        _pip.ShowAgain();
        _pip.UpdateStatus(_lastStatus);
        SetPipState(true);
        ActionText.Text = "已进入专注模式：鼠标移上去点「恢复」回来";

        // 主窗口收掉，屏幕只剩小窗。任务栏图标一起消失，别再让人以为程序挂了。
        Hide();
    }

    /// <summary>托盘单击 / 菜单「打开主界面」：从托盘（或专注模式）回到主界面。</summary>
    private void RestoreFromTray() => ExitFocusMode();

    /// <summary>托盘菜单「退出」：这是明确要退，不再问。</summary>
    private void QuitFromTray()
    {
        _forceClose = true;
        _timer.Stop();
        if (_pip is not null)
        {
            _pip.Close();
            _pip = null;
        }

        Close();
    }

    /// <summary>把控制台收进托盘：任务栏、屏幕都腾出来，后台照跑，操作不打断。</summary>
    private void HideToTray(string note)
    {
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
    }

    /// <summary>从小窗回到主界面：先亮主窗口，再收掉小窗（顺序反了会闪一下桌面）。</summary>
    private void ExitFocusMode()
    {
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

        // RDP 控件被藏过一轮，回来时几何和重绘都得重新对齐一次。
        UpdateSurfaceLayout();
        QueueSettle();
    }

    private void SetPipState(bool on)
    {
        PipItem.IsChecked = on;
        PipButton.Appearance = on
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
    }

    private async void OnShotClick(object sender, RoutedEventArgs e)
    {        ShotButton.IsEnabled = false;
        ActionText.Text = "正在抓一帧…";
        try
        {
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Snapshot));
            if (response?.Ok == true && !string.IsNullOrEmpty(response.Message))
            {
                ActionText.Text = "已保存：" + response.Message;
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{response.Message}\"") { UseShellExecute = true });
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
        AdaptiveCheck.IsChecked = App.Settings.AdaptiveScale;
        AspectCheck.IsChecked = App.Settings.LockAspect;
        FillCheck.IsChecked = App.Settings.FillScreen;
        FillCheck.IsEnabled = App.Settings.LockAspect;
        SelectResolutionItem(App.Settings.DesktopSize);
        CloseAskRadio.IsChecked = App.Settings.CloseAction == "ask";
        CloseTrayRadio.IsChecked = App.Settings.CloseAction == "tray";
        CloseExitRadio.IsChecked = App.Settings.CloseAction == "exit";
        SyncSurfaceOptionStates();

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
            var path = AgentDesk.Core.Contract.PromptText.McpPath.Replace("\\", "\\\\");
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

    private void OnAspectCheckChanged(object sender, RoutedEventArgs e)
    {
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

    private void OnSettingsSave(object sender, RoutedEventArgs e)
    {
        App.Settings.Save();
        CloseSettings();
        ActionText.Text = "设置已保存";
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

    private void OnStartHostClick(object sender, RoutedEventArgs e) => StartHost();

    private void StartHost()
    {
        var path = FindHostExe();
        if (path is null)
        {
            ActionText.Text = "没找到 AgentDesk.Host.exe";
            App.Log("找不到 Host 可执行文件");
            return;
        }

        try
        {
            // 控制台自己已经是管理员，直接起就行，不会再弹一次 UAC。
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
            ActionText.Text = "已拉起后台服务，等它就绪…";
            App.Log("已启动 Host：" + path);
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
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Logoff));
            if (response?.Ok == true)
            {
                // 旧控件别再留着：它带着这一轮的 zoom / 分辨率和尺寸，下次连上来会画歪。
                RebuildSurface();
                ActionText.Text = "会话已注销，画面已断开";
                StatusText.Text = "后台服务在线 · 无子会话 · 已注销";
                SetDot(AmberDot);

                // 不等下一次轮询：注销是用户亲手点的，卡片必须当场换掉。
                ShowOverlay("桌面分身已注销",
                    "点击「重新开一个分身」，AgentDesk 会重启后台服务并重新建立会话（约 15 秒）。",
                    "重新开一个分身", restartHost: true, dot: RedDot);
                ApplyLoggedOffDetail();
            }
            else
            {
                ActionText.Text = "注销失败：" + (response?.Message ?? "后台服务无响应");
            }
        }
        catch (Exception ex)
        {
            ActionText.Text = "注销失败：" + ex.Message;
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
        if (!_elevated)
        {
            RunElevated();
            return;
        }

        // 点下去先给动静：卡片转圈、按钮变「正在启动…」并锁住，
        // 不然 Host 起来要两三秒、建会话要十来秒，这段时间界面一点反应没有，看着就是卡死。
        _startingUp = true;
        _startedAt = DateTime.UtcNow;
        ActionText.Text = "正在启动桌面分身…";
        ShowOverlay("正在启动桌面分身…",
            "后台服务正在起来、接着建会话，建好会自动连上画面，这里会自己往下走。",
            "正在启动…", dot: AmberDot, busy: true);

        // 先让这一帧画出去，再去做「扫描 Host 路径 + Process.Start」这种几百毫秒的活，
        // 否则 UI 线程一直占着，转圈要等处理器返回才出现，看着还是像没点动。
        await Task.Delay(60);

        // 会话已经注销、但 Host 还活着：Host 的 start 目前不重建会话，
        // 所以这里把它关掉再拉起来——对外表现就是"重新开一个分身"。
        if (_overlayRestartHost && IpcClient.IsHostRunning())
        {
            _overlayRestartHost = false;
            ActionText.Text = "正在重启后台服务…";
            try
            {
                await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Shutdown));
            }
            catch (Exception ex)
            {
                App.Log("注销后重启 Host 失败：" + ex.Message);
            }

            for (var i = 0; i < 60 && IpcClient.IsHostRunning(); i++)
            {
                await Task.Delay(100);
            }
        }

        _overlayRestartHost = false;

        if (!IpcClient.IsHostRunning())
        {
            StartHost();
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

        var warn = ShouldWarnOnClose();

        // 设置里定了固定行为就照办，不再问。
        switch (App.Settings.CloseAction)
        {
            case "tray":
                e.Cancel = true;
                HideToTray("已收进托盘，agent 继续跑");
                return;
            case "exit":
                _timer.Stop();
                return;
        }

        // 没有分身、也没有正在跑的活：直接关，不为一句废话让人多点两下。
        if (!warn)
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

        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var choice = await ShowModalChoiceAsync(
                    "关闭 AgentDesk？",
                    "后台服务和子会话都还在，关掉控制台只是断开画面。想让它接着干活就选「保留」——窗口收进右下角托盘，"
                    + "agent 正在做的操作一步都不会被打断。",
                    SymbolRegular.Warning24,
                    ("取消", "cancel", false),
                    ("关闭控制台", "close", false),
                    ("保留，继续跑", "keep", true));

                switch (choice)
                {
                    case "keep":
                        HideToTray("已收进托盘，agent 继续跑");
                        break;
                    case "close":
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










