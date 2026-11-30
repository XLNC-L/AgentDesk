using System.Diagnostics;
using AgentDesk.Core.Contract;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace AgentDesk.App;

/// <summary>
/// 控制台：只通过 IPC 指挥 Host，自身不提权。
/// <para>
/// 布局参考 BetterGI 的"桌面分身"窗口：自绘标题栏 + 中间画面区 + 居中的状态卡。
/// P2 第一步的预览走轮询 <c>agentCapture</c>，等最后一步再换 WGC 增量帧。
/// </para>
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly IpcClient _client = new();
    private readonly DispatcherTimer _timer = new();

    private bool _capturing;
    private int _frames;
    private int _frameSlot;
    private double _lastCostMs;
    private bool _watchMode;
    private bool _compact;
    private StatusDto? _status;
    private AgentStatusDto? _agent;

    public MainWindow()
    {
        InitializeComponent();
        SetupTitleBar();
        SetupBackdrop();
        AppWindow.Resize(new SizeInt32(1200, 760));

        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += OnPreviewTick;
        Closed += (_, _) => _timer.Stop();

        _ = LoadAsync();
    }

    /// <summary>标题栏自绘：拖动区域交给 AppTitleBar，控件自己保持可点击。</summary>
    private void SetupTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
    }

    /// <summary>Mica 背景；系统不支持时退回纯色，不至于变成透明乱码。</summary>
    private void SetupBackdrop()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception)
        {
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync();
    }

    private void OnTogglePreviewClick(object sender, RoutedEventArgs e)
    {
        if (_timer.IsEnabled)
        {
            _timer.Stop();
            SyncPreviewButtons();
            StatusText.Text = $"预览已暂停，本次共 {_frames} 帧。";
            return;
        }

        StartPreview();
    }

    private void StartPreview()
    {
        _frames = 0;
        _timer.Start();
        SyncPreviewButtons();
    }

    private void SyncPreviewButtons()
    {
        var text = _timer.IsEnabled ? "暂停预览" : "开始预览";
        PreviewButton.Content = text;
        CardPrimaryButton.Content = text;
    }

    private async void OnSingleFrameClick(object sender, RoutedEventArgs e)
    {
        await CaptureOnceAsync();
    }

    private async void OnToggleWatchClick(object sender, RoutedEventArgs e)
    {
        var target = !_watchMode;
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.WatchMode, new { enabled = target }),
            target ? "已进入观看模式。" : "已退出观看模式。");
        await RefreshStatusAsync();
    }

    private async void OnPreviewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_watchMode)
        {
            ActionText.Text = "观看模式下点击不会下发到子会话。";
            return;
        }

        if (PreviewImage.Source is not BitmapImage bitmap || bitmap.PixelWidth <= 0)
        {
            ActionText.Text = "还没有画面，先抓一帧。";
            return;
        }

        var point = e.GetCurrentPoint(PreviewImage).Position;
        var area = PreviewImage.ActualWidth > 0 ? PreviewImage.ActualWidth : 1;
        var areaHeight = PreviewImage.ActualHeight > 0 ? PreviewImage.ActualHeight : 1;
        var scale = Math.Min(area / bitmap.PixelWidth, areaHeight / bitmap.PixelHeight);
        if (scale <= 0)
        {
            return;
        }

        var offsetX = (area - bitmap.PixelWidth * scale) / 2;
        var offsetY = (areaHeight - bitmap.PixelHeight * scale) / 2;
        var x = (int)Math.Round((point.X - offsetX) / scale);
        var y = (int)Math.Round((point.Y - offsetY) / scale);
        if (x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight)
        {
            ActionText.Text = "点在画面黑边上了，没有下发。";
            return;
        }

        var button = e.GetCurrentPoint(PreviewImage).Properties.IsRightButtonPressed ? "right" : "left";
        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentClick, new { x, y, button }));
        ActionText.Text = response.Ok
            ? $"已在子会话 ({x}, {y}) 点 {button}（窗口内点 {point.X:0},{point.Y:0}）"
            : "点击失败：" + response.Message;
    }

    private async void OnTopmostClick(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            ActionText.Text = "当前窗口不支持置顶。";
            return;
        }

        var target = !presenter.IsAlwaysOnTop;
        presenter.IsAlwaysOnTop = target;
        TopmostItem.IsChecked = target;
        ActionText.Text = target ? "窗口已置顶（WS_EX_TOPMOST 已生效）。" : "窗口已取消置顶。";
        await Task.CompletedTask;
    }

    private void OnCompactClick(object sender, RoutedEventArgs e)
    {
        _compact = !_compact;
        CompactItem.IsChecked = _compact;
        AppWindow.Resize(_compact ? new SizeInt32(500, 281) : new SizeInt32(1200, 760));
        ActionText.Text = _compact ? "已切到小窗模式（500 × 281）。" : "已还原窗口（1200 × 760）。";
    }

    private void OnFillClick(object sender, RoutedEventArgs e)
    {
        var fill = PreviewImage.Stretch != Stretch.UniformToFill;
        PreviewImage.Stretch = fill ? Stretch.UniformToFill : Stretch.Uniform;
        FillItem.IsChecked = fill;
        ActionText.Text = fill ? "画面改为填充：裁掉多余边缘。" : "画面改为适应：完整显示。";
    }

    private async void OnSendDesktopClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.AgentKey, new { keys = "Win+D" }),
            "已向子会话发送 Win+D。");
    }

    private async void OnSendTaskViewClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.AgentKey, new { keys = "Win+Tab" }),
            "已向子会话发送 Win+Tab。");
    }

    private void OnOpenShotsClick(object sender, RoutedEventArgs e)
    {
        var directory = ShotDirectory();
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
    }

    private async void OnLogoffClick(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        SyncPreviewButtons();
        await RunAsync(() => _client.Send<ResponseDto>(Commands.Logoff), "会话已注销。");
        await RefreshStatusAsync();
    }

    private async void OnPreviewTick(object? sender, object e)
    {
        await CaptureOnceAsync();
    }

    private async Task CaptureOnceAsync()
    {
        if (_capturing || !IpcClient.IsHostRunning())
        {
            return;
        }

        _capturing = true;
        var watch = Stopwatch.StartNew();
        try
        {
            // 两个文件交替覆盖：避免预览产生海量 3 MB 垃圾文件，也避免读写同一个文件打架。
            var path = PreviewPath();
            var response = await Task.Run(
                () => _client.Send<ResponseDto>(Commands.AgentCapture, new { path }));

            if (!response.Ok || string.IsNullOrEmpty(response.Message))
            {
                _timer.Stop();
                SyncPreviewButtons();
                // 抓帧失败往往是会话没了或 Agent 断线，先拉一次真实状态再决定卡片内容。
                await RefreshStatusAsync();
                StatusText.Text = "抓帧失败：" + (response.Message ?? "Agent 未连入");
                return;
            }

            var bytes = await Task.Run(() => File.ReadAllBytes(response.Message));
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            PreviewImage.Source = bitmap;

            _frames++;
            _lastCostMs = watch.Elapsed.TotalMilliseconds;
            OverlayHost.Visibility = Visibility.Collapsed;

            var fps = _lastCostMs > 0 ? 1000.0 / Math.Max(_lastCostMs, 1) : 0;
            StatusText.Text = $"帧 {_frames} · 单帧 {_lastCostMs:0} ms（约 {fps:0.0} fps）· {bytes.Length / 1024} KB · {Path.GetFileName(response.Message)}";
            CardInfoLine.Text = StatusText.Text;
        }
        catch (Exception ex)
        {
            _timer.Stop();
            SyncPreviewButtons();
            ShowOverlay("预览失败", ex.Message, "RDP 未连接", "抓帧或解码出错，详见窗口底部状态。");
        }
        finally
        {
            _capturing = false;
        }
    }

    private void ShowOverlay(string title, string subtitle, string infoTitle, string infoLine)
    {
        CardTitle.Text = title;
        CardSubtitle.Text = subtitle;
        CardInfoTitle.Text = infoTitle;
        CardInfoLine.Text = infoLine;
        OverlayHost.Visibility = Visibility.Visible;
    }

    private string PreviewPath()
    {
        var directory = ShotDirectory();
        Directory.CreateDirectory(directory);
        _frameSlot = (_frameSlot + 1) % 2;
        return Path.Combine(directory, $"preview-{_frameSlot}.png");
    }



    private static string ShotDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");

    /// <summary>启动流程：查到 Host 和 Agent 就自动开始预览，省掉一次点击。</summary>
    private async Task LoadAsync()
    {
        await RefreshStatusAsync();
        if (IpcClient.IsHostRunning())
        {
            StartPreview();
        }
    }

    private async Task RefreshStatusAsync()
    {
        if (!IpcClient.IsHostRunning())
        {
            ShowOverlay(
                "Host 未运行",
                "请先以管理员身份启动 AgentDesk.Host.exe，再打开控制台。",
                "RDP 未连接",
                "Host 负责创建子会话，控制台没有提权。");
            StatusText.Text = "Host 未运行。";
            StatusDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            return;
        }

        try
        {
            _status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
            _agent = await Task.Run(() => _client.Send<AgentStatusDto>(Commands.AgentStatus));

            _watchMode = _status.WatchMode;
            WatchButton.Content = _watchMode ? "控制模式" : "观看模式";
            WatchBadge.Visibility = _watchMode ? Visibility.Visible : Visibility.Collapsed;

            var running = string.Equals(_status.State, "Running", StringComparison.OrdinalIgnoreCase);
            var details =
                $"会话 {_status.State} · id {_status.ChildSessionId} · 输入屏蔽 {(_status.InputBlocked ? "开" : "关")} · " +
                $"观看模式 {(_watchMode ? "开" : "关")} · " +
                $"Agent {(_agent.Connected ? $"已连入 pid {_agent.Pid} / 会话 {_agent.Session}" : "未连入")}";
            StatusDot.Fill = new SolidColorBrush(_agent.Connected && running
                ? Windows.UI.Color.FromArgb(255, 76, 175, 80)
                : Windows.UI.Color.FromArgb(255, 205, 70, 66));

            if (running && _agent.Connected)
            {
                CardInfoTitle.Text = "会话运行中，等待首帧";
                CardInfoLine.Text = details;
                if (_frames == 0 && OverlayHost.Visibility == Visibility.Visible)
                {
                    CardTitle.Text = "子会话已启动，等待画面";
                    CardSubtitle.Text = "Agent 已连入，正在取第一帧。";
                }
            }
            else
            {
                ShowOverlay(
                    running ? "Agent 未连入" : "子会话未就绪",
                    running
                        ? "会话在跑，但子会话里的 Agent 没有连上 Host。"
                        : "点“开始预览”会重新建会话；若持续失败，看底部状态里的最近错误。",
                    "RDP 未连接",
                    details + (_status.LastError is null ? string.Empty : $" · 最近错误：{_status.LastError}"));
            }

            StatusText.Text = details + (_status.LastError is null ? string.Empty : $" · 错误：{_status.LastError}");
        }
        catch (Exception ex)
        {
            StatusText.Text = "查询状态失败：" + ex.Message;
        }
    }

    private async Task RunAsync(Func<ResponseDto> action, string successPrefix)
    {
        if (!IpcClient.IsHostRunning())
        {
            StatusText.Text = "Host 未运行。请先以管理员身份启动 AgentDesk.Host.exe。";
            return;
        }

        try
        {
            var response = await Task.Run(action);
            ActionText.Text = response.Ok
                ? successPrefix + (response.Message ?? string.Empty)
                : "失败：" + response.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "命令失败：" + ex.Message;
        }
    }
}




