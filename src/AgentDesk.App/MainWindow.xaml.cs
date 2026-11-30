using System.Diagnostics;
using AgentDesk.Core.Contract;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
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
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");
        Directory.CreateDirectory(directory);
        _frameSlot = (_frameSlot + 1) % 2;
        return Path.Combine(directory, $"preview-{_frameSlot}.png");
    }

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
            return;
        }

        try
        {
            _status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
            _agent = await Task.Run(() => _client.Send<AgentStatusDto>(Commands.AgentStatus));

            var running = string.Equals(_status.State, "Running", StringComparison.OrdinalIgnoreCase);
            var details =
                $"会话 {_status.State} · id {_status.ChildSessionId} · 输入屏蔽 {(_status.InputBlocked ? "开" : "关")} · " +
                $"Agent {(_agent.Connected ? $"已连入 pid {_agent.Pid} / 会话 {_agent.Session}" : "未连入")}";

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
            StatusText.Text = response.Ok
                ? successPrefix + (response.Message ?? string.Empty)
                : "失败：" + response.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "命令失败：" + ex.Message;
        }
    }
}
