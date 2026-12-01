using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgentDesk.Core.Contract;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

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
    private DateTime _lastConnectAttempt = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _surface?.Dispose();
            _surface = null;
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _surface = new RdpSurface();
        SurfaceSlot.Content = _surface.Host;

        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        _ = PollAsync();
        App.Log("主窗口已打开，开始轮询后台服务");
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
            var running = await Task.Run(IpcClient.IsHostRunning);
            if (!running)
            {
                SetDot(GrayDot);
                SubtitleText.Text = "后台服务未运行";
                StatusText.Text = "Host 未运行";
                if (!_paused)
                {
                    ShowOverlay("后台服务没在跑", "AgentDesk 的子会话由后台服务托管，先把后台服务拉起来。", "启动后台服务");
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
        var connectedSession = status.ChildSessionId > 0 ? $"会话 {status.ChildSessionId}" : "无子会话";
        SubtitleText.Text = $"{connectedSession} · {StateText(status.State)}";
        StatusText.Text = $"后台服务在线 · {StateText(status.State)}";

        if (_watchMode != status.WatchMode && !_busyWithClick)
        {
            _watchMode = status.WatchMode;
            ApplyWatchUi();
        }

        var live = status.State is "Running" or "Launching" or "Ready" or "WaitingForSession";

        if (status.State == "Failed")
        {
            SetDot(RedDot);
            if (!_paused)
            {
                ShowOverlay("子会话没起来", status.LastError ?? "后台服务报告了失败，但没有给出原因。", "启动后台服务");
            }

            _connectRequested = false;
            return;
        }

        if (!live)
        {
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("正在准备子会话…", "后台服务在拉起子会话，稍等一下画面就出来了。", null);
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
            HideOverlay();
            ActionText.Text = _watchMode ? "观看模式：画面只读，键鼠进不去子会话" : "画面已连通，可以直接在画面里操作";
        }
        else
        {
            ShowOverlay("正在连接画面…", "后台服务已经把子会话拉起来了，画面正在接入。", null);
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
        "LoggedOff" => "已注销",
        "Failed" => "失败",
        _ => state,
    };

    // ---------------------------------------------------------------- 画面

    private void EnsureSurfaceConnected()
    {
        if (_surface is null || _connectRequested || _connecting)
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
            var ok = _surface.Connect(1920, 1080, out var error);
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

    private void ShowOverlay(string title, string body, string? actionText)
    {
        OverlayTitle.Text = title;
        OverlayBody.Text = body;
        OverlayAction.Content = actionText ?? "";
        OverlayAction.Visibility = actionText is null ? Visibility.Collapsed : Visibility.Visible;
        OverlayMask.Visibility = Visibility.Visible;
    }

    private void HideOverlay()
    {
        OverlayMask.Visibility = Visibility.Collapsed;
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
        WatchButton.Content = _watchMode ? "退出观看" : "观看模式";
        WatchButton.Icon = new Wpf.Ui.Controls.SymbolIcon(
            _watchMode ? Wpf.Ui.Controls.SymbolRegular.EyeOff24 : Wpf.Ui.Controls.SymbolRegular.Eye24);
        WatchButton.Appearance = _watchMode
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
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

        PauseButton.Content = _paused ? "继续预览" : "暂停预览";
        PauseButton.Icon = new Wpf.Ui.Controls.SymbolIcon(
            _paused ? Wpf.Ui.Controls.SymbolRegular.Play24 : Wpf.Ui.Controls.SymbolRegular.Pause24);
        PauseButton.Appearance = _paused
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
        if (_paused)
        {
            ShowOverlay("预览已暂停", "子会话还在后台跑，点「继续预览」把画面接回来。", null);
        }
        else
        {
            HideOverlay();
            _lastConnectAttempt = DateTime.MinValue;
            _connectRequested = _surface?.IsConnected == true;
        }
    }

    private async void OnShotClick(object sender, RoutedEventArgs e)
    {
        ShotButton.IsEnabled = false;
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

    private void OnTopmostClick(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostItem.IsChecked;
        TopmostItem.IsChecked = Topmost;
    }

    private void OnFillClick(object sender, RoutedEventArgs e)
    {
        // 嵌入之后「填充」就是让控件撑满内容区；关掉则保持 16:9 居中留边。
        if (_surface is null)
        {
            return;
        }

        if (FillItem.IsChecked)
        {
            SurfaceSlot.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
            SurfaceSlot.VerticalContentAlignment = VerticalAlignment.Stretch;
            _surface.Host.Width = double.NaN;
            _surface.Host.Height = double.NaN;
        }
        else
        {
            SurfaceSlot.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center;
            SurfaceSlot.VerticalContentAlignment = VerticalAlignment.Center;
            _surface.Host.Width = 1152;
            _surface.Host.Height = 648;
        }
    }

    private void OnBadgeClick(object sender, RoutedEventArgs e)
    {
        _badgeOn = BadgeItem.IsChecked;
        UpdateBadge();
    }

    private void OnOpenShotsClick(object sender, RoutedEventArgs e)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
    }

    private void OnEnvCheckClick(object sender, RoutedEventArgs e)
    {
        ActionText.Text = "环境自检面板正在搬迁到新外壳里，下一步接上";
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
        var answer = MessageBox.Show("注销当前子会话？子会话里的程序会被关掉。", "AgentDesk",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            _connectRequested = false;
            _surface?.Disconnect();
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(Commands.Logoff));
            ActionText.Text = response?.Ok == true ? "已注销子会话" : "注销失败：" + (response?.Message ?? "后台服务无响应");
        }
        catch (Exception ex)
        {
            ActionText.Text = "注销失败：" + ex.Message;
        }
    }

    private void OnOverlayActionClick(object sender, RoutedEventArgs e)
    {
        if (_paused)
        {
            OnPauseClick(sender, e);
            return;
        }

        if (!IpcClient.IsHostRunning())
        {
            StartHost();
            return;
        }

        _connectRequested = false;
        _lastConnectAttempt = DateTime.MinValue;
        _ = PollAsync();
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- 杂项

    private bool _busyWithClick;

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
    }

    private void SetDot(Brush brush)
    {
        if (!ReferenceEquals(StatusDot.Fill, brush))
        {
            StatusDot.Fill = brush;
        }
    }
}
