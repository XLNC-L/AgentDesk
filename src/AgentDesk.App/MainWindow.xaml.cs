using System.Diagnostics;
using AgentDesk.Core.Contract;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private bool _hostMissing;
    private int _failures;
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

    /// <summary>状态卡上的主按钮：后台服务没起来时先拉服务，起来了才轮到预览开关。</summary>
    private async void OnCardPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_hostMissing)
        {
            LaunchHost();
            await WaitForHostAsync();
            return;
        }

        OnTogglePreviewClick(sender, e);
    }

    private async void OnLaunchHostClick(object sender, RoutedEventArgs e)
    {
        LaunchHost();
        await WaitForHostAsync();
    }

    /// <summary>
    /// 拉起 Host 之后轮询等它起来（UAC + 建会话大约 10 秒），期间把进度写在提示行，
    /// 起来就自动刷新状态并开始预览——否则卡片会一直停在"后台服务未运行"。
    /// </summary>
    private async Task WaitForHostAsync()
    {
        for (var second = 2; second <= 60; second += 2)
        {
            await Task.Delay(2000);
            if (!IpcClient.IsHostRunning())
            {
                ActionText.Text = $"等待后台服务启动…（{second} s）";
                continue;
            }

            await RefreshStatusAsync();
            var ready = string.Equals(_status?.State, "Running", StringComparison.OrdinalIgnoreCase)
                        && _agent?.Connected == true;
            if (!ready)
            {
                ActionText.Text = $"后台服务已启动，正在建会话…（{second} s / {_status?.State ?? "未知"}）";
                continue;
            }

            StartPreview();
            ActionText.Text = "后台服务已就绪。";
            return;
        }

        ActionText.Text = "还没就绪：确认 UAC 里点了「是」，或看 %LOCALAPPDATA%\\AgentDesk\\logs\\host.log。";
        await RefreshStatusAsync();
    }

    /// <summary>
    /// 用 UAC 拉起 Host。控制台自己是 asInvoker，只有 Host 需要管理员，
    /// 所以这里用 ShellExecute 的 runas 动作，弹一次系统授权框。
    /// </summary>
    private void LaunchHost()
    {
        var host = HostExecutable();
        if (!File.Exists(host))
        {
            ActionText.Text = "找不到后台服务程序：" + host;
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = host,
                WorkingDirectory = Path.GetDirectoryName(host),
                UseShellExecute = true,
                Verb = "runas",
            });
            ActionText.Text = "已请求启动后台服务：在 UAC 弹窗里点「是」，约 10 秒后会话就绪。";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ActionText.Text = "UAC 被取消，后台服务没有启动。";
        }
    }

    /// <summary>先在控制台目录找 Host，再按仓库布局往上找（开发时两边各自有 bin 目录）。</summary>
    private static string HostExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AgentDesk.Host.exe");
        if (File.Exists(beside))
        {
            return beside;
        }

        var directory = AppContext.BaseDirectory;
        for (var depth = 0; depth < 6; depth++)
        {
            directory = Path.GetFullPath(Path.Combine(directory, ".."));
            var candidate = Path.Combine(
                directory, "src", "AgentDesk.Host", "bin", "Release", "net8.0-windows", "AgentDesk.Host.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return beside;
    }

    private async void OnEnvironmentCheckClick(object sender, RoutedEventArgs e)
    {
        if (_hostMissing)
        {
            ActionText.Text = "先启动后台服务，环境自检要由提权端来查。";
            var tip = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "先启动后台服务",
                Content = "环境自检要读系统服务、注册表和子会话状态，这些都要管理员权限。"
                          + "点状态卡上的「启动后台服务（管理员）」，在 UAC 里点「是」之后再自检。",
                CloseButtonText = "知道了",
            };
            await tip.ShowAsync();
            return;
        }

        try
        {
            var report = await Task.Run(() => _client.Send<EnvironmentReportDto>(Commands.Environment));
            await RunEnvironmentDialogAsync(report);
        }
        catch (Exception exception)
        {
            ActionText.Text = "环境自检失败：" + exception.Message;
        }
    }

    /// <summary>自检结果对话框；点「修复」后重新拉一份报告再显示，直到用户关掉。</summary>
    private async Task RunEnvironmentDialogAsync(EnvironmentReportDto first)
    {
        var report = first;
        while (true)
        {
            string? fixId = null;
            ContentDialog? dialog = null;
            dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "环境自检",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
                Content = BuildEnvironmentPanel(report, id =>
                {
                    fixId = id;
                    dialog?.Hide();
                }),
            };

            await dialog.ShowAsync();
            if (fixId is null)
            {
                return;
            }

            var response = await Task.Run(
                () => _client.Send<ResponseDto>(Commands.EnvironmentFix, new { id = fixId }));
            ActionText.Text = response.Ok
                ? response.Message ?? "已修复。"
                : "修复失败：" + response.Message;
            report = await Task.Run(() => _client.Send<EnvironmentReportDto>(Commands.Environment));
        }
    }

    private StackPanel BuildEnvironmentPanel(EnvironmentReportDto report, Action<string> onFix)
    {
        var panel = new StackPanel { Spacing = 14, Width = 520 };

        var problems = report.Items.Count(item => item.Level is "warning" or "blocked");
        var notices = report.Items.Count(item => item.Level is "notice");
        panel.Children.Add(new TextBlock
        {
            Text = problems > 0
                ? $"{problems} 项需要注意，其余正常。"
                : notices > 0
                    ? $"{report.Items.Count} 项检查未见异常，其中 {notices} 项仅供参考。"
                    : $"{report.Items.Count} 项检查全部正常。",
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });

        foreach (var item in report.Items)
        {
            var row = new StackPanel { Spacing = 4 };

            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new FontIcon
            {
                Glyph = GlyphFor(item.Level),
                FontSize = 14,
                Foreground = BrushFor(item.Level),
            });
            head.Children.Add(new TextBlock
            {
                Text = item.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            });
            head.Children.Add(new TextBlock
            {
                Text = item.Summary,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(head);

            row.Children.Add(new TextBlock
            {
                Text = item.Detail,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            });

            if (item.Fixable)
            {
                var fix = new HyperlinkButton { Content = "修复", Padding = new Thickness(0, 2, 0, 0) };
                fix.Click += (_, _) => onFix(item.Id);
                row.Children.Add(fix);
            }

            panel.Children.Add(row);
        }

        return panel;
    }

    private static string GlyphFor(string level) => level switch
    {
        "blocked" => "\uEA39",   // 错误
        "warning" => "\uE7BA",   // 警告
        "notice" => "\uE946",    // 信息
        _ => "\uE73E",           // 完成
    };

    private static SolidColorBrush BrushFor(string level) => level switch
    {
        "blocked" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 205, 70, 66)),
        "warning" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 160, 42)),
        "notice" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 120, 160, 220)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 175, 80)),
    };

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
        _failures = 0;
        _timer.Start();
        SyncPreviewButtons();
    }

    private void SyncPreviewButtons()
    {
        var text = _timer.IsEnabled ? "暂停预览" : "开始预览";
        PreviewButton.Content = text;
        CardPrimaryButton.Content = _hostMissing ? "启动后台服务（管理员）" : text;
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
                // Host 都没了就直接切回"未运行"，让人一眼看到那个启动按钮。
                if (!IpcClient.IsHostRunning())
                {
                    _timer.Stop();
                    SyncPreviewButtons();
                    ShowHostMissing();
                    return;
                }

                // 会话还在建（Agent 未连入）属于正常过渡，别把预览停掉；连续失败才收手。
                _failures++;
                if (_failures <= 8)
                {
                    ActionText.Text = $"会话还没就绪，继续等…（第 {_failures} 次：{response.Message ?? "Agent 未连入"}）";
                    return;
                }

                _timer.Stop();
                SyncPreviewButtons();
                await RefreshStatusAsync();
                StatusText.Text = "抓帧失败：" + (response.Message ?? "Agent 未连入");
                return;
            }

            _failures = 0;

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

            if (!IpcClient.IsHostRunning())
            {
                ShowHostMissing();
                return;
            }

            ShowOverlay("预览失败", ex.Message, "RDP 未连接", "抓帧或解码出错，详见窗口底部状态。");
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>Host 不在时的统一表现：卡片换成"需要管理员"，主按钮改成拉起后台服务。</summary>
    private void ShowHostMissing()
    {
        _hostMissing = true;
        _timer.Stop();
        SyncPreviewButtons();
        ShowOverlay(
            "后台服务未运行",
            "点下面的按钮拉起 AgentDesk.Host，它会弹一次 UAC，点「是」即可；控制台本身不提权。",
            "需要管理员权限",
            "Host 负责创建子会话、屏蔽输入，这些操作普通权限做不到。会话建好后这里会自动换成画面。");
        StatusText.Text = "后台服务未运行。";
        StatusDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Gray);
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
            ShowHostMissing();
            return;
        }

        _hostMissing = false;
        CardPrimaryButton.Content = _timer.IsEnabled ? "暂停预览" : "开始预览";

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




