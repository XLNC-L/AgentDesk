using System.Diagnostics;
using AgentDesk.Core.Contract;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace AgentDesk.App;

/// <summary>
/// 控制台：只通过 IPC 指挥 Host，自身不提权。
/// <para>
/// P2 第一步的预览走"轮询 agentCapture"：Host 让子会话内的 Agent 整屏抓图写 PNG，
/// 这里读文件显示。等 P2 最后一步再换成 WGC 增量帧，那时才需要真正的帧流通道。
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

    public MainWindow()
    {
        InitializeComponent();

        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += OnPreviewTick;
        _ = LoadAsync();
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
            PreviewButton.Content = "开始预览";
            StatusText.Text = $"预览已暂停，本次共 {_frames} 帧。";
            return;
        }

        StartPreview();
    }

    private void StartPreview()
    {
        _frames = 0;
        _timer.Start();
        PreviewButton.Content = "暂停预览";
    }

    private async void OnSingleFrameClick(object sender, RoutedEventArgs e)
    {
        await CaptureOnceAsync();
    }

    private async void OnLogoffClick(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        PreviewButton.Content = "开始预览";
        await RunAsync(() => _client.Send<ResponseDto>(Commands.Logoff), "会话已注销。");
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
            StatusText.Text = $"帧 {_frames} · 单帧 {_lastCostMs:0} ms · {bytes.Length / 1024} KB · {response.Message}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "预览失败：" + ex.Message;
            _timer.Stop();
            PreviewButton.Content = "开始预览";
        }
        finally
        {
            _capturing = false;
        }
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

    private string PreviewPath()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");
        Directory.CreateDirectory(directory);
        _frameSlot = (_frameSlot + 1) % 2;
        return Path.Combine(directory, $"preview-{_frameSlot}.png");
    }

    private async Task RefreshStatusAsync()
    {
        if (!IpcClient.IsHostRunning())
        {
            StatusText.Text = "Host 未运行。请先以管理员身份启动 AgentDesk.Host.exe。";
            return;
        }

        try
        {
            var status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
            var agent = await Task.Run(() => _client.Send<AgentStatusDto>(Commands.AgentStatus));
            StatusText.Text = $"""
                会话 {status.State} · id {status.ChildSessionId} · 输入屏蔽 {(status.InputBlocked ? "开" : "关")} · Agent {(agent.Connected ? $"已连入 pid {agent.Pid} / 会话 {agent.Session}" : "未连入")}
                """;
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
